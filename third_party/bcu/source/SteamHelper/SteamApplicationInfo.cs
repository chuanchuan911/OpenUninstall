/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): require exact manifest identities, unambiguous library selection and safe install folders.
*/

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

namespace SteamHelper
{
    internal class SteamApplicationInfo
    {
        private SteamApplicationInfo(int appId)
        {
            AppId = appId;
        }

        public static SteamApplicationInfo FromAppManifest(FileInfo manifestFile, DirectoryInfo containingAppsDir)
        {
            var m = Regex.Match(manifestFile.Name, @"\Aappmanifest_([1-9][0-9]*)\.acf\z", RegexOptions.IgnoreCase);
            if (!m.Success || !int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
                !string.Equals(manifestFile.DirectoryName, containingAppsDir.FullName, StringComparison.OrdinalIgnoreCase))
                return null;
            try
            {
                if ((manifestFile.Attributes & FileAttributes.ReparsePoint) != 0 || manifestFile.Length > 4 * 1024 * 1024)
                    return null;
                var lines = File.ReadAllLines(manifestFile.FullName);
                if (GetManifestValue(lines, "appid") != m.Groups[1].Value) return null;
                return FromParams(id, manifestFile, containingAppsDir, lines);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Console.Error.WriteLine(ex.Message);
                return null;
            }
        }

        public static SteamApplicationInfo FromAppId(int appId)
        {
            var manifest = SteamInstallation.Instance.SteamAppsLocations
                .Select(dir => new FileInfo(Path.Combine(dir, $"appmanifest_{appId}.acf")))
                .Where(file => file.Exists).SingleOrDefault();
            if (manifest != null && FromAppManifest(manifest, manifest.Directory) is { } app) return app;
            throw new InvalidDataException("Steam app manifest missing or inconsistent.");
        }

        private static SteamApplicationInfo FromParams(int appId, FileInfo manifestFile, DirectoryInfo containingAppsDir, string[] manifestStrings)
        {
            var appIdStr = appId.ToString(CultureInfo.InvariantCulture);
            var output = new SteamApplicationInfo(appId);
            output.ManifestPath = manifestFile.FullName;

            //"C:\Steam\steam.exe" steam://uninstall/123
            output.UninstallString = $"\"{SteamInstallation.Instance.MainExecutableFilename}\" steam://uninstall/{appIdStr}";

            output.Name = GetManifestValue(manifestStrings, "name");
            output.SizeOnDisk = GetManifestValue(manifestStrings, "SizeOnDisk");
            var installDirName = GetManifestValue(manifestStrings, "installdir");
            if (!string.IsNullOrWhiteSpace(installDirName) && installDirName == installDirName.Trim().TrimEnd('.') &&
                installDirName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
            {
                var path = Path.Combine(Path.Combine(containingAppsDir.FullName, @"common"), installDirName);
                if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 &&
                    (File.GetAttributes(Path.GetDirectoryName(path)) & FileAttributes.ReparsePoint) == 0)
                    output.InstallDirectory = path;

                if (output.Name == null)
                    output.Name = installDirName;
            }

            output.DownloadDirectory = containingAppsDir.GetDirectories(@"downloading").SingleOrDefault()?.GetDirectories(appIdStr).SingleOrDefault()?.FullName;

            var workshopDir = containingAppsDir.GetDirectories(@"workshop").SingleOrDefault();
            if (workshopDir != null)
            {
                output.WorkshopManifestPath = workshopDir.GetFiles($@"appworkshop_{appIdStr}.acf").SingleOrDefault()?.FullName;
                output.WorkshopDirectory = workshopDir.GetDirectories(@"content").SingleOrDefault()?.GetDirectories(appIdStr).SingleOrDefault()?.FullName;
            }

            return output;
        }

        public static string GetManifestValue(string[] manifestStrings, string keyName)
        {
            var key = "\"" + keyName + "\"";
            string result = null;
            foreach (var raw in manifestStrings)
            {
                var line = raw.Trim();
                if (!line.StartsWith(key, StringComparison.OrdinalIgnoreCase)) continue;
                var value = line.Substring(key.Length).Trim();
                if (result != null || value.Length < 2 || value[0] != '"' || value[^1] != '"') return null;
                result = value[1..^1];
            }
            return result;
        }

        public int AppId { get; }
        public string Name { get; private set; }
        public string SizeOnDisk { get; private set; }
        public string UninstallString { get; private set; }
        public string ManifestPath { get; private set; }
        public string InstallDirectory { get; private set; }
        public string DownloadDirectory { get; private set; }
        public string WorkshopManifestPath { get; private set; }
        public string WorkshopDirectory { get; private set; }

        public void WriteTo(TextWriter wr)
        {
            foreach (var property in typeof(SteamApplicationInfo).GetProperties(BindingFlags.Public | BindingFlags.Instance))
                wr.WriteLine("{0} - {1}", property.Name, property.GetValue(this, null) ?? "N/A");
        }
    }
}
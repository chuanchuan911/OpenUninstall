/*
    Copyright (c) 2018 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): remove all deletion, process and service control, restrict discovery to local library paths.
    Read manifest fields directly with System.Text.Json instead of converting JSON to XML.
*/

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Klocman.Tools;
using Microsoft.Win32;

namespace OculusHelper
{
    internal static class OculusManager
    {
        private static IEnumerable<string> _oculusLibraryLocations;

        private static IEnumerable<string> OculusLibraryLocations =>
            _oculusLibraryLocations ?? (_oculusLibraryLocations = FindOculusLibraryLocations());

        private static IEnumerable<string> FindOculusLibraryLocations()
        {
            var libPaths = new List<string>();

            // Default library is in install dir and is not listed in the Libraries key.
            foreach (var softwareKey in new[]
                {@"SOFTWARE\Oculus VR, LLC\Oculus", @"SOFTWARE\WOW6432Node\Oculus VR, LLC\Oculus"})
                try
                {
                    using (var key = Registry.LocalMachine.OpenSubKey(softwareKey))
                    {
                        if (key != null)
                            if (key.GetValue("Base", null, RegistryValueOptions.None) is string path)
                                libPaths.Add(path);
                    }
                }
                catch (SystemException ex)
                {
                    Console.Error.WriteLine(ex.Message);
                }

            const string oculusLibPath = @"Software\Oculus VR, LLC\Oculus\Libraries";

            // Enumerate only the calling user's library registrations.
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(oculusLibPath, false);
                if (key != null)
                {
                    foreach (var libKeyName in key.GetSubKeyNames())
                    {
                        using var libKey = key.OpenSubKey(libKeyName);
                        if (libKey?.GetValue("Path") is string path) libPaths.Add(path);
                    }
                }
            }
            catch (SystemException ex)
            {
                Console.Error.WriteLine(ex.Message);
            }

            return libPaths.Select(x => x.Trim().ToLowerInvariant())
                .Select(PathTools.ResolveVolumeIdToPath)
                .Where(x => !string.IsNullOrEmpty(x) && Path.IsPathFullyQualified(x) && char.IsAsciiLetter(x[0]) && x[1] == ':'
                            && Directory.Exists(x) && !IsLink(x))
                .Distinct();
        }

        public static IEnumerable<OculusApp> QueryOculusApps()
        {
            var apps = new List<OculusApp>();

            foreach (var lib in OculusLibraryLocations)
            {
                var software = Path.Combine(lib, "Software");
                var manifests = Path.Combine(lib, "Manifests");
                if (!Directory.Exists(manifests) || !Directory.Exists(software) || IsLink(software) || IsLink(manifests)) continue;

                var jsonFiles = Directory.GetFiles(manifests)
                    .Where(x => x.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
                foreach (var jsonFile in jsonFiles)
                {
                    if (!File.Exists(jsonFile) || IsLink(jsonFile)) continue;

                    try
                    {
                        if (new FileInfo(jsonFile).Length > 4 * 1024 * 1024) continue;
                        var (name, version, isCore, launchFile) = ReadManifest(File.ReadAllText(jsonFile));
                        if (string.IsNullOrWhiteSpace(name) || name != name.Trim().TrimEnd('.') ||
                            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) continue;

                        var installLoc = Path.Combine(software, name);
                        if (!Directory.Exists(installLoc) || IsLink(installLoc)) continue;

                        string executable = null;
                        if (!string.IsNullOrWhiteSpace(launchFile) && !Path.IsPathRooted(launchFile) &&
                            !launchFile.Contains(':'))
                        {
                            var candidate = Path.GetFullPath(launchFile, installLoc);
                            if (candidate.StartsWith(installLoc + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                                && File.Exists(candidate) && !IsLink(candidate))
                                executable = candidate;
                        }

                        apps.Add(new OculusApp(name, version, isCore, installLoc, executable));
                    }
                    catch (Exception ex) when (ex is SystemException or JsonException)
                    {
                        Console.Error.WriteLine(ex.Message);
                    }
                }
            }

            return apps;
        }

        private static (string Name, string Version, bool IsCore, string LaunchFile) ReadManifest(string json)
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new JsonException("Expected an Oculus manifest object.");

            // Never let a later duplicate silently replace an app identity or a core-app flag.
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name is not ("canonicalName" or "version" or "isCore" or "launchFile")) continue;
                var value = property.Value.ValueKind switch
                {
                    JsonValueKind.String or JsonValueKind.Null => property.Value.GetString(),
                    JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => property.Value.GetRawText(),
                    _ => throw new JsonException("Invalid Oculus manifest field.")
                };
                if (!fields.TryAdd(property.Name, value))
                    throw new JsonException("Duplicate Oculus manifest field.");
            }

            return (fields.GetValueOrDefault("canonicalName"), fields.GetValueOrDefault("version"),
                "true".Equals(fields.GetValueOrDefault("isCore"), StringComparison.OrdinalIgnoreCase),
                fields.GetValueOrDefault("launchFile"));
        }

        private static bool IsLink(string path)
        {
            try
            {
                for (var current = path; current != null; current = Path.GetDirectoryName(current))
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
                return false;
            }
            catch (SystemException) { return true; }
        }
    }
}

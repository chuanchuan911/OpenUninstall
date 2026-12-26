/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): route SteamFactory junk scan errors to Trace instead of Debug.Fail/Console.WriteLine.
    Modified by OpenUninstall (2026): bind cache candidates to helper-verified manifests, exact IDs and non-linked paths after removal.
    Modified by OpenUninstall (2026): distinguish an unregistered client and a successful empty library from failed Steam queries.
*/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Runtime.CompilerServices;
using Klocman.IO;
using Microsoft.Win32;
using UninstallTools.Junk;
using UninstallTools.Junk.Confidence;
using UninstallTools.Junk.Containers;
using UninstallTools.Properties;

namespace UninstallTools.Factory
{
    public class SteamFactory : IIndependantUninstallerFactory, IJunkCreator
    {
        internal static bool TryGetAppId(string ratingId, out string id)
        {
            const string prefix = "Steam App ";
            id = ratingId?.StartsWith(prefix, StringComparison.Ordinal) == true ? ratingId[prefix.Length..] : null;
            return int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
                   number > 0 && id == number.ToString(CultureInfo.InvariantCulture);
        }

        // Only a live helper scan supplies this evidence. Cached and registry-only rows have no cache ownership.
        private sealed record Installation(string Id, string Directory, string Manifest);
        private static readonly ConditionalWeakTable<ApplicationUninstallerEntry, Installation> Installations = new();

        internal static void CopyInstallation(ApplicationUninstallerEntry target, ApplicationUninstallerEntry source)
        {
            if (Installations.TryGetValue(source, out var installation) && target.RatingId == source.RatingId)
            {
                target.InstallLocation = installation.Directory;
                Installations.AddOrUpdate(target, installation);
            }
        }

        internal static string SteamHelperPath { get; } = Path.Combine(UninstallToolsGlobalConfig.AssemblyLocation, @"SteamHelper.exe");

        #region IIndependantUninstallerFactory

        public IList<ApplicationUninstallerEntry> GetUninstallerEntries(
            ListGenerationProgress.ListGenerationCallback progressCallback)
        {
            var registered = FactoryTools.HasRegistration(Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath") ||
                             FactoryTools.HasRegistration(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath") ||
                             FactoryTools.HasRegistration(Registry.LocalMachine, @"SOFTWARE\Classes\steam\Shell\Open\Command", "");
            return ReadInventory(registered, args => FactoryTools.StartHelperAndReadOutput(SteamHelperPath, args));
        }

        private static IList<ApplicationUninstallerEntry> ReadInventory(bool registered, Func<string, string> query)
        {
            if (!registered) return new InventoryResult();
            var steamLocation = query("steam")?.Trim().TrimEnd('\\', '/');
            if (!FactoryTools.IsLocalPath(steamLocation) ||
                !FactoryTools.IsLocalWithoutLinks(Path.Combine(steamLocation, "Steam.exe")) ||
                !File.Exists(Path.Combine(steamLocation, "Steam.exe")))
                return new InventoryResult { IsIncomplete = true };

            var output = query("l /i");
            var results = new InventoryResult();
            results.AddRange(ParseGames(output));
            results.CheckHelperOutput(output);
            if (output == null) return results;

            results.Add(new ApplicationUninstallerEntry
            {
                AboutUrl = @"http://steampowered.com/",
                InstallLocation = steamLocation,
                DisplayIcon = Path.Combine(steamLocation, "Steam.exe"),
                DisplayName = "Steam",
                UninstallerKind = UninstallerType.Nsis,
                UninstallString = $"\"{Path.Combine(steamLocation, "uninstall.exe")}\"",
                IsOrphaned = false,
                RatingId = "Steam",
                IsValid = File.Exists(Path.Combine(steamLocation, "uninstall.exe")),
                InstallDate = Directory.GetCreationTime(steamLocation),
                Publisher = "Valve Corporation",
                // Prevent very long size scan in case of many games, the install itself is about 600-800MB
                EstimatedSize = FileSize.FromKilobytes(1024 * 700)
            });

            return results;
        }

        private static IEnumerable<ApplicationUninstallerEntry> ParseGames(string output)
        {
            foreach (var data in FactoryTools.ExtractAppDataSetsFromHelperOutput(output))
            {
                var rating = "Steam App " + data.GetValueOrDefault("AppId");
                if (!TryGetAppId(rating, out var id) ||
                    !data.TryGetValue("ManifestPath", out var manifest) ||
                    !FactoryTools.IsLocalWithoutLinks(manifest) ||
                    !Path.GetFileName(manifest).Equals($"appmanifest_{id}.acf", StringComparison.OrdinalIgnoreCase))
                    continue;

                var name = data.GetValueOrDefault("Name");
                var entry = new ApplicationUninstallerEntry
                {
                    DisplayName = string.IsNullOrWhiteSpace(name) ? rating : name,
                    UninstallString = $"\"{SteamHelperPath}\" uninstall {id}",
                    UninstallerKind = UninstallerType.Steam,
                    IsValid = true,
                    RatingId = rating
                };

                if (long.TryParse(data.GetValueOrDefault("SizeOnDisk"), out var bytes) && bytes > 0)
                    entry.EstimatedSize = FileSize.FromBytes(bytes);

                if (data.TryGetValue("InstallDirectory", out var path) && FactoryTools.IsLocalWithoutLinks(path))
                {
                    var directory = new DirectoryInfo(path);
                    var library = directory.Parent?.Parent;
                    if (directory.Exists && library != null && library.Name.Equals("steamapps", StringComparison.OrdinalIgnoreCase)
                        && directory.Parent.Name.Equals("common", StringComparison.OrdinalIgnoreCase)
                        && library.FullName.Equals(Path.GetDirectoryName(manifest), StringComparison.OrdinalIgnoreCase))
                    {
                        entry.InstallLocation = directory.FullName;
                        Installations.Add(entry, new Installation(id, directory.FullName, manifest));
                    }
                }

                yield return entry;
            }
        }

        public bool IsEnabled() => UninstallToolsGlobalConfig.ScanSteam;
        public string DisplayName => Localisation.Progress_AppStores_Steam;

        #endregion

        #region IJunkCreator

        private static readonly string[] TempFolderNames = { "downloading", "shadercache", "temp" };
        public void Setup(ICollection<ApplicationUninstallerEntry> allUninstallers) { }
        public IEnumerable<IJunkResult> FindJunk(ApplicationUninstallerEntry target)
        {
            if (target.UninstallerKind != UninstallerType.Steam || !TryGetAppId(target.RatingId, out var id) ||
                !Installations.TryGetValue(target, out var installation) || installation.Id != id ||
                !string.Equals(installation.Directory, target.InstallLocation, StringComparison.OrdinalIgnoreCase))
                return Enumerable.Empty<IJunkResult>();

            var results = new List<IJunkResult>();
            try
            {
                // An existing or unreadable manifest might belong to an active or reinstalled game.
                try { _ = File.GetAttributes(installation.Manifest); return results; }
                catch (FileNotFoundException) { }

                var library = Path.GetDirectoryName(installation.Manifest);
                foreach (var folder in TempFolderNames)
                {
                    var path = Path.Combine(library, folder, id);
                    if (!FactoryTools.IsLocalWithoutLinks(path) || !Directory.Exists(path)) continue;
                    var junk = new FileSystemJunk(new DirectoryInfo(path), target, this);
                    junk.Confidence.Add(ConfidenceRecords.ExplicitConnection);
                    junk.Confidence.Add(4);
                    results.Add(junk);
                }
            }
            catch (SystemException e)
            {
                Trace.WriteLine(e);
            }
            return results;
        }

        public string CategoryName { get; } = Localisation.UninstallerType_Steam;

        #endregion
    }
}

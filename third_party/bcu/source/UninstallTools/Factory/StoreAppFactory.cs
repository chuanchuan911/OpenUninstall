/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): defer GDI IconBitmap decoding during FastStartupMode (host loads DisplayIcon PNG lazily).
    Modified by OpenUninstall (2026): fail closed on missing protection metadata and route exports through the checked helper.
    Modified by OpenUninstall (2026): flag failed, empty or entirely unreadable Store queries.
    Modified by OpenUninstall (2026): require a final count from the shipped helper and detect incomplete lists.
*/

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text.RegularExpressions;
using System.IO;
using System.Linq;
using Klocman.Native;
using Klocman.Tools;
using UninstallTools.Properties;

namespace UninstallTools.Factory
{
    public class StoreAppFactory : IIndependantUninstallerFactory
    {
        private static string HelperPath { get; } = Path.Combine(UninstallToolsGlobalConfig.AssemblyLocation, @"StoreAppHelper.exe");

        private static bool IsPackageFullName(string name) => !string.IsNullOrEmpty(name) && name.Length <= 256 &&
            Regex.IsMatch(name, @"\A[A-Za-z0-9.-]+_[0-9]+(?:\.[0-9]+){3}_[A-Za-z0-9]+_[A-Za-z0-9.-]*_[A-Za-z0-9]+\z");

        internal static string GetHelperCommand(string fullName)
        {
            if (!IsPackageFullName(fullName)) throw new ArgumentException("Invalid package full name", nameof(fullName));
            return $"\"{HelperPath}\" /uninstall \"{fullName}\"";
        }

        public static string GetPowerShellRemoveCommand(string fullName)
        {
            if (!IsPackageFullName(fullName)) throw new ArgumentException("Invalid package full name", nameof(fullName));
            // Export must pass through the same live protection check as an in-app removal.
            return $"& '{HelperPath.Replace("'", "''")}' /uninstall '{fullName}'";
        }

        /// <summary>
        /// Convert supplied store app entries to power shell uninstall commands. Non-store app entries are ignored.
        /// </summary>
        public static string[] ToPowerShellRemoveCommands(IEnumerable<ApplicationUninstallerEntry> appEntries)
        {
            return appEntries.Where(x => x.UninstallerKind == UninstallerType.StoreApp &&
                    !x.IsProtected && !x.SystemComponent && IsPackageFullName(x.Comment))
                .Select(x => GetPowerShellRemoveCommand(x.Comment))
                .ToArray();
        }

        public IList<ApplicationUninstallerEntry> GetUninstallerEntries(
            ListGenerationProgress.ListGenerationCallback progressCallback)
        {
            var output = FactoryTools.StartHelperAndReadOutput(HelperPath, "/query");
            return ReadCompletedQuery(output);
        }

        private const string EndMarker = "#OU-Store-v1 ";

        // Unframed records remain readable, but only complete helper responses can prove absence.
        private static InventoryResult ReadCompletedQuery(string output)
        {
            var rows = ParseInventory(output);
            if (output == null || !output.Contains(EndMarker, StringComparison.Ordinal)) rows.IsIncomplete = true;
            return rows;
        }

        private static InventoryResult ParseInventory(string output)
        {
            var results = new InventoryResult();
            int? expected = null;
            var marker = output?.IndexOf(EndMarker, StringComparison.Ordinal) ?? -1;
            if (marker >= 0)
            {
                var count = output[(marker + EndMarker.Length)..].TrimEnd('\r', '\n');
                if ((marker == 0 || output[marker - 1] == '\n') &&
                    int.TryParse(count, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var parsed) &&
                    count == parsed.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    expected = parsed;
                else
                    results.IsIncomplete = true;
                output = output[..marker];
            }

            var windowsPath = WindowsTools.GetEnvironmentPath(CSIDL.CSIDL_WINDOWS);

            foreach (var data in FactoryTools.ExtractAppDataSetsFromHelperOutput(output))
            {
                if (!data.TryGetValue("InstalledLocation", out var path) || !FactoryTools.IsLocalPath(path) || !Directory.Exists(path)) continue;

                if (!data.TryGetValue("FullName", out var fullName) || !IsPackageFullName(fullName)) continue;
                var separatorIndex = fullName.IndexOf("_", StringComparison.Ordinal);
                var uninstallStr = GetHelperCommand(fullName);
                var isProtected = !bool.TryParse(data.GetValueOrDefault("IsProtected"), out var flag) || flag ||
                    string.IsNullOrEmpty(windowsPath) ||
                    path.Equals(windowsPath, StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith(windowsPath.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
                if (isProtected) uninstallStr = null;
                var result = new ApplicationUninstallerEntry
                {
                    Comment = fullName,
                    CacheIdOverride = fullName,
                    RatingId = separatorIndex >= 0 ? fullName.Substring(0, separatorIndex) : fullName,
                    UninstallString = uninstallStr,
                    QuietUninstallString = uninstallStr,
                    RawDisplayName = string.IsNullOrEmpty(data.GetValueOrDefault("DisplayName")) ? fullName : data["DisplayName"],
                    Publisher = data.GetValueOrDefault("PublisherDisplayName"),
                    IsValid = true,
                    UninstallerKind = UninstallerType.StoreApp,
                    InstallLocation = path,
                    InstallDate = Directory.GetCreationTime(path),
                    IsProtected = isProtected,
                    SystemComponent = isProtected
                };

                if (data.TryGetValue("Logo", out var logoPath) && FactoryTools.IsLocalPath(logoPath) && File.Exists(logoPath))
                {
                    result.DisplayIcon = logoPath;
                    if (!UninstallToolsGlobalConfig.FastStartupMode)
                    {
                        try
                        {
                            using var bitmap = new Bitmap(logoPath);
                            result.IconBitmap = DrawingTools.IconFromImage(bitmap);
                        }
                        catch
                        {
                            result.DisplayIcon = null;
                            result.IconBitmap = null;
                        }
                    }
                }

                results.Add(result);
            }

            if (expected != null)
            {
                if (expected != results.Count || (expected == 0 && !string.IsNullOrWhiteSpace(output)) ||
                    results.Select(row => row.Comment).Distinct(StringComparer.OrdinalIgnoreCase).Count() != results.Count)
                    results.IsIncomplete = true;
            }
            else results.CheckHelperOutput(output, allowEmpty: false);
            return results;
        }

        public bool IsEnabled() => UninstallToolsGlobalConfig.ScanStoreApps;
        public string DisplayName => Localisation.Progress_AppStores_WinStore;
    }
}

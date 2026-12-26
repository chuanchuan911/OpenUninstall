/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): validate uninstall key scope and look up only exact MSI product records.
*/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Klocman.IO;
using Klocman.Tools;
using UninstallTools.Junk.Confidence;
using UninstallTools.Junk.Containers;
using UninstallTools.Properties;

namespace UninstallTools.Junk.Finders.Registry
{
    public class UninstallerKeySearcher : JunkCreatorBase
    {
        private static readonly IEnumerable<string> InstallerSubkeyPaths;

        static UninstallerKeySearcher()
        {
            InstallerSubkeyPaths = new[]
            {
                @"SOFTWARE\Classes\Installer\Products",
                @"SOFTWARE\Classes\Installer\Features"
            };

            try
            {
                var currentUserId = WindowsTools.GetUserSid().Value;
                if (string.IsNullOrEmpty(currentUserId) || currentUserId.Length <= 9)
                    return;

                var currentUserInstallerDataPath = Path.Combine(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData",
                    currentUserId);

                InstallerSubkeyPaths = InstallerSubkeyPaths.Concat(new []
                {
                    Path.Combine(currentUserInstallerDataPath, "Products")
                });
            }
            catch (SystemException ex)
            {
                Trace.WriteLine(ex);
            }
        }

        public override IEnumerable<IJunkResult> FindJunk(ApplicationUninstallerEntry target)
        {
            if (IsUninstallKey(target.RegistryPath) &&
                !GetOtherUninstallers(target).Any(x => string.Equals(x.RegistryPath, target.RegistryPath, StringComparison.OrdinalIgnoreCase)))
            {
                using var key = RegistryTools.OpenRegistryKey(target.RegistryPath, false, true);
                if (key?.GetValue("DisplayName") is string name &&
                    string.Equals(name, target.DisplayName, StringComparison.OrdinalIgnoreCase) &&
                    MatchesIfKnown(target.Publisher, key.GetValue("Publisher") as string) &&
                    MatchesIfKnown(target.DisplayVersion, key.GetValue("DisplayVersion") as string))
                {
                    var node = new RegistryKeyJunk(key.Name, target, this);
                    node.Confidence.Add(ConfidenceRecords.IsUninstallerRegistryKey);
                    // The key still exists. A reinstallation may have reused it.
                    node.Confidence.Add(ConfidenceRecords.ManualReview);
                    yield return node;
                }
            }

            if (target.UninstallerKind != UninstallerType.Msiexec || target.BundleProviderKey == Guid.Empty ||
                GetOtherUninstallers(target).Any(x => x.BundleProviderKey == target.BundleProviderKey))
                yield break;

            var product = MsiTools.ConvertBetweenUpgradeAndProductCode(target.BundleProviderKey).ToString("N");
            foreach (var parent in InstallerSubkeyPaths)
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(parent + "\\" + product, false);
                if (key == null) continue;
                var node = new RegistryKeyJunk(key.Name, target, this);
                node.Confidence.Add(ConfidenceRecords.ExplicitConnection);
                node.Confidence.Add(ConfidenceRecords.ManualReview);
                yield return node;
            }
        }

        private static bool MatchesIfKnown(string expected, string actual) =>
            string.IsNullOrEmpty(expected) || string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);

        private static bool IsUninstallKey(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Contains('/') || path.Contains('\0')) return false;
            foreach (var root in new[] { SoftwareRegKeyScanner.KeyLm, SoftwareRegKeyScanner.KeyLmWow,
                         SoftwareRegKeyScanner.KeyCu, SoftwareRegKeyScanner.KeyCuWow })
            {
                var prefix = root + @"\Microsoft\Windows\CurrentVersion\Uninstall\";
                if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                var leaf = path[prefix.Length..];
                return leaf.Length > 0 && leaf == leaf.Trim() && !leaf.Contains('\\') && leaf != "." && leaf != "..";
            }
            return false;
        }

        public override string CategoryName => Localisation.Junk_UninstallerKey_GroupName;
    }
}

/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): match provider identities by source and scope, require directory boundaries for orphan evidence.
*/

using System;
using System.Diagnostics;
using System.IO;
using Klocman.Extensions;
using Klocman.Tools;

namespace UninstallTools.Factory
{
    public static class ApplicationEntryTools
    {
        internal static bool IsProvider(ApplicationUninstallerEntry entry) =>
            entry.UninstallerKind is UninstallerType.Steam or UninstallerType.StoreApp or UninstallerType.Oculus
                or UninstallerType.Chocolatey or UninstallerType.WindowsFeature or UninstallerType.WindowsUpdate ||
            entry.UninstallerKind == UninstallerType.PowerShell && string.IsNullOrEmpty(entry.RegistryPath) &&
            (entry.RatingId == "Scoop" || entry.RatingId?.StartsWith("Scoop ", StringComparison.Ordinal) == true);

        internal static bool IsInventoryOnly(ApplicationUninstallerEntry entry) =>
            entry.UninstallerKind == UninstallerType.Oculus ||
            entry.UninstallerKind == UninstallerType.StoreApp && (entry.IsProtected || entry.SystemComponent) ||
            entry.IsProtected && IsProvider(entry);

        internal static bool InDirectory(string file, string directory)
        {
            if (string.IsNullOrEmpty(file) || string.IsNullOrEmpty(directory) ||
                !Path.IsPathFullyQualified(file) || !Path.IsPathFullyQualified(directory)) return false;
            try
            {
                var parent = Path.GetFullPath(directory).TrimEnd('\\', '/');
                return parent.Length > 2 && Path.GetFullPath(file).StartsWith(parent + "\\", StringComparison.OrdinalIgnoreCase);
            }
            catch (SystemException) { return false; }
        }

        /// <summary>
        /// Try to figure out if base uninstaller entry and other entry are pointing to the same application.
        /// Minimum score changes how similar the applications have to be (best use small values, higher is harder)
        /// Suggested min score is 1
        /// </summary>
        public static bool AreEntriesRelated(ApplicationUninstallerEntry baseEntry,
            ApplicationUninstallerEntry otherEntry, int minimumScore)
        {
            var score = AreEntriesRelated(baseEntry, otherEntry);
            return score > minimumScore;
        }

        /// <summary>
        /// Check how related are the two entries.
        /// Values above 0 mean there is good confidence
        /// </summary>
        public static int AreEntriesRelated(ApplicationUninstallerEntry baseEntry, ApplicationUninstallerEntry otherEntry)
        {
            if (IsProvider(baseEntry) || IsProvider(otherEntry))
            {
                if (baseEntry.UninstallerKind != otherEntry.UninstallerKind ||
                    !IsProvider(baseEntry) || !IsProvider(otherEntry)) return -1;
                var id = baseEntry.UninstallerKind == UninstallerType.StoreApp ? baseEntry.Comment : baseEntry.RatingId;
                var otherId = otherEntry.UninstallerKind == UninstallerType.StoreApp ? otherEntry.Comment : otherEntry.RatingId;
                if (string.IsNullOrWhiteSpace(id) || !string.Equals(id, otherId, StringComparison.OrdinalIgnoreCase)) return -1;
                if (baseEntry.UninstallerKind == UninstallerType.Steam && !SteamFactory.TryGetAppId(id, out _)) return -1;
                if (baseEntry.UninstallerKind is UninstallerType.Oculus or UninstallerType.PowerShell &&
                    !string.Equals(baseEntry.InstallLocation, otherEntry.InstallLocation, StringComparison.OrdinalIgnoreCase))
                    return -1;
                return 100;
            }
            if (!string.IsNullOrEmpty(baseEntry.RegistryPath) && !string.IsNullOrEmpty(otherEntry.RegistryPath))
                return string.Equals(baseEntry.RegistryPath, otherEntry.RegistryPath, StringComparison.OrdinalIgnoreCase) ? 100 : -1;
            if (baseEntry.BundleProviderKey != Guid.Empty && otherEntry.BundleProviderKey != Guid.Empty &&
                baseEntry.BundleProviderKey != otherEntry.BundleProviderKey) return -1;
            if (!string.IsNullOrEmpty(baseEntry.InstallLocation) &&
                PathTools.PathsEqual(baseEntry.InstallLocation, otherEntry.InstallLocation))
                return 100;

            if (!string.IsNullOrEmpty(baseEntry.UninstallString))
            {
                if (PathTools.PathsEqual(baseEntry.UninstallString, otherEntry.UninstallString))
                    return 100;

                if (otherEntry.IsOrphaned 
                    && !string.IsNullOrEmpty(otherEntry.InstallLocation) 
                    && InDirectory(baseEntry.UninstallerFullFilename, otherEntry.InstallLocation))
                    return 100;
            }

            if (otherEntry.IsOrphaned 
                && !string.IsNullOrEmpty(baseEntry.UninstallerLocation) && !string.IsNullOrEmpty(otherEntry.InstallLocation)
                && InDirectory(baseEntry.UninstallerLocation, otherEntry.InstallLocation))
                return 100;
            
            if (otherEntry.IsOrphaned && !string.IsNullOrEmpty(baseEntry.InstallLocation)) return -1;

            var score = 0;

            if(!string.IsNullOrEmpty(baseEntry.RatingId) && !string.IsNullOrEmpty(otherEntry.RatingId))
                AddScore(ref score, -5, 0, 10, baseEntry.RatingId == otherEntry.RatingId);

            if (!string.IsNullOrEmpty(baseEntry.InstallLocation) && !string.IsNullOrEmpty(otherEntry.InstallLocation))
                AddScore(ref score, -8, 0, -3, baseEntry.InstallLocation.Contains(otherEntry.InstallLocation,
                    StringComparison.InvariantCultureIgnoreCase));

            AddScore(ref score, -5, 0, 3, baseEntry.Is64Bit != MachineType.Unknown && otherEntry.Is64Bit != MachineType.Unknown ? baseEntry.Is64Bit == otherEntry.Is64Bit : null);
            AddScore(ref score, -3, -1, 5, CompareDates(baseEntry.InstallDate, otherEntry.InstallDate));

            AddScore(ref score, -2, 0, 5, CompareStrings(baseEntry.DisplayVersion, otherEntry.DisplayVersion, true));
            AddScore(ref score, -5, 0, 5, CompareStrings(baseEntry.Publisher, otherEntry.Publisher));

            // Check if base entry was installed from inside other entry's install directory
            if (string.IsNullOrEmpty(baseEntry.InstallLocation) && !string.IsNullOrEmpty(baseEntry.InstallSource) &&
                !string.IsNullOrEmpty(otherEntry.InstallLocation) && otherEntry.InstallLocation.Length >= 5)
            {
                AddScore(ref score, 0, 0, 5, baseEntry.InstallSource.Contains(
                    otherEntry.InstallLocation, StringComparison.InvariantCultureIgnoreCase));
            }

            var nameSimilarity = CompareStrings(baseEntry.DisplayName, otherEntry.DisplayName);
            AddScore(ref score, -5, -2, 8, nameSimilarity);
            if (!nameSimilarity.HasValue || nameSimilarity == false)
            {
                var trimmedSimilarity = CompareStrings(baseEntry.DisplayNameTrimmed, otherEntry.DisplayNameTrimmed);
                // Don't risk it if names can't be compared at all
                //if (!trimmedSimilarity.HasValue && !nameSimilarity.HasValue) return false;
                AddScore(ref score, -5, -2, 8, trimmedSimilarity);
            }

            try
            {
                AddScore(ref score, -2, -2, 5, CompareStrings(baseEntry.DisplayNameTrimmed.Length < 5 ? 
                    baseEntry.DisplayName : baseEntry.DisplayNameTrimmed, Path.GetFileName(otherEntry.InstallLocation)));
            }
            catch (Exception ex)
            {
                Debug.Fail(ex.Message);
            }
            //Debug.Assert(score <= 0);
            return score;
        }

        /// <summary>
        /// Check if dates are very close together, or if they differ by a few hours.
        /// Result is null if the length of the difference can't be compared confidently.
        /// </summary>
        private static bool? CompareDates(DateTime a, DateTime b)
        {
            if (a.IsDefault() || b.IsDefault())
                return null;

            var totalHours = Math.Abs((a - b).TotalHours);

            if (totalHours > 40) return null;

            if (totalHours <= 1)
                return true;

            // One of the dates is lacking time part, so can't be compared
            if (a.TimeOfDay.TotalSeconds < 1 || b.TimeOfDay.TotalSeconds < 1)
                return null;

            return totalHours <= 1;
        }

        private static bool? CompareStrings(string a, string b, bool relaxMatchRequirement = false)
        {
            var lengthRequirement = !relaxMatchRequirement ? 5 : 4;
            if (a == null || (a.Length < lengthRequirement) || b == null || b.Length < lengthRequirement)
                return null;

            if (relaxMatchRequirement)
            {
                if (a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal))
                    return true;
            }

            var changesRequired = Sift4.SimplestDistance(a, b, 3);
            return changesRequired == 0 || changesRequired < a.Length / 6;
        }

        private static void AddScore(ref int score, int failScore, int unsureScore, int successScore, bool? testResult)
        {
            if (!testResult.HasValue) score += unsureScore;
            else score = testResult.Value ? score + successScore : score + failScore;
        }

        /// <summary>
        ///     Check if path points to the windows installer program or to a .msi package
        /// </summary>
        /// <param name="path"></param>
        /// <returns></returns>
        public static bool PathPointsToMsiExec(string path)
        {
            if (string.IsNullOrEmpty(path))
                return false;

            return path.ContainsAny(new[] { "msiexec ", "msiexec.exe" }, StringComparison.OrdinalIgnoreCase)
                   || path.EndsWith(".msi", StringComparison.OrdinalIgnoreCase);
        }

        public static string CleanupDisplayVersion(string version)
        {
            return version?.Replace(", ", ".").Replace(". ", ".").Replace(",", ".").Replace(". ", ".").Trim();
        }

        public static string ExtractDirectoryName(string uninstallerLocation)
        {
            if (!string.IsNullOrEmpty(uninstallerLocation))
            {
                try
                {
                    return Path.GetDirectoryName(uninstallerLocation);
                }
                catch (ArgumentException) { }
                catch (PathTooLongException) { }
            }

            return null;
        }

        public static string ExtractFullFilename(string uninstallString)
        {
            if (!string.IsNullOrEmpty(uninstallString))
            {
                try
                {
                    var fileName = ProcessTools.SeparateArgsFromCommand(uninstallString).FileName;

                    Debug.Assert(!string.IsNullOrEmpty(fileName?.Trim()),
                        $@"SeparateArgsFromCommand failed for {fileName}");

                    return fileName;
                }
                catch (ArgumentException) { }
                catch (FormatException) { }
            }

            return null;
        }
    }
}
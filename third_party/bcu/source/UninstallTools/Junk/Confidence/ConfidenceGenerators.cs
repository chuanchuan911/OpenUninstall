/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): use exact normalized names, version boundaries and publisher ownership.
*/

using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;

namespace UninstallTools.Junk.Confidence
{
    public static class ConfidenceGenerators
    {
        public static IEnumerable<ConfidenceRecord> GenerateConfidence(string itemName, ApplicationUninstallerEntry applicationUninstallerEntry)
        {
            return GenerateConfidence(itemName, null, 0, applicationUninstallerEntry);
        }

        internal static IEnumerable<ConfidenceRecord> GenerateConfidence(string itemName, string itemParentPath, int level,
            ApplicationUninstallerEntry applicationUninstallerEntry)
        {
            if (MatchStringToProductName(applicationUninstallerEntry, itemName) < 0)
                yield break;

            yield return ConfidenceRecords.ProductNamePerfectMatch;
            if (ItemNameEqualsCompanyName(applicationUninstallerEntry, itemName))
                yield return ConfidenceRecords.ItemNameEqualsCompanyName;

            if (level > 0)
            {
                var publisher = Normalize(applicationUninstallerEntry.PublisherTrimmed);
                if (publisher.Length > 0)
                    yield return Same(publisher, Normalize(Path.GetFileName(itemParentPath)))
                        ? ConfidenceRecords.CompanyNameMatch
                        : ConfidenceRecords.CompanyNameDidNotMatch;
            }

            if (UninstallToolsGlobalConfig.IsKnownFolder(itemParentPath))
                yield return ConfidenceRecords.DirectlyInsideKnownFolder;
        }

        private static string Normalize(string text) => (text ?? "").Replace('_', ' ').Trim();
        private static bool Same(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);

        // Strip only a separate numeric version. DisplayNameTrimmed also drops "Helper", "CE" and product digits.
        internal static int MatchStringToProductName(ApplicationUninstallerEntry entry, string str)
        {
            var name = Normalize(str);
            if (name.Length < 2 || (name.Length <= 4 && !name.Any(c => c is >= '\u3400' and <= '\u9fff')) ||
                !name.Any(char.IsLetter)) return -1;

            var product = Normalize(entry.DisplayName);
            var publisher = Normalize(entry.PublisherTrimmed);
            if (Same(product, name)) return 0;
            if (Same(publisher, name)) return -1;
            var lastSpace = product.LastIndexOf(' ');
            if (lastSpace > 0)
            {
                var suffix = product[(lastSpace + 1)..];
                if (suffix.StartsWith('v') || suffix.StartsWith('V')) suffix = suffix[1..];
                if (suffix.Split('.').All(x => x.Length > 0 && x.All(char.IsAsciiDigit)))
                    product = product[..lastSpace].TrimEnd();
            }

            if (Same(product, name)) return 0;
            return publisher.Length >= 2 && Same(product, publisher + " " + name) ? 0 : -1;
        }

        internal static bool ItemNameEqualsCompanyName(ApplicationUninstallerEntry entry, string itemName) =>
            Same(Normalize(entry.PublisherTrimmed), Normalize(itemName));

        internal static bool HasOtherOwner(ApplicationUninstallerEntry target, IEnumerable<ApplicationUninstallerEntry> entries,
            string name, string parent = null)
        {
            var folder = Normalize(parent);
            return entries.Any(x => x != target &&
                (MatchStringToProductName(x, name) >= 0 || ItemNameEqualsCompanyName(x, name)) &&
                (folder.Length == 0 || !Same(folder, Normalize(target.PublisherTrimmed)) ||
                 string.IsNullOrWhiteSpace(x.PublisherTrimmed) || Same(folder, Normalize(x.PublisherTrimmed))));
        }
    }
}

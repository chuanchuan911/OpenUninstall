// SPDX-License-Identifier: Apache-2.0
// Added by OpenUninstall (2026). A Burn bundle id is not an MSI product id.
using System;
using System.IO;
using System.Text.RegularExpressions;

namespace UninstallTools.Uninstaller
{
    public static class MsiCommandIdentity
    {
        // Accept one action on one product. Do not infer a product from the cache folder,
        // registry display name, an arbitrary GUID in a path or an unrelated quiet string.
        private const string Flag = @"(?:[/-](?:q[nbfr]?[+!-]?|quiet|passive|norestart)|REBOOT=ReallySuppress)";
        private const string Product = @"(?<code>\{[0-9A-F-]{36}\})";
        private static readonly Regex Command = new(
            @"^\s*(?:""(?<exe>[^""]+)""|(?<exe>[^""\s]+))\s+(?:" + Flag + @"\s+)*" +
            @"[/-](?:[ix]\s*|uninstall\s+)(?:""" + Product + @"""|" + Product + @")" +
            @"(?:\s+" + Flag + @")*\s*\z",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking,
            TimeSpan.FromMilliseconds(250));

        public static bool IsTrustedExecutable(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (path.Equals("msiexec", StringComparison.OrdinalIgnoreCase) ||
                path.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase)) return true;
            foreach (var folder in new[] { Environment.SystemDirectory, Environment.GetFolderPath(Environment.SpecialFolder.SystemX86) })
                if (folder.Length > 0 && string.Equals(path, Path.Combine(folder, "msiexec.exe"), StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        public static bool TryRead(ApplicationUninstallerEntry entry, string command, out Guid product)
        {
            product = Guid.Empty;
            if (string.IsNullOrWhiteSpace(command) || command.Length > 32767 ||
                command.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0) return false;
            var match = Command.Match(Environment.ExpandEnvironmentVariables(command));
            if (!match.Success || !IsTrustedExecutable(match.Groups["exe"].Value) ||
                !Guid.TryParseExact(match.Groups["code"].Value, "B", out var parsed) || parsed == Guid.Empty)
                return false;
            if (entry.BundleProviderKey != Guid.Empty && entry.BundleProviderKey != parsed) return false;
            if (Guid.TryParse(entry.RegistryKeyName, out var registered) && registered != parsed) return false;
            if (Guid.TryParse(Path.GetFileName(entry.RegistryPath), out var pathId) && pathId != parsed) return false;
            product = parsed;
            return true;
        }
    }
}

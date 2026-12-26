/*
    Apache License Version 2.0
    Added by OpenUninstall (2026): common path and ownership checks for junk scanners.
*/

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace UninstallTools.Junk
{
    internal static class JunkPath
    {
        private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();
        private static readonly Lazy<string[]> ProtectedRoots = new(() =>
            UninstallToolsGlobalConfig.KnownFolderList.Concat(UninstallToolsGlobalConfig.JunkSearchDirs)
                .Append(Path.GetTempPath())
                .Concat(Enum.GetValues<Environment.SpecialFolder>()
                    .Select(folder => Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify)))
                .Select(Normalize).Where(x => x != null).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());

        // Do not turn relative, device, UNC, alternate-stream or traversal input into a local target.
        internal static string Normalize(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            value = value.Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
                value = value[1..^1];

            if (value.Length < 4 || !char.IsAsciiLetter(value[0]) || value[1] != ':' ||
                value[2] is not ('\\' or '/'))
                return null;

            value = value.Replace('/', '\\').TrimEnd('\\');
            if (value.Length < 4 || value[3..].Split('\\').Any(segment =>
                segment.Length == 0 || segment.EndsWith('.') || segment.EndsWith(' ') ||
                segment.IndexOfAny(InvalidChars) >= 0))
                return null;
            return value;
        }

        internal static bool Within(string root, string path, bool includeRoot = true)
        {
            return IsWithinNormalized(Normalize(root), Normalize(path), includeRoot);
        }

        private static bool IsWithinNormalized(string root, string path, bool includeRoot = true)
        {
            return root != null && path != null &&
                   ((includeRoot && path.Equals(root, StringComparison.OrdinalIgnoreCase)) ||
                    (path.Length > root.Length && path[root.Length] == '\\' &&
                     path.StartsWith(root, StringComparison.OrdinalIgnoreCase)));
        }

        internal static bool Overlap(string first, string second)
        {
            first = Normalize(first);
            second = Normalize(second);
            return IsWithinNormalized(first, second) || IsWithinNormalized(second, first);
        }

        internal static IEnumerable<string> Locations(ApplicationUninstallerEntry entry)
        {
            yield return entry.InstallLocation;
            yield return entry.UninstallerLocation;
        }

        internal static bool OverlapsNormalizedLocations(string candidate, IEnumerable<string> locations)
        {
            var path = Normalize(candidate);
            return path == null || locations.Any(other => IsWithinNormalized(path, other) || IsWithinNormalized(other, path));
        }

        internal static bool IsProtected(string path)
        {
            var normalized = Normalize(path);
            if (normalized == null) return true;
            return Within(UninstallToolsGlobalConfig.WindowsDirectory, normalized) ||
                   Overlap(UninstallToolsGlobalConfig.AppLocation, normalized) ||
                   ProtectedRoots.Value.Any(root => IsWithinNormalized(normalized, root)) ||
                   UninstallToolsGlobalConfig.GetAllProgramFiles().Any(root => Within(normalized, root));
        }

        // A missing COM module is actionable only if the checked prefix is local and accessible.
        // File.Exists also returns false for access errors, so distinguish missing components explicitly.
        internal static bool IsMissingLocalFile(string path)
        {
            var normalized = Normalize(path);
            if (normalized == null) return false;
            try
            {
                var drive = new DriveInfo(normalized);
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) return false;
                var current = drive.RootDirectory.FullName;
                foreach (var segment in normalized[3..].Split('\\'))
                {
                    current = Path.Combine(current, segment);
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
                }
            }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
            catch (SystemException) { return false; }
            return false;
        }

        internal static bool IsLocalTree(FileSystemInfo item)
        {
            if (item == null || Normalize(item.FullName) == null) return false;
            try
            {
                if (new DriveInfo(item.FullName).DriveType != DriveType.Fixed) return false;
                // Inspect a junction before querying anything reached through it.
                var chain = new Stack<FileSystemInfo>();
                for (var current = item; current != null; current = current is DirectoryInfo dir ? dir.Parent : ((FileInfo)current).Directory)
                    chain.Push(current);
                foreach (var current in chain)
                {
                    current.Refresh();
                    if (!current.Exists || (current.Attributes & FileAttributes.ReparsePoint) != 0)
                        return false;
                }
                return true;
            }
            catch (SystemException)
            {
                return false;
            }
        }
    }
}

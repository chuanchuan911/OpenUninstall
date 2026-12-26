/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): enforce exact Steam AppID token boundary matching and path-segment prefix matching, and remove Debug.Fail dialogs.
    Modified by OpenUninstall (2026): bound link traversal, require private targets and parse the Steam launch operand.
    Modified by OpenUninstall (2026): leave startup links to the scanner that checks their original identity.
*/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Klocman.Native;
using Klocman.Tools;
using UninstallTools.Junk.Confidence;
using UninstallTools.Junk.Containers;
using UninstallTools.Properties;

namespace UninstallTools.Junk.Finders.Misc
{
    public class ShortcutJunk : JunkCreatorBase
    {
        private ICollection<Shortcut> _links;

        public override void Setup(ICollection<ApplicationUninstallerEntry> allUninstallers)
        {
            base.Setup(allUninstallers);

            _links = GetShortcuts();
        }

        private static IEnumerable<string> GetLnkFilesSafe(CSIDL directory, SearchOption option)
        {
            try
            {
                var root = new DirectoryInfo(WindowsTools.GetEnvironmentPath(directory));
                if (!JunkPath.IsLocalTree(root)) return Array.Empty<string>();
                return root.EnumerateFileSystemInfos("*", new EnumerationOptions
                {
                    RecurseSubdirectories = option == SearchOption.AllDirectories,
                    MaxRecursionDepth = 8,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
                }).Take(8192).OfType<FileInfo>().Where(file => file.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
                    .Take(2048).Select(x => x.FullName).ToArray();
            }
            catch (Exception ex)
            {
                Trace.WriteLine(ex);
            }
            return Enumerable.Empty<string>();
        }

        private static List<Shortcut> GetShortcuts()
        {
            var files = GetLnkFilesSafe(CSIDL.CSIDL_PROGRAMS, SearchOption.AllDirectories)
                .Concat(GetLnkFilesSafe(CSIDL.CSIDL_COMMON_PROGRAMS, SearchOption.AllDirectories))
                .Concat(GetLnkFilesSafe(CSIDL.CSIDL_DESKTOPDIRECTORY, SearchOption.TopDirectoryOnly))
                .Concat(GetLnkFilesSafe(CSIDL.CSIDL_COMMON_DESKTOPDIRECTORY, SearchOption.TopDirectoryOnly));
            return ResolveShortcuts(files, WindowsTools.GetEnvironmentPath(CSIDL.CSIDL_STARTUP),
                WindowsTools.GetEnvironmentPath(CSIDL.CSIDL_COMMON_STARTUP));
        }

        private static List<Shortcut> ResolveShortcuts(IEnumerable<string> files, string startup, string commonStartup)
        {
            var results = new List<Shortcut>();
            if (JunkPath.Normalize(startup) == null || JunkPath.Normalize(commonStartup) == null) return results;
            var syspath = WindowsTools.GetEnvironmentPath(CSIDL.CSIDL_WINDOWS);
            foreach (var linkFilename in files.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (JunkPath.Within(startup, linkFilename) || JunkPath.Within(commonStartup, linkFilename))
                        continue;
                    var target = WindowsTools.ResolveShortcut(linkFilename);

                    if (string.IsNullOrEmpty(target) ||
                        PathTools.SubPathIsInsideBasePath(syspath, target, true, true) ||
                        PathTools.SubPathIsInsideBasePath(UninstallToolsGlobalConfig.AppLocation, target, true, true))
                        continue;

                    results.Add(new Shortcut(linkFilename, target));
                }
                catch (Exception ex)
                {
                    var failMessage = "Failed to resolve shortcut: " + linkFilename;
                    Trace.WriteLine(failMessage);
                    Trace.WriteLine(ex);
                }
            }

            return results;
        }

        public override IEnumerable<IJunkResult> FindJunk(ApplicationUninstallerEntry target)
        {
            var steamId = target.RatingId ?? target.RegistryKeyName;
            const string prefix = "Steam App ";
            if (steamId?.StartsWith(prefix, StringComparison.Ordinal) == true)
                steamId = steamId[prefix.Length..];

            foreach (var link in _links)
            {
                var isSteam = target.UninstallerKind == UninstallerType.Steam && MatchesSteamAppId(link.LinkTarget, steamId);
                if (!isSteam && !OwnsPath(target, link.LinkTarget)) continue;
                var node = new FileSystemJunk(new FileInfo(link.LinkFilename), target, this);
                node.Confidence.Add(ConfidenceRecords.ExplicitConnection);
                yield return node;
            }
        }

        public static bool MatchesSteamAppId(string linkTarget, string appId)
        {
            if (string.IsNullOrWhiteSpace(linkTarget) || string.IsNullOrEmpty(appId) ||
                !appId.All(char.IsAsciiDigit) || !uint.TryParse(appId, out var id) || id == 0)
                return false;

            var command = linkTarget.Trim();
            if (command.StartsWith("steam://", StringComparison.OrdinalIgnoreCase))
            {
                var route = command.Split('?', '#')[0].TrimEnd('/');
                return route.Equals("steam://rungameid/" + appId, StringComparison.OrdinalIgnoreCase) ||
                       route.Equals("steam://run/" + appId, StringComparison.OrdinalIgnoreCase);
            }

            var quoted = command.StartsWith('"');
            var end = quoted ? command.IndexOf('"', 1) : command.IndexOfAny(new[] { ' ', '\t' });
            if (end <= 0 || (quoted && (end + 1 >= command.Length || !char.IsWhiteSpace(command[end + 1]))))
                return false;
            var executable = command[(quoted ? 1 : 0)..end];
            if (!string.Equals(Path.GetFileName(executable), "steam.exe", StringComparison.OrdinalIgnoreCase)) return false;

            var args = command[(end + 1)..].Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            return args.Length >= 2 && args[0].Equals("-applaunch", StringComparison.OrdinalIgnoreCase) &&
                   args[1] == appId && !args.Skip(2).Contains("-applaunch", StringComparer.OrdinalIgnoreCase);
        }

        public override string CategoryName => Localisation.Junk_Shortcut_GroupName;

        private sealed class Shortcut
        {
            public Shortcut(string linkFilename, string linkTarget)
            {
                LinkFilename = linkFilename;
                LinkTarget = linkTarget;
            }

            public string LinkFilename { get; }
            public string LinkTarget { get; }

            public override string ToString()
            {
                return LinkTarget;
            }
        }
    }
}

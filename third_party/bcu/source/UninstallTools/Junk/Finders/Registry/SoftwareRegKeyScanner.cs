/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): verify evidence in its own hive, cap registry enumeration and reject ambiguous keys.
*/

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Diagnostics;
using Klocman.Extensions;
using Klocman.Tools;
using Microsoft.Win32;
using UninstallTools.Junk.Confidence;
using UninstallTools.Junk.Containers;
using UninstallTools.Properties;

namespace UninstallTools.Junk.Finders.Registry
{
    public class SoftwareRegKeyScanner : JunkCreatorBase
    {
        public override string CategoryName => Localisation.Junk_Registry_GroupName;

        private const string KeynameRegisteredApps = "RegisteredApplications";

        private const string KeyVirtualStoreCu = @"HKEY_CURRENT_USER\SOFTWARE\Classes\VirtualStore\MACHINE\SOFTWARE";

        private const string KeyVirtualStoreCuWow =
            @"HKEY_CURRENT_USER\SOFTWARE\Classes\VirtualStore\MACHINE\SOFTWARE\Wow6432Node";

        private const string KeyVirtualStoreLm = @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\VirtualStore\MACHINE\SOFTWARE";

        private const string KeyVirtualStoreLmWow =
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\VirtualStore\MACHINE\SOFTWARE\Wow6432Node";

        /// <summary>
        /// Keys to step over when scanning
        /// </summary>
        private static readonly IEnumerable<string> KeyBlacklist = new[]
        {
            "Microsoft", "Wow6432Node", "Windows", "Classes", "Clients", KeynameRegisteredApps
        };

        /// <summary>
        /// Always points to program's directory
        /// </summary>
        private static readonly IEnumerable<string> InstallDirKeyNames = new[]
        {
            "InstallDir",
            "Install_Dir",
            "Install Directory",
            "InstDir",
            "ApplicationPath",
            "Install folder",
            "Last Stable Install Path",
            "TARGETDIR",
            "JavaHome"
        };

        /// <summary>
        /// Always points to program's main executable
        /// </summary>
        private static readonly IEnumerable<string> ExePathKeyNames = new[]
        {
            "exe64",
            "exe32",
            "Executable",
            "PathToExe",
            "ExePath"
        };

        /// <summary>
        /// Can point to programs executable or directory
        /// </summary>
        private static readonly IEnumerable<string> ExeOrDirPathKeyNames = new[]
        {
            "Path",
            "Path64",
            "pth",
            "PlayerPath",
            "AppPath"
        };

        internal static readonly string KeyCu = @"HKEY_CURRENT_USER\SOFTWARE";
        internal static readonly string KeyCuWow = @"HKEY_CURRENT_USER\SOFTWARE\Wow6432Node";
        internal static readonly string KeyLm = @"HKEY_LOCAL_MACHINE\SOFTWARE";
        internal static readonly string KeyLmWow = @"HKEY_LOCAL_MACHINE\SOFTWARE\Wow6432Node";

        private static readonly ICollection<string> SoftwareRegKeys;

        static SoftwareRegKeyScanner()
        {
            if (ProcessTools.Is64BitProcess)
            {
                SoftwareRegKeys = new[]
                {
                    KeyLm, KeyCu, KeyVirtualStoreCu, KeyVirtualStoreLm,
                    KeyLmWow, KeyCuWow, KeyVirtualStoreCuWow, KeyVirtualStoreLmWow
                };
            }
            else
            {
                SoftwareRegKeys = new[] { KeyLm, KeyCu, KeyVirtualStoreCu, KeyVirtualStoreLm };
            }
        }

        public override IEnumerable<IJunkResult> FindJunk(ApplicationUninstallerEntry target)
        {
            var output = new List<RegistryKeyJunk>();
            foreach (var rootName in SoftwareRegKeys)
            {
                using var root = RegistryTools.OpenRegistryKey(rootName, false, true);
                if (root == null) continue;
                var remaining = 4096;
                // Visit direct children before spending the budget on vendor subtrees.
                var pending = new Queue<(string Path, int Depth)>();
                Visit(root, 0, target, output, ref remaining, pending);
                while (remaining > 0 && pending.TryDequeue(out var next))
                {
                    using var parent = RegistryTools.OpenRegistryKey(next.Path, false, true);
                    if (parent != null) Visit(parent, next.Depth, target, output, ref remaining, pending);
                }
            }
            return output;
        }

        private void Visit(RegistryKey parent, int depth, ApplicationUninstallerEntry target,
            List<RegistryKeyJunk> output, ref int remaining, Queue<(string Path, int Depth)> pending)
        {
            foreach (var name in parent.GetSubKeyNames())
            {
                if (--remaining < 0) break;
                if (KeyBlacklist.Contains(name, StringComparer.OrdinalIgnoreCase) || name.Contains('/')) continue;
                try
                {
                    using var child = parent.OpenSubKey(name, false);
                    if (child == null) continue;

                    var evidence = GetNameEvidence(name, parent.Name, depth, target);
                    if (evidence.Count > 0)
                    {
                        // A path in one arbitrary value (e.g. recent documents) cannot own an entire tree.
                        var paths = child.GetValueNames().Where(IsPathValue).ToArray();
                        if (paths.Length == 0 || paths.All(n => OwnsPath(target, child.GetStringSafe(n), true)))
                        {
                            var node = new RegistryKeyJunk(child.Name, target, this);
                            node.Confidence.AddRange(evidence);
                            if (paths.Length > 0 && child.SubKeyCount == 0)
                                node.Confidence.Add(ConfidenceRecords.ExplicitConnection);
                            output.Add(node);
                        }
                    }
                    if (depth < 2 && child.SubKeyCount > 0)
                        pending.Enqueue((child.Name, depth + 1));
                }
                catch (SystemException ex)
                {
                    Trace.WriteLine(ex);
                }
            }
        }

        private List<ConfidenceRecord> GetNameEvidence(string name, string parent, int depth, ApplicationUninstallerEntry target)
        {
            var evidence = ConfidenceGenerators.GenerateConfidence(name, parent, depth, target).ToList();
            if (evidence.Count > 0 && (evidence.Contains(ConfidenceRecords.CompanyNameDidNotMatch) ||
                evidence.Contains(ConfidenceRecords.ItemNameEqualsCompanyName) ||
                ConfidenceGenerators.HasOtherOwner(target, AllUninstallers, name, Path.GetFileName(parent))))
                evidence.Clear();
            return evidence;
        }

        private static bool IsPathValue(string name) =>
            InstallDirKeyNames.Contains(name, StringComparer.OrdinalIgnoreCase) ||
            ExePathKeyNames.Contains(name, StringComparer.OrdinalIgnoreCase) ||
            ExeOrDirPathKeyNames.Contains(name, StringComparer.OrdinalIgnoreCase);
    }
}

/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): keep COM registrations scoped to the exact hive, GUID, version and server leaf.
*/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using Klocman.Tools;
using Microsoft.Win32;
using UninstallTools.Junk.Confidence;
using UninstallTools.Junk.Containers;
using UninstallTools.Properties;

namespace UninstallTools.Junk.Finders.Registry
{
    public class ComScanner : JunkCreatorBase
    {
        private static readonly string[] _classesKeys =
        {
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\WOW6432Node",
            @"HKEY_CURRENT_USER\SOFTWARE\Classes",
            @"HKEY_CURRENT_USER\SOFTWARE\Classes\WOW6432Node"
        };

        private readonly List<(string Key, string File)> _servers = new();

        public override string CategoryName => Localisation.Junk_Clsid_GroupName;

        public override IEnumerable<IJunkResult> FindJunk(ApplicationUninstallerEntry target)
        {
            if (JunkPath.IsProtected(target.InstallLocation)) yield break;
            foreach (var server in _servers)
            {
                if (!OwnsPath(target, server.File) || !JunkPath.IsMissingLocalFile(server.File)) continue;
                // Do not infer ownership of interfaces, associations, other registry views or a whole TypeLib.
                var node = new RegistryKeyJunk(server.Key, target, this) { ExpectedComServer = server.File };
                node.Confidence.Add(ConfidenceRecords.ExplicitConnection);
                node.Confidence.Add(ConfidenceRecords.ManualReview);
                yield return node;
            }
        }

        public override void Setup(ICollection<ApplicationUninstallerEntry> allUninstallers)
        {
            base.Setup(allUninstallers);
            _servers.Clear();
            foreach (var root in _classesKeys)
            {
                ReadServers(root + @"\CLSID", false);
                ReadServers(root + @"\TypeLib", true);
            }
        }

        private void ReadServers(string root, bool typeLib)
        {
            using var classes = RegistryTools.OpenRegistryKey(root, false, true);
            if (classes == null) return;
            var remaining = 8192;
            foreach (var guid in classes.GetSubKeyNames())
            {
                if (--remaining < 0) break;
                if (!Guid.TryParseExact(guid, "B", out _) || guid.Contains("-0000-")) continue;
                try
                {
                    if (!typeLib)
                    {
                        ReadLeaf(classes, guid + @"\InprocServer32");
                        continue;
                    }

                    using var versions = classes.OpenSubKey(guid);
                    if (versions == null) continue;
                    foreach (var version in versions.GetSubKeyNames())
                    {
                        if (--remaining < 0) break;
                        if (!Version.TryParse(version, out _)) continue;
                        ReadLeaf(versions, version + @"\0\win32");
                        ReadLeaf(versions, version + @"\0\win64");
                    }
                }
                catch (SystemException ex)
                {
                    Trace.WriteLine($"Skipping COM registration {guid}: {ex}");
                }
            }
        }

        private void ReadLeaf(RegistryKey parent, string subKey)
        {
            using var key = parent.OpenSubKey(subKey, false);
            if (key == null || key.SubKeyCount != 0) return;
            var file = JunkPath.Normalize(key.GetValue(null) as string);
            if (file == null || JunkPath.Within(UninstallToolsGlobalConfig.WindowsDirectory, file)) return;
            _servers.Add((key.Name, file));
        }
    }
}

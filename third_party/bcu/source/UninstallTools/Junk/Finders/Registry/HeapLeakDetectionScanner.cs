/*
    Apache License Version 2.0
    Modified by OpenUninstall (2026): use case-insensitive unique executable names as manual evidence.
*/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Klocman.Tools;
using UninstallTools.Junk.Confidence;
using UninstallTools.Junk.Containers;

namespace UninstallTools.Junk.Finders.Registry
{
    public class HeapLeakDetectionScanner : JunkCreatorBase
    {
        private const string RegKey = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\RADAR\HeapLeakDetection\DiagnosedApplications";

        private Dictionary<string, string> _lookup;

        public override void Setup(ICollection<ApplicationUninstallerEntry> allUninstallers)
        {
            base.Setup(allUninstallers);
            _lookup = null;
            try
            {
                using (var key = RegistryTools.OpenRegistryKey(RegKey))
                {
                    if (key != null)
                    {
                        _lookup = key.GetSubKeyNames().ToDictionary(x => x, StringComparer.OrdinalIgnoreCase);
                    }
                }
            }
            catch (SystemException ex)
            {
                Trace.WriteLine($"Failed to setup {CategoryName} junk scanner: {ex}");
            }
        }

        public override IEnumerable<IJunkResult> FindJunk(ApplicationUninstallerEntry target)
        {
            if (_lookup == null || target.SortedExecutables == null || target.SortedExecutables.Length == 0)
                return Enumerable.Empty<IJunkResult>();

            return UniqueExecutables(target)
                .Where(_lookup.ContainsKey)
                .Select(name => _lookup[name])
                .Select(x =>
                {
                    var junk = new RegistryKeyJunk(Path.Combine(RegKey, x), target, this);
                    junk.Confidence.Add(ConfidenceRecords.ProductNamePerfectMatch);
                    return junk;
                });
        }

        public override string CategoryName => "HeapLeakDetection";
    }
}

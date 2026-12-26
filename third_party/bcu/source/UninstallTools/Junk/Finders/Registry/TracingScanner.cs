/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): check known trace suffixes and competing owners.
*/

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UninstallTools.Junk.Confidence;
using UninstallTools.Junk.Containers;
using UninstallTools.Properties;

namespace UninstallTools.Junk.Finders.Registry
{
    public class TracingScanner : IJunkCreator
    {
        private const string TracingKey = @"SOFTWARE\Microsoft\Tracing";
        private const string FullTracingKey = @"HKEY_LOCAL_MACHINE\" + TracingKey;

        private ICollection<ApplicationUninstallerEntry> _allEntries;

        public void Setup(ICollection<ApplicationUninstallerEntry> allUninstallers)
        {
            _allEntries = allUninstallers;
        }

        public IEnumerable<IJunkResult> FindJunk(ApplicationUninstallerEntry target)
        {
            var results = new List<RegistryKeyJunk>();
            using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(TracingKey))
            {
                if (key != null)
                {
                    foreach (var subKeyName in key.GetSubKeyNames())
                    {
                        var str = TraceName(subKeyName);
                        if (str == null) continue;

                        var conf = ConfidenceGenerators.GenerateConfidence(str, Path.Combine(FullTracingKey, subKeyName), 0, target).ToList();
                        if (conf.Any() && !ConfidenceGenerators.HasOtherOwner(target, _allEntries, str))
                        {
                            var node = new RegistryKeyJunk(Path.Combine(FullTracingKey, subKeyName), target, this);
                            node.Confidence.AddRange(conf);
                            results.Add(node);
                        }
                    }
                }
            }

            return results;
        }

        internal static string TraceName(string key)
        {
            var separator = key.LastIndexOf('_');
            if (separator <= 0 || (!key.EndsWith("_RASAPI32", StringComparison.OrdinalIgnoreCase) &&
                                   !key.EndsWith("_RASMANCS", StringComparison.OrdinalIgnoreCase)))
                return null;
            return key[..separator];
        }

        public string CategoryName => Localisation.Junk_Tracing_GroupName;
    }
}

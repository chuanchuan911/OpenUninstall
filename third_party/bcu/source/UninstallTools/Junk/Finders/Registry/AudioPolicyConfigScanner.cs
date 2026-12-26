/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): require a drive-qualified path in the default audio policy record.
*/

using System;
using System.Collections.Generic;
using System.IO;
using Klocman.Extensions;
using Klocman.Tools;
using UninstallTools.Junk.Confidence;
using UninstallTools.Junk.Containers;
using UninstallTools.Properties;

namespace UninstallTools.Junk.Finders.Registry
{
    public class AudioPolicyConfigScanner : JunkCreatorBase
    {
        private static readonly string AudioPolicyConfigSubkey = @"Microsoft\Internet Explorer\LowRegistry\Audio\PolicyConfig\PropertyStore";

        public override IEnumerable<IJunkResult> FindJunk(ApplicationUninstallerEntry target)
        {
            var returnList = new List<IJunkResult>();

            if (string.IsNullOrEmpty(target.InstallLocation))
                return returnList;
            
            using (var key = RegistryTools.OpenRegistryKey(Path.Combine(SoftwareRegKeyScanner.KeyCu, AudioPolicyConfigSubkey)))
            {
                if (key == null)
                    return returnList;

                foreach (var subKeyName in key.GetSubKeyNames())
                {
                    using (var subKey = key.OpenSubKey(subKeyName))
                    {
                        if (subKey == null) continue;

                        var defVal = subKey.GetStringSafe(null);
                        if (OwnsPath(target, GetExecutablePath(defVal)))
                        {
                            var junk = new RegistryKeyJunk(subKey.Name, target, this);
                            junk.Confidence.Add(ConfidenceRecords.ExplicitConnection);
                            returnList.Add(junk);
                        }
                    }
                }
            }

            return returnList;
        }

        private static string GetExecutablePath(string record)
        {
            if (string.IsNullOrWhiteSpace(record)) return null;
            // A device path with no drive mapping is insufficient evidence, even when its suffix matches.
            var path = record.Split('%', 2)[0];
            if (path.StartsWith(@"\??\", StringComparison.Ordinal)) path = path[4..];
            return path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? path : null;
        }

        public override string CategoryName => Localisation.Junk_AudioPolicy_GroupName;
    }
}

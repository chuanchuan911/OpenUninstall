/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): require an exact name and exclusively owned message files.
*/

using System.Collections.Generic;
using System.Linq;
using Klocman.Extensions;
using UninstallTools.Junk.Confidence;
using UninstallTools.Junk.Containers;
using UninstallTools.Properties;

namespace UninstallTools.Junk.Finders.Registry
{
    public class EventLogScanner : JunkCreatorBase
    {
        public override IEnumerable<IJunkResult> FindJunk(ApplicationUninstallerEntry target)
        {
            if (string.IsNullOrEmpty(target.InstallLocation)) yield break;

            using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services\EventLog\Application"))
            {
                if (key == null) yield break;

                var query = from name in key.GetSubKeyNames()
                    let m = ConfidenceGenerators.MatchStringToProductName(target, name)
                    where m == 0
                    select name;

                foreach (var result in query)
                {
                    using (var subkey = key.OpenSubKey(result))
                    {
                        var exePath = subkey?.GetStringSafe("EventMessageFile");
                        if (!OwnsMessageFiles(target, exePath)) continue;

                        var node = new RegistryKeyJunk(subkey.Name, target, this);
                        node.Confidence.Add(ConfidenceRecords.ProductNamePerfectMatch);
                        yield return node;
                    }
                }
            }
        }

        private bool OwnsMessageFiles(ApplicationUninstallerEntry target, string paths) =>
            !string.IsNullOrEmpty(paths) && paths.Split(';').All(file => OwnsPath(target, file));

        public override string CategoryName => Localisation.Junk_EventLog_GroupName;
    }
}

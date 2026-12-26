/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): open HKLM\SOFTWARE\Microsoft\Tracing read-only during junk scanning.
    Modified by OpenUninstall (2026): only show unique executable names as manual tracing candidates.
*/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using UninstallTools.Junk.Confidence;
using UninstallTools.Junk.Containers;
using UninstallTools.Properties;

namespace UninstallTools.Junk.Finders.Registry
{
    public class DebugTracingScanner : JunkCreatorBase
    {
        public override IEnumerable<IJunkResult> FindJunk(ApplicationUninstallerEntry target)
        {
            var returnList = new List<IJunkResult>();

            if (string.IsNullOrEmpty(target.InstallLocation))
                return returnList;

            try
            {
                using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Tracing", false))
                {
                    if (key != null && target.SortedExecutables != null)
                    {
                        var exeNames = UniqueExecutables(target).Select(Path.GetFileNameWithoutExtension).ToList();

                        foreach (var keyGroup in key.GetSubKeyNames()
                            .Select(name => new {name, trimmed = TracingScanner.TraceName(name)})
                            .Where(x => x.trimmed != null)
                            .GroupBy(x => x.trimmed, StringComparer.OrdinalIgnoreCase))
                        {
                            if (exeNames.Contains(keyGroup.Key, StringComparer.OrdinalIgnoreCase))
                            {
                                foreach (var keyName in keyGroup)
                                {
                                    var junk = new RegistryKeyJunk(Path.Combine(key.Name, keyName.name), target, this);
                                    junk.Confidence.Add(ConfidenceRecords.ProductNamePerfectMatch);
                                    returnList.Add(junk);
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (ex is UnauthorizedAccessException || ex is SecurityException || ex is IOException)
                    Trace.WriteLine(ex);
                else
                    throw;
            }

            return returnList;
        }

        public override string CategoryName => Localisation.Junk_DebugTracing_GroupName;
    }
}

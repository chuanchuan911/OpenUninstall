/*
    Copyright (c) 2020 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): validate prefetch suffixes and keep basename-only matches manual.
*/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Klocman.Tools;
using UninstallTools.Junk.Confidence;
using UninstallTools.Junk.Containers;

namespace UninstallTools.Junk.Finders.Drive
{
    public class PrefetchScanner : JunkCreatorBase
    {
        private ILookup<string, string> _pfFiles;

        public override void Setup(ICollection<ApplicationUninstallerEntry> allUninstallers)
        {
            base.Setup(allUninstallers);

            try
            {
                var prefetchDir = Path.Combine(WindowsTools.GetEnvironmentPath(Klocman.Native.CSIDL.CSIDL_WINDOWS), "Prefetch");
                if (!JunkPath.IsLocalTree(new DirectoryInfo(prefetchDir))) return;

                _pfFiles = Directory.EnumerateFiles(prefetchDir, "*.pf").Take(8192)
                    .Where(x => x.EndsWith(".pf", StringComparison.OrdinalIgnoreCase))
                    .Select(
                        fullPath =>
                        {
                            var fileName = Path.GetFileName(fullPath);
                            var i = fileName.LastIndexOf('-');
                            if (i <= 0 || fileName.Length - i != 12 || !fileName.Substring(i + 1, 8).All(char.IsAsciiHexDigit)) return null;
                            var appFilename = fileName.Substring(0, i);
                            if (!appFilename.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
                            return new { fullPath, appFilename };
                        })
                    .Where(x => x != null)
                    .ToLookup(arg => arg.appFilename.ToLowerInvariant(), arg => arg.fullPath);
            }
            catch (SystemException ex)
            {
                Trace.WriteLine("Failed to gather prefetch files - " + ex);
            }
        }

        public override IEnumerable<IJunkResult> FindJunk(ApplicationUninstallerEntry target)
        {
            var results = new List<IJunkResult>();
            if (_pfFiles == null || target.SortedExecutables == null || target.SortedExecutables.Length == 0) return results;

            foreach (var fileName in UniqueExecutables(target))
            {
                foreach (var path in _pfFiles[fileName.ToLowerInvariant()])
                {
                    var node = new FileSystemJunk(new FileInfo(path), target, this);
                    node.Confidence.Add(ConfidenceRecords.ProductNamePerfectMatch);
                    results.Add(node);
                }
            }
            return results;
        }

        public override string CategoryName => "Prefetch";
    }
}

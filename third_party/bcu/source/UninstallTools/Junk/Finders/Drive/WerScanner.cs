/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): match the complete executable name and skip shared names and links.
*/

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Klocman.Extensions;
using Klocman.Tools;
using UninstallTools.Junk.Confidence;
using UninstallTools.Junk.Containers;
using UninstallTools.Properties;

namespace UninstallTools.Junk.Finders.Drive
{
    public class WerScanner : JunkCreatorBase
    {
        private const string CrashLabel = "AppCrash_";
        private static readonly ICollection<string> Archives;
        private ICollection<string> _werReportPaths;

        static WerScanner()
        {
            Archives = new[]
            {
                WindowsTools.GetEnvironmentPath(Klocman.Native.CSIDL.CSIDL_COMMON_APPDATA),
                WindowsTools.GetEnvironmentPath(Klocman.Native.CSIDL.CSIDL_LOCAL_APPDATA)
            }.SelectMany(x =>new[]
            {
                Path.Combine(x, @"Microsoft\Windows\WER\ReportArchive"),
                Path.Combine(x, @"Microsoft\Windows\WER\ReportQueue")
            }).Where(x => JunkPath.IsLocalTree(new DirectoryInfo(x)))
            .ToArray();
        }

        public override void Setup(ICollection<ApplicationUninstallerEntry> allUninstallers)
        {
            base.Setup(allUninstallers);

            _werReportPaths = Archives.Attempt(path => Directory.EnumerateDirectories(path).Take(4096).ToArray()).SelectMany(x => x).ToArray();
        }

        public override IEnumerable<IJunkResult> FindJunk(ApplicationUninstallerEntry target)
        {
            if (target.SortedExecutables == null || target.SortedExecutables.Length == 0)
                yield break;

            var names = UniqueExecutables(target);
            foreach (var reportPath in _werReportPaths)
            {
                var folder = Path.GetFileName(reportPath);
                if (!folder.StartsWith(CrashLabel, StringComparison.OrdinalIgnoreCase)) continue;
                var end = folder.IndexOf(".exe_", CrashLabel.Length, StringComparison.OrdinalIgnoreCase);
                if (end < 0 || !names.Contains(folder[CrashLabel.Length..(end + 4)])) continue;

                var node = new FileSystemJunk(new DirectoryInfo(reportPath), target, this);
                node.Confidence.Add(ConfidenceRecords.ProductNamePerfectMatch);
                yield return node;
            }
        }

        public override string CategoryName => Localisation.Junk_WerReports_GroupName;
    }
}

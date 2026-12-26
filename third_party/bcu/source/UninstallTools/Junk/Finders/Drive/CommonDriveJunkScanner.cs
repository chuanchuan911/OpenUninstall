/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): skip directory reparse points (junctions/symlinks) during recursive junk traversal.
    Modified by OpenUninstall (2026): bound traversal and require unambiguous full directory names.
*/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Klocman.Extensions;
using UninstallTools.Junk.Confidence;
using UninstallTools.Junk.Containers;
using UninstallTools.Properties;

namespace UninstallTools.Junk.Finders.Drive
{
    public class CommonDriveJunkScanner : JunkCreatorBase
    {
        private IEnumerable<DirectoryInfo> _foldersToCheck;

        public override void Setup(ICollection<ApplicationUninstallerEntry> allUninstallers)
        {
            base.Setup(allUninstallers);

            var allDirs = UninstallToolsGlobalConfig.JunkSearchDirs.Concat(UninstallToolsGlobalConfig.GetAllProgramFiles());
            var validDirs = allDirs.Attempt(dir =>
                            {
                                if (JunkPath.Normalize(dir) == null) return null;
                                var dirinfo = new DirectoryInfo(dir);
                                return JunkPath.IsLocalTree(dirinfo) ? dirinfo : null;
                            }).Where(x => x != null);
            _foldersToCheck = validDirs.DistinctBy(x => x.FullName.ToLowerInvariant()).ToList();
        }

        public override IEnumerable<IJunkResult> FindJunk(ApplicationUninstallerEntry target)
        {
            return _foldersToCheck.SelectMany(x => FindJunkRecursively(x, target));
        }

        public override string CategoryName => Localisation.Junk_Drive_GroupName;

        private IEnumerable<FileSystemJunk> FindJunkRecursively(DirectoryInfo directory, ApplicationUninstallerEntry uninstaller, int level = 0)
        {
            var results = new List<FileSystemJunk>();
            var remaining = 4096;
            var pending = new Queue<(DirectoryInfo Parent, int Depth)>();
            if (JunkPath.IsLocalTree(directory)) pending.Enqueue((directory, level));
            while (remaining > 0 && pending.TryDequeue(out var next))
                Visit(next.Parent, next.Depth);
            return results;

            void Visit(DirectoryInfo parent, int depth)
            {
                try
                {
                    if ((parent.Attributes & FileAttributes.ReparsePoint) != 0) return;
                    foreach (var dir in parent.EnumerateDirectories())
                    {
                        if (--remaining < 0) break;
                        if ((dir.Attributes & FileAttributes.ReparsePoint) != 0 ||
                            UninstallToolsGlobalConfig.IsSystemDirectory(dir))
                            continue;

                        var confidence = GenerateConfidence(dir.Name, parent.FullName, uninstaller, depth).ToList();
                        if (confidence.Count > 0 && !JunkPath.IsProtected(dir.FullName) &&
                            !confidence.Contains(ConfidenceRecords.CompanyNameDidNotMatch) &&
                            !ConfidenceGenerators.HasOtherOwner(uninstaller, AllUninstallers, dir.Name, depth > 0 ? parent.Name : null) &&
                            !CheckIfDirIsStillUsed(dir.FullName, GetOtherInstallLocations(uninstaller)))
                        {
                            var node = new FileSystemJunk(dir, uninstaller, this);
                            node.Confidence.AddRange(confidence);
                            results.Add(node);
                        }

                        if (depth < 2 && remaining > 0)
                            pending.Enqueue((dir, depth + 1));
                    }
                }
                catch (SystemException ex)
                {
                    Trace.WriteLine(ex);
                }
            }
        }

        private static IEnumerable<ConfidenceRecord> GenerateConfidence(string itemName, string itemParentPath,
            ApplicationUninstallerEntry uninstaller, int level)
        {
            var baseOutput = ConfidenceGenerators.GenerateConfidence(itemName, itemParentPath, level, uninstaller).ToList();

            if (!baseOutput.Any(x => x.Change > 0))
                return Enumerable.Empty<ConfidenceRecord>();

            if (UninstallToolsGlobalConfig.QuestionableDirectoryNames.Contains(itemName, StringComparison.OrdinalIgnoreCase))
                baseOutput.Add(ConfidenceRecords.QuestionableDirectoryName);

            return baseOutput;
        }
    }
}

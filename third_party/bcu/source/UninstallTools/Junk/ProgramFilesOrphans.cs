/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): inspect bounded leaf directories only and skip shared trees and reparse points.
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

namespace UninstallTools.Junk
{
    public class ProgramFilesOrphans : IJunkCreator
    {
        private string[] _otherInstallLocations;
        private string[] _otherNames;
        private string[] _otherPublishers;
        private List<DirectoryInfo> _programFilesDirectories;

        public IEnumerable<IJunkResult> FindJunk(ApplicationUninstallerEntry target)
        {
            // Do nothing when called by the manager
            yield break;
        }

        public IEnumerable<IJunkResult> FindAllJunk()
        {
            var output = new List<FileSystemJunk>();

            foreach (var root in _programFilesDirectories)
            {
                if (!JunkPath.IsLocalTree(root)) continue;
                var remaining = 4096;
                Inspect(root, 0, ref remaining, output);
            }
            return output;
        }

        private void Inspect(DirectoryInfo parent, int level, ref int remaining, List<FileSystemJunk> output)
        {
            try
            {
                foreach (var dir in parent.EnumerateDirectories())
                {
                    if (--remaining < 0) return;
                    if ((dir.Attributes & FileAttributes.ReparsePoint) != 0 ||
                        UninstallToolsGlobalConfig.IsSystemDirectory(dir) || JunkPath.IsProtected(dir.FullName) ||
                        JunkPath.OverlapsNormalizedLocations(dir.FullName, _otherInstallLocations) ||
                        dir.Name.ContainsAny(_otherNames, StringComparison.OrdinalIgnoreCase) ||
                        dir.Name.ContainsAny(_otherPublishers, StringComparison.OrdinalIgnoreCase) ||
                        dir.Name.ContainsAny(UninstallToolsGlobalConfig.QuestionableDirectoryNames, StringComparison.OrdinalIgnoreCase))
                        continue;

                    // A partial walk cannot prove emptiness. Never suggest a parent tree, executable or data file.
                    var children = dir.EnumerateFileSystemInfos().Take(257).ToArray();
                    if (children.Length == 0)
                    {
                        var node = new FileSystemJunk(dir, null, this);
                        node.Confidence.Add(ConfidenceRecords.IsEmptyFolder);
                        output.Add(node);
                    }
                    else if (level == 0 && remaining > 0 && children.Length <= 256 &&
                             children.All(item => item is DirectoryInfo && (item.Attributes & FileAttributes.ReparsePoint) == 0))
                        Inspect(dir, level + 1, ref remaining, output);
                }
            }
            catch (SystemException ex)
            {
                Trace.WriteLine($"Error while scanning for {CategoryName} junk: {ex}");
            }
        }

        public void Setup(ICollection<ApplicationUninstallerEntry> allUninstallers)
        {
            // Validate custom roots before any existence check. Avoid probing remote paths or invoking a debug dialog.
            var applicationData = new[] { Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolder.CommonApplicationData };
            _programFilesDirectories = UninstallToolsGlobalConfig.GetAllProgramFiles()
                .Concat(applicationData.Select(folder => Path.Combine(
                    Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify), "Programs")))
                .Select(JunkPath.Normalize).Where(path => path != null).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(path => new DirectoryInfo(path)).ToList();

            var applicationUninstallerEntries = allUninstallers as IList<ApplicationUninstallerEntry> ?? allUninstallers.ToList();

            _otherInstallLocations =
                applicationUninstallerEntries.SelectMany(JunkPath.Locations).Select(JunkPath.Normalize)
                    .Where(path => path != null).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

            _otherPublishers =
                applicationUninstallerEntries.Select(x => x.PublisherTrimmed).Where(x => x != null && x.Length >= 2)
                    .Distinct().ToArray();
            _otherNames =
                applicationUninstallerEntries.Select(x => x.DisplayNameTrimmed).Where(x => x != null && x.Length >= 2)
                    .Distinct().ToArray();
        }

        public string CategoryName => Localisation.Junk_ProgramFilesOrphans_GroupName;
    }
}

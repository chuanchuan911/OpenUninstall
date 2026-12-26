/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): require a private uninstall location and exact MSI product identifiers.
*/

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UninstallTools.Junk.Confidence;
using UninstallTools.Junk.Containers;
using UninstallTools.Properties;

namespace UninstallTools.Junk.Finders.Drive
{
    public class UninstallerLocationScanner : JunkCreatorBase
    {
        private IEnumerable<string> _allProgramFiles;

        public override void Setup(ICollection<ApplicationUninstallerEntry> allUninstallers)
        {
            _allProgramFiles = UninstallToolsGlobalConfig.GetAllProgramFiles().ToList();
            base.Setup(allUninstallers);
        }

        public override IEnumerable<IJunkResult> FindJunk(ApplicationUninstallerEntry target)
        {
            var uninLoc = target.UninstallerLocation;
            if (JunkPath.Normalize(uninLoc) == null) yield break;

            if (_allProgramFiles.Any(root => JunkPath.Within(root, uninLoc, false)) &&
                OwnsPath(target, uninLoc, true))
            {
                var node = GetJunkNodeFromLocation(GetOtherInstallLocations(target), uninLoc, target);
                if (node != null) yield return node;
            }
            else if (target.UninstallerKind == UninstallerType.Msiexec && target.BundleProviderKey != Guid.Empty &&
                     string.Equals(JunkPath.Normalize(uninLoc), Path.Combine(UninstallToolsGlobalConfig.WindowsDirectory, "Installer"),
                         StringComparison.OrdinalIgnoreCase))
            {
                // Never wildcard-match a GUID in arbitrary folders. Windows installer caches are shared.
                var item = new DirectoryInfo(Path.Combine(uninLoc, target.BundleProviderKey.ToString("B")));
                if (!JunkPath.IsLocalTree(item)) yield break;
                var node = new FileSystemJunk(item, target, this);
                node.Confidence.Add(ConfidenceRecords.ManualReview);
                yield return node;
            }
        }

        public override string CategoryName => Localisation.Junk_UninstallerLocation_GroupName;
    }
}

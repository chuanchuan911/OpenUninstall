/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): limit uninstaller artifacts to owned files and private directories.
*/

using System;
using System.Collections.Generic;
using System.IO;
using UninstallTools.Junk.Confidence;
using UninstallTools.Junk.Containers;
using UninstallTools.Properties;

namespace UninstallTools.Junk.Finders.Drive
{
    public class SpecificUninstallerKindScanner : JunkCreatorBase
    {
        public override IEnumerable<IJunkResult> FindJunk(ApplicationUninstallerEntry target)
        {
            if (!OwnsPath(target, target.UninstallerFullFilename)) yield break;
            var file = new FileInfo(target.UninstallerFullFilename);
            if (!JunkPath.IsLocalTree(file) || (file.Attributes & FileAttributes.System) != 0) yield break;
            if (target.UninstallerKind != UninstallerType.Msiexec &&
                !file.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)) yield break;

            FileSystemJunk result;

            switch (target.UninstallerKind)
            {
                case UninstallerType.InstallShield:
                    var dirPath = Path.GetDirectoryName(target.UninstallerFullFilename);

                    if (dirPath == null || JunkPath.IsProtected(dirPath)) yield break;

                    var targetDir = new DirectoryInfo(dirPath);
                    if (UninstallToolsGlobalConfig.IsSystemDirectory(targetDir)) yield break;
                    result = new FileSystemJunk(targetDir, target, this);
                    break;

                case UninstallerType.InnoSetup:
                case UninstallerType.Nsis:
                    result = new FileSystemJunk(file, target, this);
                    break;

                case UninstallerType.Msiexec:
                    if (!target.UninstallerFullFilename.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
                        yield break;

                    result = new FileSystemJunk(file, target, this);
                    break;

                default:
                    yield break;
            }

            result.Confidence.Add(ConfidenceRecords.ExplicitConnection);

            yield return result;
        }

        public override string CategoryName => Localisation.Junk_Drive_GroupName;
    }
}

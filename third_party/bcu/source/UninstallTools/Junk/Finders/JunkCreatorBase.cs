/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): use segment-aware overlap and reject unsafe installation paths.
    Modified by OpenUninstall (2026): exclude executable names shared with other entries.
*/

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UninstallTools.Junk.Confidence;
using UninstallTools.Junk.Containers;

namespace UninstallTools.Junk.Finders
{
    public abstract class JunkCreatorBase : IJunkCreator
    {
        public virtual void Setup(ICollection<ApplicationUninstallerEntry> allUninstallers)
        {
            AllUninstallers = allUninstallers ?? Array.Empty<ApplicationUninstallerEntry>();
        }

        protected ICollection<ApplicationUninstallerEntry> AllUninstallers { get; private set; } = Array.Empty<ApplicationUninstallerEntry>();

        protected IEnumerable<ApplicationUninstallerEntry> GetOtherUninstallers(ApplicationUninstallerEntry exceptThis)
        {
            return AllUninstallers.Where(x => x != exceptThis);
        }

        protected IEnumerable<string> GetOtherInstallLocations(ApplicationUninstallerEntry target)
        {
            return GetOtherUninstallers(target).SelectMany(JunkPath.Locations).Where(x => !string.IsNullOrEmpty(x));
        }

        protected HashSet<string> UniqueExecutables(ApplicationUninstallerEntry target)
        {
            static IEnumerable<string> Names(ApplicationUninstallerEntry app) =>
                (app.SortedExecutables ?? Array.Empty<string>())
                    .Where(path => JunkPath.Within(app.InstallLocation, path, false))
                    .Select(Path.GetFileName)
                    .Where(name => name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));

            var names = Names(target).ToHashSet(StringComparer.OrdinalIgnoreCase);
            names.ExceptWith(GetOtherUninstallers(target)
                .SelectMany(x => x.SortedExecutables ?? Array.Empty<string>()).Select(Path.GetFileName));
            return names;
        }

        public abstract IEnumerable<IJunkResult> FindJunk(ApplicationUninstallerEntry target);

        public abstract string CategoryName { get; }

        /// <summary>
        /// Returns true if the dir is still used by other apps and can't be safely deleted.
        /// </summary>
        public static bool CheckIfDirIsStillUsed(string location, IEnumerable<string> otherInstallLocations)
        {
            return otherInstallLocations.Any(other => JunkPath.Overlap(location, other));
        }

        protected bool OwnsPath(ApplicationUninstallerEntry target, string path, bool includeRoot = false)
        {
            return JunkPath.Within(target.InstallLocation, path, includeRoot) &&
                   !JunkPath.IsProtected(target.InstallLocation) &&
                   !CheckIfDirIsStillUsed(target.InstallLocation, GetOtherInstallLocations(target));
        }

        protected FileSystemJunk GetJunkNodeFromLocation(IEnumerable<string> otherInstallLocations, string directory, ApplicationUninstallerEntry app)
        {
            try
            {
                if (JunkPath.IsProtected(directory)) return null;
                var dirInfo = new DirectoryInfo(directory);

                if (!JunkPath.IsLocalTree(dirInfo) || UninstallToolsGlobalConfig.IsSystemDirectory(dirInfo))
                    return null;

                var newNode = new FileSystemJunk(dirInfo, app, this);
                newNode.Confidence.Add(ConfidenceRecords.ExplicitConnection);

                if (UninstallToolsGlobalConfig.QuestionableDirectoryNames.Contains(dirInfo.Name, StringComparer.OrdinalIgnoreCase) ||
                    ConfidenceGenerators.ItemNameEqualsCompanyName(app, dirInfo.Name))
                    newNode.Confidence.Add(ConfidenceRecords.QuestionableDirectoryName);

                if (CheckIfDirIsStillUsed(dirInfo.FullName, otherInstallLocations))
                    newNode.Confidence.Add(ConfidenceRecords.DirectoryStillUsed);

                return newNode;
            }
            catch (SystemException)
            {
                return null;
            }
        }
    }
}

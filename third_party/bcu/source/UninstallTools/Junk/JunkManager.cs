/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): isolate scanner failures, validate factory data and merge by resource identity.
*/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Klocman.Tools;
using UninstallTools.Factory;
using UninstallTools.Junk.Confidence;
using UninstallTools.Junk.Containers;
using UninstallTools.Junk.Finders;
using UninstallTools.Properties;

namespace UninstallTools.Junk
{
    public static class JunkManager
    {
        private static IEnumerable<IJunkResult> CleanUpResults(IEnumerable<IJunkResult> input)
        {
            return RemoveDuplicates(input.Where(item => item switch
            {
                FileSystemJunk file => JunkPath.IsLocalTree(file.Path) && !JunkPath.IsProtected(file.Path.FullName),
                StartupJunkNode startup => !JunkPath.Overlap(UninstallToolsGlobalConfig.AppLocation, startup.Entry.CommandFilePath),
                RegistryKeyJunk key => IsRegistryPath(key.FullRegKeyPath),
                _ => false
            }));
        }

        private static bool IsRegistryPath(string path)
        {
            var parts = path.Split('\\');
            return parts.Length >= 3 &&
                   (parts[0].Equals("HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase) ||
                    parts[0].Equals("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase)) &&
                   parts.All(part => part.Length > 0 && part == part.Trim() && part != "." && part != ".." &&
                                     !part.Contains('/') && !part.Contains('\0'));
        }

        private static string Identity(JunkResultBase result) => result switch
        {
            RegistryValueJunk value => "value\0" + value.FullRegKeyPath + "\0" + value.ValueName,
            RegistryKeyJunk key => "key\0" + key.FullRegKeyPath,
            FileSystemJunk file => (file.Path is DirectoryInfo ? "directory\0" : "file\0") +
                                   Path.TrimEndingDirectorySeparator(file.Path.FullName),
            StartupJunkNode startup => startup.Entry.GetType().FullName + "\0" + startup.Entry.ParentLongName +
                                       "\0" + startup.Entry.EntryLongName + "\0" + startup.Entry.Command,
            _ => throw new ArgumentException("Unsupported junk type")
        };

        private static IEnumerable<IJunkResult> RemoveDuplicates(IEnumerable<IJunkResult> input)
        {
            foreach (var resource in input.OfType<JunkResultBase>().GroupBy(Identity, StringComparer.OrdinalIgnoreCase))
            {
                var owners = resource.GroupBy(x => x.Application).ToArray();
                foreach (var group in owners)
                {
                    var result = group.First().CopyForScan();
                    foreach (var other in group.Skip(1))
                        result.Confidence.AddRange(other.Confidence);
                    if (owners.Length > 1)
                        result.Confidence.Add(ConfidenceRecords.UsedBySimilarNamedApp);
                    yield return result;
                }
            }
        }

        private static IEnumerable<IJunkResult> AdditionalResults(ApplicationUninstallerEntry target,
            ICollection<ApplicationUninstallerEntry> all)
        {
            // Factories can merge data from another entry. Never offer external commands or promote
            // an arbitrary package-manager directory to a high-confidence installation directory.
            foreach (var file in target.AdditionalJunk.OfType<FileSystemJunk>())
            {
                if (file.Application != target || file.Path == null || JunkPath.IsProtected(file.Path.FullName) ||
                    !JunkPath.IsLocalTree(file.Path) ||
                    JunkCreatorBase.CheckIfDirIsStillUsed(file.Path.FullName, all.Where(x => x != target).SelectMany(JunkPath.Locations)))
                    continue;

                var copy = file.CopyForScan();
                copy.Confidence.Add(ConfidenceRecords.ManualReview);
                yield return copy;
            }
        }

        public static IEnumerable<IJunkResult> FindJunk(IEnumerable<ApplicationUninstallerEntry> targets,
            ICollection<ApplicationUninstallerEntry> allUninstallers, ListGenerationProgress.ListGenerationCallback progressCallback)
        {
            progressCallback?.Invoke(new ListGenerationProgress(-1, 0, Localisation.Junk_Progress_Startup));
            var targetEntries = targets.Distinct().ToList();
            if (targetEntries.Count == 0) return Array.Empty<IJunkResult>();
            var entries = allUninstallers.Concat(targetEntries).Distinct().ToList();
            var scanners = ReflectionTools.GetTypesImplementingBase<IJunkCreator>(new[] { typeof(IJunkCreator).Assembly })
                .Where(type => type != typeof(ProgramFilesOrphans))
                .OrderBy(type => type.FullName, StringComparer.Ordinal)
                .ToList();

            if (targetEntries.All(target => JunkPath.IsProtected(target.InstallLocation)))
            {
                scanners.Remove(typeof(Finders.Registry.ComScanner));
                if (targetEntries.All(target => target.UninstallerKind != UninstallerType.Steam))
                    scanners.Remove(typeof(Finders.Misc.ShortcutJunk));
            }

            return RunScanners(scanners, targetEntries, entries, progressCallback);
        }

        private static IEnumerable<IJunkResult> RunScanners(IReadOnlyCollection<Type> scanners,
            IReadOnlyCollection<ApplicationUninstallerEntry> targetEntries, ICollection<ApplicationUninstallerEntry> entries,
            ListGenerationProgress.ListGenerationCallback progressCallback)
        {
            var results = new List<IJunkResult>();
            var progress = 0;
            foreach (var type in scanners)
            {
                IJunkCreator scanner;
                ListGenerationProgress scannerProgress;
                try
                {
                    scanner = (IJunkCreator)Activator.CreateInstance(type);
                    scannerProgress = new ListGenerationProgress(progress++, scanners.Count, scanner.CategoryName);
                    scanner.Setup(entries);
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"Skipping junk scanner {type.Name}: {ex}");
                    continue;
                }

                var index = 0;
                foreach (var target in targetEntries)
                {
                    scannerProgress.Inner = new ListGenerationProgress(index++, targetEntries.Count, target.DisplayName);
                    progressCallback?.Invoke(scannerProgress);
                    try
                    {
                        if (scanner is SteamFactory && !IsSteamGame(target)) continue;
                        // Do not retain partially enumerated results from a failed scanner.
                        var found = scanner.FindJunk(target).Where(item => item?.Application == target).ToList();
                        if (target.UninstallerKind == UninstallerType.StoreApp)
                            foreach (var item in found)
                                item.Confidence.Add(ConfidenceRecords.IsStoreApp);
                        results.AddRange(found);
                    }
                    catch (Exception ex)
                    {
                        Trace.WriteLine($"Failed to scan with {type.Name}: {ex}");
                    }
                }
            }

            progressCallback?.Invoke(new ListGenerationProgress(-1, 0, Localisation.Junk_Progress_Finishing));
            foreach (var target in targetEntries)
                results.AddRange(AdditionalResults(target, entries));

            return CleanUpResults(results);
        }

        private static bool IsSteamGame(ApplicationUninstallerEntry target)
        {
            const string prefix = "Steam App ";
            return target.UninstallerKind == UninstallerType.Steam &&
                   target.RatingId?.StartsWith(prefix, StringComparison.Ordinal) == true &&
                   target.RatingId.Length > prefix.Length &&
                   target.RatingId[prefix.Length..].All(char.IsAsciiDigit) &&
                   uint.TryParse(target.RatingId[prefix.Length..], out var id) && id != 0 &&
                   JunkPath.Normalize(target.InstallLocation) != null &&
                   JunkPath.IsLocalTree(new DirectoryInfo(target.InstallLocation));
        }

        public static IEnumerable<IJunkResult> FindProgramFilesJunk(
            ICollection<ApplicationUninstallerEntry> allUninstallers)
        {
            var pfScanner = new ProgramFilesOrphans();
            pfScanner.Setup(allUninstallers);
            return CleanUpResults(pfScanner.FindAllJunk().ToList());
        }
    }
}

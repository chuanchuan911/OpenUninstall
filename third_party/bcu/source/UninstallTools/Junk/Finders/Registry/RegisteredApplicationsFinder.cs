/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): restrict capabilities to validated registry paths and never suggest entire owners.
*/

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Klocman.Extensions;
using Klocman.Tools;
using UninstallTools.Junk.Confidence;
using UninstallTools.Junk.Containers;

namespace UninstallTools.Junk.Finders.Registry
{
    public class RegisteredApplicationsFinder : JunkCreatorBase
    {
        private struct RegAppEntry
        {
            public RegAppEntry(string valueName, string rootKeyName, string targetSubKeyPath)
            {
                ValueName = valueName;
                RootKeyName = rootKeyName;
                TargetSubKeyPath = targetSubKeyPath;

                AppName = null;

                if (valueName.Length == 36 && valueName.StartsWith("App", StringComparison.Ordinal))
                {
                    var pathParts = targetSubKeyPath.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = pathParts.Length - 2; i >= 8; i--)
                    {
                        if (pathParts[i] == "Packages")
                        {
                            AppName = pathParts[i + 1];
                            break;
                        }
                    }
                }
            }

            public string ValueName { get; }
            public string TargetSubKeyPath { get; }
            public string RootKeyName { get; }
            public string TargetFullPath => Path.Combine(RootKeyName, TargetSubKeyPath);
            public string RegAppFullPath => Path.Combine(RootKeyName, RegAppsSubKeyPath);
            public string AppName { get; }
        }

        private const string RegAppsSubKeyPath = @"Software\RegisteredApplications";
        List<RegAppEntry> _regAppsValueCache;

        public override void Setup(ICollection<ApplicationUninstallerEntry> allUninstallers)
        {
            base.Setup(allUninstallers);

            // Preload all values into a new cache
            _regAppsValueCache = new List<RegAppEntry>();

            foreach (var targetRootName in TargetRoots)
            {
                using (var rootKey = RegistryTools.OpenRegistryKey(targetRootName))
                {
                    using (var regAppsKey = rootKey?.OpenSubKey(RegAppsSubKeyPath))
                    {
                        if (regAppsKey == null) continue;

                        var names = regAppsKey.GetValueNames();

                        var results = names.Attempt(n => new { name = n, value = regAppsKey.GetStringSafe(n) })
                                .Where(x => x.name.Length > 0 && IsCapabilitiesPath(x.value))
                                .ToList();

                        _regAppsValueCache.AddRange(results.Select(x => new RegAppEntry(x.name, targetRootName, x.value)));
                    }
                }
            }
        }

        private static readonly string[] TargetRoots = { @"HKEY_CURRENT_USER\", @"HKEY_LOCAL_MACHINE\" };

        public override IEnumerable<IJunkResult> FindJunk(ApplicationUninstallerEntry target)
        {
            var isStoreApp = target.UninstallerKind == UninstallerType.StoreApp;
            if (isStoreApp && string.IsNullOrEmpty(target.RatingId))
                yield break;

            if (isStoreApp)
            {
                foreach (var regAppEntry in _regAppsValueCache)
                {
                    if (regAppEntry.AppName == null)
                        continue;

                    if (string.Equals(regAppEntry.AppName, target.RatingId, StringComparison.OrdinalIgnoreCase))
                    {
                        // Handle the value under RegisteredApps itself
                        var regAppResult = new RegistryValueJunk(regAppEntry.RegAppFullPath, regAppEntry.ValueName, target, this);
                        regAppResult.Confidence.Add(ConfidenceRecords.ExplicitConnection);
                        regAppResult.Confidence.Add(ConfidenceRecords.IsStoreApp);
                        yield return regAppResult;
                    }
                }
            }
            else
            {
                foreach (var regAppEntry in _regAppsValueCache)
                {
                    if (regAppEntry.AppName != null)
                        continue;

                    var generatedConfidence = ConfidenceGenerators.GenerateConfidence(regAppEntry.ValueName, target).ToList();

                    if (generatedConfidence.Count > 0 && !ConfidenceGenerators.HasOtherOwner(target, AllUninstallers, regAppEntry.ValueName))
                    {
                        // Handle the value under RegisteredApps itself
                        var regAppResult = new RegistryValueJunk(regAppEntry.RegAppFullPath, regAppEntry.ValueName, target, this);
                        regAppResult.Confidence.AddRange(generatedConfidence);
                        yield return regAppResult;

                        var owner = Path.GetFileName(Path.GetDirectoryName(regAppEntry.TargetSubKeyPath));
                        if (ConfidenceGenerators.MatchStringToProductName(target, owner) == 0 &&
                            _regAppsValueCache.Count(other => string.Equals(other.TargetFullPath, regAppEntry.TargetFullPath,
                                StringComparison.OrdinalIgnoreCase)) == 1)
                        {
                            var capabilities = new RegistryKeyJunk(regAppEntry.TargetFullPath, target, this);
                            capabilities.Confidence.AddRange(generatedConfidence);
                            yield return capabilities;
                        }
                    }
                }
            }
        }

        private static bool IsCapabilitiesPath(string path)
        {
            return path != null && path.StartsWith(@"Software\", StringComparison.OrdinalIgnoreCase) &&
                   path.EndsWith(@"\Capabilities", StringComparison.OrdinalIgnoreCase) &&
                   !path.Contains('/') && !path.Contains(':') && !path.Contains('\0') &&
                   path.Split('\\').All(part => part.Length > 0 && part == part.Trim() && part != "." && part != "..");
        }

        public override string CategoryName => "Registered app capabilities";
    }
}

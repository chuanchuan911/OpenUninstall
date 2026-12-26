/*
    Copyright (c) 2018 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): publish read-only Oculus inventory with instructions for manual removal.
    Modified by OpenUninstall (2026): separate absent Oculus registrations and empty libraries from helper failures.
*/

using System;
using System.Collections.Generic;
using System.IO;
using Klocman.Extensions;
using Microsoft.Win32;
using UninstallTools.Factory.InfoAdders;
using UninstallTools.Properties;

namespace UninstallTools.Factory
{
    public class OculusFactory : IIndependantUninstallerFactory
    {
        internal const string ManualRemovalMessage = "Automatic Oculus removal is unsupported. Please uninstall manually in the official Meta Quest / Oculus client.";
        private static string HelperPath { get; } = Path.Combine(UninstallToolsGlobalConfig.AssemblyLocation, @"OculusHelper.exe");

        public IList<ApplicationUninstallerEntry> GetUninstallerEntries(ListGenerationProgress.ListGenerationCallback progressCallback)
        {
            if (!FactoryTools.HasRegistration(Registry.LocalMachine, @"SOFTWARE\Oculus VR, LLC\Oculus", "Base") &&
                !FactoryTools.HasRegistration(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Oculus VR, LLC\Oculus", "Base") &&
                !FactoryTools.HasRegistration(Registry.CurrentUser, @"Software\Oculus VR, LLC\Oculus\Libraries"))
                return new InventoryResult();

            var output = FactoryTools.StartHelperAndReadOutput(HelperPath, "/query");
            return ParseInventory(output);
        }

        private static IList<ApplicationUninstallerEntry> ParseInventory(string output)
        {
            var results = new InventoryResult();

            foreach (var data in FactoryTools.ExtractAppDataSetsFromHelperOutput(output))
            {
                if (!data.TryGetValue("CanonicalName", out var name) || string.IsNullOrWhiteSpace(name) ||
                    name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    !data.TryGetValue("InstallLocation", out var location) || !FactoryTools.IsLocalWithoutLinks(location) || !Directory.Exists(location) ||
                    !string.Equals(Path.GetFileName(location), name, StringComparison.OrdinalIgnoreCase)) continue;

                var entry = new ApplicationUninstallerEntry
                {
                    RatingId = name,
                    Comment = ManualRemovalMessage,
                    IsValid = true,
                    UninstallerKind = UninstallerType.Oculus,
                    InstallLocation = location,
                    DisplayVersion = ApplicationEntryTools.CleanupDisplayVersion(data.GetValueOrDefault("Version")),
                    IsProtected = !bool.TryParse(data.GetValueOrDefault("IsCore"), out var core) || core,
                };

                var executable = data.GetValueOrDefault("LaunchFile");
                if (ApplicationEntryTools.InDirectory(executable, location) && FactoryTools.IsLocalWithoutLinks(executable) && File.Exists(executable))
                {
                    ExecutableAttributeExtractor.FillInformationFromFileAttribs(entry, executable, true);
                    entry.DisplayIcon = executable;
                }

                if (Directory.Exists(entry.InstallLocation))
                    entry.InstallDate = Directory.GetCreationTime(entry.InstallLocation);

                if (string.IsNullOrEmpty(entry.RawDisplayName))
                    entry.RawDisplayName = name.Replace('-', ' ').ToTitleCase();

                results.Add(entry);
            }
            results.CheckHelperOutput(output);
            return results;
        }

        public bool IsEnabled() => UninstallToolsGlobalConfig.ScanOculus;
        public string DisplayName => Localisation.Progress_AppStores_Oculus;
    }
}

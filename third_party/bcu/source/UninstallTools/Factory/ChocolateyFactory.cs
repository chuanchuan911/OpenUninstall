// SPDX-License-Identifier: Apache-2.0
// Modified by OpenUninstall (2026): identify local packages via matching machine manifests, omit shared roots and process junk.
// Modified by OpenUninstall (2026): report incomplete machine layouts without requiring Chocolatey to be installed.
using Klocman.Tools;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Xml;
using System.Xml.Linq;
using UninstallTools.Properties;

namespace UninstallTools.Factory
{
    public sealed class ChocolateyFactory : IIndependantUninstallerFactory
    {
        public IList<ApplicationUninstallerEntry> GetUninstallerEntries(ListGenerationProgress.ListGenerationCallback progressCallback)
        {
            // Never launch a PATH/CWD executable, even to probe its version. Only inspect the machine installation.
            var root = Environment.GetEnvironmentVariable("ChocolateyInstall", EnvironmentVariableTarget.Machine)
                       ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "chocolatey");
            return ReadInventory(root);
        }

        private static IList<ApplicationUninstallerEntry> ReadInventory(string root)
        {
            var entries = new InventoryResult();
            var status = FactoryTools.InspectLocalPath(root);
            if (status == FactoryTools.LocalPathStatus.Missing) return entries;
            if (status != FactoryTools.LocalPathStatus.Present) return new InventoryResult { IsIncomplete = true };
            var lib = Path.Combine(root, "lib");
            var executable = Path.Combine(root, "bin", "choco.exe");
            if (!FactoryTools.IsLocalWithoutLinks(executable)) executable = Path.Combine(root, "choco.exe");
            if (!FactoryTools.IsLocalWithoutLinks(executable) || !File.Exists(executable) ||
                !FactoryTools.IsLocalWithoutLinks(lib) || !Directory.Exists(lib))
                return new InventoryResult { IsIncomplete = true };

            foreach (var dir in Directory.EnumerateDirectories(lib))
            {
                var id = Path.GetFileName(dir);
                if (!FactoryTools.IsPackageId(id) || id.Contains('+') || id.Equals("all", StringComparison.OrdinalIgnoreCase))
                    continue;
                var package = Path.Combine(dir, id + ".nuspec");
                var archive = Path.Combine(dir, id + ".nupkg");
                if (!FactoryTools.IsLocalWithoutLinks(package) || !FactoryTools.IsLocalWithoutLinks(archive) ||
                    !File.Exists(archive)) continue;
                try
                {
                    using var reader = XmlReader.Create(package, new XmlReaderSettings
                    {
                        DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024
                    });
                    var document = XElement.Load(reader);
                    var ns = document.Name.Namespace;
                    var metadata = document.Element(ns + "metadata");
                    string Value(string field) => metadata?.Element(ns + field)?.Value.Trim();
                    if (!string.Equals(Value("id"), id, StringComparison.OrdinalIgnoreCase) ||
                        string.IsNullOrEmpty(Value("version"))) continue;
                    var manager = id.Equals("chocolatey", StringComparison.OrdinalIgnoreCase);
                    var entry = new ApplicationUninstallerEntry
                    {
                        RawDisplayName = string.IsNullOrEmpty(Value("title")) ? id : Value("title"),
                        DisplayVersion = ApplicationEntryTools.CleanupDisplayVersion(Value("version")),
                        RatingId = "Choco " + id,
                        UninstallerKind = UninstallerType.Chocolatey,
                        Comment = Value("summary") ?? Value("description"),
                        AboutUrl = Value("projectUrl"),
                        IsProtected = manager,
                        IsValid = true,
                        UninstallString = manager ? null : new ProcessStartCommand(executable, $"uninstall {id} -y -r").ToString()
                    };
                    if (!manager) FactoryTools.RecordPackageCommand(entry);
                    entries.Add(entry);
                }
                catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
                {
                    Trace.WriteLine(ex.Message);
                }
            }
            return entries;
        }

        public bool IsEnabled() => UninstallToolsGlobalConfig.ScanChocolatey;
        public string DisplayName => Localisation.Progress_AppStores_Chocolatey;
    }
}

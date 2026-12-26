// SPDX-License-Identifier: Apache-2.0
// Modified by OpenUninstall (2026): inspect scoped local manifests without executing PowerShell and validate exact package commands.
// Modified by OpenUninstall (2026): surface broken configuration, unreadable scopes and failed enumeration independently of bad packages.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Klocman.Native;
using Klocman.Tools;
using UninstallTools.Factory.InfoAdders;
using UninstallTools.Factory.Json;
using UninstallTools.Properties;

namespace UninstallTools.Factory
{
    public sealed partial class ScoopFactory : IIndependantUninstallerFactory
    {
        private static readonly JsonContext Context = new(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        private static readonly string PowerShell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");

        private sealed record Roots(string User, string Global)
        {
            public string Script => Path.Combine(User, "shims", "scoop.ps1");
        }

        // Inventory reads local metadata only. Do not execute a shim found in the working directory or PATH.
        private static Roots FindRoots()
        {
            var profile = WindowsTools.GetEnvironmentPath(CSIDL.CSIDL_PROFILE);
            var user = Environment.GetEnvironmentVariable("SCOOP") ?? Path.Combine(profile, "scoop");
            var global = Environment.GetEnvironmentVariable("SCOOP_GLOBAL") ??
                         Path.Combine(WindowsTools.GetEnvironmentPath(CSIDL.CSIDL_COMMON_APPDATA), "scoop");
            foreach (var path in new[] { Path.Combine(profile, @".config\scoop\config.json"), Path.Combine(user, "config.json") })
            {
                var status = FactoryTools.InspectLocalPath(path);
                if (status == FactoryTools.LocalPathStatus.Missing) continue;
                if (status != FactoryTools.LocalPathStatus.Present || !File.Exists(path)) return null;
                try
                {
                    var config = JsonSerializer.Deserialize(File.ReadAllText(path), Context.ScoopConfig);
                    if (config == null) return null;
                    if (!string.IsNullOrWhiteSpace(config.RootPath)) user = Environment.ExpandEnvironmentVariables(config.RootPath);
                    if (!string.IsNullOrWhiteSpace(config.GlobalPath)) global = Environment.ExpandEnvironmentVariables(config.GlobalPath);
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    Trace.WriteLine(ex.Message);
                    return null;
                }
            }
            if (!FactoryTools.IsLocalPath(user) || !FactoryTools.IsLocalPath(global)) return null;
            return new Roots(Path.TrimEndingDirectorySeparator(Path.GetFullPath(user)),
                             Path.TrimEndingDirectorySeparator(Path.GetFullPath(global)));
        }

        private sealed class ScoopConfig
        {
            [JsonPropertyName("root_path")]
            public string RootPath { get; set; }

            [JsonPropertyName("global_path")]
            public string GlobalPath { get; set; }
        }
        public IList<ApplicationUninstallerEntry> GetUninstallerEntries(ListGenerationProgress.ListGenerationCallback progressCallback)
        {
            var roots = FindRoots();
            return roots == null ? new InventoryResult { IsIncomplete = true } : ReadInventory(roots.User, roots.Global);
        }

        private static IList<ApplicationUninstallerEntry> ReadInventory(string user, string global)
        {
            var results = new InventoryResult();
            var roots = new Roots(user, global);
            if (!IsUsable(roots))
            {
                // No shim or apps in either scope is normal on machines without Scoop.
                results.IsIncomplete = new[] { roots.Script, Path.Combine(user, "apps"), Path.Combine(global, "apps") }
                    .Any(path => FactoryTools.InspectLocalPath(path) != FactoryTools.LocalPathStatus.Missing);
                return results;
            }

            // Removing the manager can affect every package in both scopes. Never offer its shared trees as junk.
            results.Add(new ApplicationUninstallerEntry
            {
                RawDisplayName = "Scoop",
                Comment = "Manage Scoop manually in its official client.",
                AboutUrl = "https://github.com/ScoopInstaller/Scoop",
                RatingId = "Scoop",
                UninstallerKind = UninstallerType.PowerShell,
                IsProtected = true,
                IsValid = true
            });

            foreach (var root in new[] { user, global })
            {
                var apps = Path.Combine(root, "apps");
                var status = FactoryTools.InspectLocalPath(apps);
                if (status != FactoryTools.LocalPathStatus.Present)
                {
                    // The global scope is optional. The user's apps tree contains Scoop itself.
                    if (root == user || status != FactoryTools.LocalPathStatus.Missing)
                        results.IsIncomplete = true;
                    continue;
                }
                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(apps))
                    {
                        var name = Path.GetFileName(dir);
                        if (!IsAppName(name)) continue;
                        try
                        {
                            var entry = ReadApp(roots, name, root == global, new AppExecutablesSearcher());
                            if (entry != null) results.Add(entry);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
                        {
                            Trace.WriteLine(ex.Message);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    results.IsIncomplete = true;
                    Trace.WriteLine(ex.Message);
                }
            }
            return results;
        }

        private static bool IsUsable(Roots roots) => roots != null &&
            !string.Equals(roots.User, roots.Global, StringComparison.OrdinalIgnoreCase) &&
            roots.User.IndexOfAny(new[] { '$', '%', '&', ';', '\u0060', '|', '"', '\r', '\n' }) < 0 &&
            FactoryTools.IsLocalWithoutLinks(roots.Script) && File.Exists(roots.Script) &&
            File.Exists(PowerShell) && FactoryTools.IsLocalWithoutLinks(PowerShell);

        private static bool IsAppName(string name) => FactoryTools.IsPackageId(name) &&
            !name.Equals("scoop", StringComparison.OrdinalIgnoreCase) &&
            !name.Equals("all", StringComparison.OrdinalIgnoreCase);

        private sealed class AppInstall
        {
            public string Architecture { get; set; }
        }
        private sealed class AppManifest
        {
            public string Version { get; set; }
            public string Homepage { get; set; }
            [JsonConverter(typeof(DynamicStringArrayConverter))]
            public string[] Bin { get; set; }
            public string[][] Shortcuts { get; set; }
            public IDictionary<string, AppManifestArchitecture> Architecture { get; set; }
        }
        private sealed class AppManifestArchitecture
        {
            [JsonConverter(typeof(DynamicStringArrayConverter))]
            public string[] Bin { get; set; }
            public string[][] Shortcuts { get; set; }
        }

        public static ApplicationUninstallerEntry CreateUninstallerEntry(
            string name,
            string version,
            bool isGlobal,
            AppExecutablesSearcher searcher)
        {
            if (!IsAppName(name)) throw new ArgumentException("Invalid Scoop package name.", nameof(name));
            var roots = FindRoots();
            if (!IsUsable(roots)) return null;
            var entry = ReadApp(roots, name, isGlobal, searcher);
            if (entry != null && !string.IsNullOrWhiteSpace(version) &&
                entry.DisplayVersion != ApplicationEntryTools.CleanupDisplayVersion(version)) return null;
            return entry;
        }

        private static ApplicationUninstallerEntry ReadApp(Roots roots, string name, bool global, AppExecutablesSearcher searcher)
        {
            var app = Path.Combine(global ? roots.Global : roots.User, "apps", name);
            if (!FactoryTools.IsLocalWithoutLinks(app)) return null;

            // Scoop normally points "current" at one sibling version inside the same app.
            var current = new DirectoryInfo(Path.Combine(app, "current"));
            if (!current.Exists) return null;
            var versionDir = current.ResolveLinkTarget(false)?.FullName ?? current.FullName;
            if (!string.Equals(Path.GetDirectoryName(versionDir), app, StringComparison.OrdinalIgnoreCase) ||
                !FactoryTools.IsLocalWithoutLinks(versionDir)) return null;
            var installFile = Path.Combine(versionDir, "install.json");
            var manifestFile = Path.Combine(versionDir, "manifest.json");
            if (!FactoryTools.IsLocalWithoutLinks(installFile) || !FactoryTools.IsLocalWithoutLinks(manifestFile)) return null;
            if (new FileInfo(installFile).Length > 1024 * 1024 || new FileInfo(manifestFile).Length > 4 * 1024 * 1024) return null;
            var install = JsonSerializer.Deserialize(File.ReadAllText(installFile), Context.AppInstall);
            var manifest = JsonSerializer.Deserialize(File.ReadAllText(manifestFile), Context.AppManifest);
            if (install == null || string.IsNullOrWhiteSpace(manifest?.Version)) return null;

            var entry = new ApplicationUninstallerEntry
            {
                RawDisplayName = name,
                DisplayVersion = ApplicationEntryTools.CleanupDisplayVersion(manifest.Version),
                RatingId = "Scoop " + name + (global ? " (global)" : ""),
                InstallDate = File.GetLastWriteTime(installFile),
                AboutUrl = manifest.Homepage,
                UninstallerKind = UninstallerType.PowerShell,
                InstallLocation = versionDir,
                UninstallString = new ProcessStartCommand(PowerShell,
                    $"-NoProfile -NonInteractive -File \"{roots.Script}\" uninstall {name}" + (global ? " --global" : "")).ToString()
            };

            AppManifestArchitecture arch = null;
            if (install.Architecture != null) manifest.Architecture?.TryGetValue(install.Architecture, out arch);
            var commands = (arch?.Bin ?? manifest.Bin ?? Array.Empty<string>())
                .Concat((arch?.Shortcuts ?? manifest.Shortcuts ?? Array.Empty<string[]>()).Select(row => row?.FirstOrDefault()));
            entry.SortedExecutables = commands.Where(x => !string.IsNullOrEmpty(x) && !Path.IsPathRooted(x))
                .Select(x => Path.Combine(versionDir, x))
                .Where(x => FactoryTools.IsLocalWithoutLinks(x) && File.Exists(x) &&
                       (x.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || x.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (entry.SortedExecutables.Length == 0) searcher?.AddMissingInformation(entry);
            entry.InstallLocation = app;
            FactoryTools.RecordPackageCommand(entry);
            return entry;
        }

        public bool IsEnabled() => UninstallToolsGlobalConfig.ScanScoop;
        public string DisplayName => Localisation.Progress_AppStores_Scoop;

        [JsonSerializable(typeof(ScoopConfig))]
        [JsonSerializable(typeof(AppInstall))]
        [JsonSerializable(typeof(AppManifest))]
        private sealed partial class JsonContext : JsonSerializerContext
        { }
    }
}

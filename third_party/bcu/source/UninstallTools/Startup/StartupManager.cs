// SPDX-License-Identifier: Apache-2.0
// Modified by OpenUninstall (2026): only associate startup commands with their unique deepest installation directory.
using System;
using System.Collections.Generic;
using System.Linq;
using Klocman.Tools;
using Microsoft.Win32.TaskScheduler;
using UninstallTools.Properties;
using UninstallTools.Factory;
using UninstallTools.Startup.Browser;
using UninstallTools.Startup.Normal;
using UninstallTools.Startup.Service;
using UninstallTools.Startup.Task;

namespace UninstallTools.Startup
{
    public static class StartupManager
    {
        static StartupManager()
        {
            Factories = new Dictionary<string, Func<IEnumerable<StartupEntryBase>>>
            {
                { Localisation.StartupEntries, StartupEntryFactory.GetStartupItems },
                { Localisation.Startup_ShortName_Task, TaskEntryFactory.GetTaskStartupEntries },
                { Localisation.Startup_Shortname_BrowserHelper, BrowserEntryFactory.GetBrowserHelpers },
                { Localisation.Startup_ShortName_Service, ServiceEntryFactory.GetServiceEntries }
            };
        }

        public static Dictionary<string, Func<IEnumerable<StartupEntryBase>>> Factories { get; }

        /// <summary>
        /// Fill in the ApplicationUninstallerEntry.StartupEntries property with a list of related StartupEntry objects.
        /// Reset assignments before matching the current scan.
        /// </summary>
        /// <param name="allUninstallerEntries">Uninstaller entries to assign to</param>
        /// <param name="allStartupEntries">Startup entries to assign</param>
        public static void AssignStartupEntries(IEnumerable<ApplicationUninstallerEntry> allUninstallerEntries,
            IEnumerable<StartupEntryBase> allStartupEntries)
        {
            var startups = allStartupEntries.ToList();
            var uninstallers = allUninstallerEntries.ToList();

            foreach (var entry in uninstallers) entry.StartupEntries = null;
            if (startups.Count == 0) return;

            // Shared helper directories and similar product names do not establish ownership.
            var candidates = uninstallers.Where(entry => entry.IsInstallLocationValid() &&
                    !UninstallToolsGlobalConfig.IsKnownFolder(entry.InstallLocation))
                .OrderByDescending(entry => entry.InstallLocation.Length).ToList();
            var assigned = new Dictionary<ApplicationUninstallerEntry, List<StartupEntryBase>>();
            foreach (var startup in startups)
            {
                var owners = candidates.Where(entry =>
                        ApplicationEntryTools.InDirectory(startup.CommandFilePath, entry.InstallLocation))
                    .Take(2).ToList();
                if (owners.Count == 0 || owners.Count == 2 &&
                    owners[0].InstallLocation.Length == owners[1].InstallLocation.Length) continue;
                if (!assigned.TryGetValue(owners[0], out var list))
                    assigned[owners[0]] = list = new List<StartupEntryBase>();
                list.Add(startup);
            }
            foreach (var pair in assigned) pair.Key.StartupEntries = pair.Value;
        }

        public static IEnumerable<StartupEntryBase> GetAllStartupItems()
        {
            return Factories.Values.Aggregate(Enumerable.Empty<StartupEntryBase>(),
                (result, factory) => result.Concat(factory()));
        }

        /// <summary>
        /// Open locations of the startup entries in respective applications. (regedit, win explorer, task scheduler)
        /// </summary>
        public static void OpenStartupEntryLocations(IEnumerable<StartupEntryBase> selection)
        {
            var startupEntryBases = selection as IList<StartupEntryBase> ?? selection.ToList();
            var regOpened = false;

            if (startupEntryBases.Any(x => x is TaskEntry))
                TaskService.Instance.StartSystemTaskSchedulerManager();

            var browserAddon = startupEntryBases.OfType<BrowserHelperEntry>().FirstOrDefault();
            if (browserAddon != null)
            {
                RegistryTools.OpenRegKeyInRegedit(browserAddon.FullLongName);
                regOpened = true;
            }

            foreach (var item in startupEntryBases)
            {
                if (item is StartupEntry s && s.IsRegKey)
                {
                    if (!regOpened)
                    {
                        RegistryTools.OpenRegKeyInRegedit(item.ParentLongName);
                        regOpened = true;
                    }
                }
                else if (!string.IsNullOrEmpty(item.FullLongName))
                    WindowsTools.OpenExplorerFocusedOnObject(item.FullLongName);
                else if (!string.IsNullOrEmpty(item.CommandFilePath))
                    WindowsTools.OpenExplorerFocusedOnObject(item.CommandFilePath);
            }
        }
    }
}
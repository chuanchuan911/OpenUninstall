/*
    Copyright (c) 2018 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): remove wildcard SearchOption.AllDirectories deletion in RemoveApp, validate canonicalName against path traversal, avoid following reparse points, and route exceptions to LogWriter instead of stdout.
*/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Threading;
using Klocman;
using Klocman.Tools;
using Microsoft.Win32;
using Newtonsoft.Json;

namespace OculusHelper
{
    internal static class OculusManager
    {
        private static IEnumerable<string> _oculusLibraryLocations;

        private static IEnumerable<string> OculusLibraryLocations =>
            _oculusLibraryLocations ?? (_oculusLibraryLocations = FindOculusLibraryLocations());

        private static IEnumerable<string> FindOculusLibraryLocations()
        {
            var libPaths = new List<string>();

            // Default library is in install dir and is not listed in the Libraries key.
            foreach (var softwareKey in new[]
                {@"SOFTWARE\Oculus VR, LLC\Oculus", @"SOFTWARE\WOW6432Node\Oculus VR, LLC\Oculus"})
                try
                {
                    using (var key = Registry.LocalMachine.OpenSubKey(softwareKey))
                    {
                        if (key != null)
                            if (key.GetValue("Base", null, RegistryValueOptions.None) is string path)
                                libPaths.Add(path);
                    }
                }
                catch (SystemException ex)
                {
                    LogWriter.WriteExceptionToLog(ex);
                }

            const string oculusLibPath = @"Software\Oculus VR, LLC\Oculus\Libraries";

            // Each user can have different libaries set up
            foreach (var userName in Registry.Users.GetSubKeyNames())
                try
                {
                    using (var key = Registry.Users.OpenSubKey(Path.Combine(userName, oculusLibPath), false))
                    {
                        if (key == null) continue;

                        foreach (var libKeyName in key.GetSubKeyNames())
                            using (var libKey = key.OpenSubKey(libKeyName))
                            {
                                if (libKey != null)
                                    if (libKey.GetValue("Path", null, RegistryValueOptions.None) is string path)
                                        libPaths.Add(path);
                            }
                    }
                }
                catch (SystemException ex)
                {
                    LogWriter.WriteExceptionToLog(ex);
                }

            return libPaths.Select(x => x.Trim().ToLowerInvariant())
                .Select(PathTools.ResolveVolumeIdToPath)
                .Where(Directory.Exists)
                .Distinct();
        }

        public static IEnumerable<OculusApp> QueryOculusApps()
        {
            var apps = new List<OculusApp>();

            foreach (var lib in OculusLibraryLocations)
            {
                var software = Path.Combine(lib, "Software");
                //var support = Path.Combine(lib, "Support");
                var manifests = Path.Combine(lib, "Manifests");
                if (!Directory.Exists(manifests)) continue;

                var jsonFiles = Directory.GetFiles(manifests)
                    .Where(x => x.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
                foreach (var jsonFile in jsonFiles)
                {
                    if (!File.Exists(jsonFile)) continue;

                    try
                    {
                        var json = JsonConvert.DeserializeXNode(File.ReadAllText(jsonFile), "root")?.Root;
                        if (json == null) continue;

                        var name = json.Element("canonicalName")?.Value;
                        if (string.IsNullOrWhiteSpace(name)) continue;

                        var installLoc = Path.Combine(software, name);
                        if (!Directory.Exists(installLoc)) continue;

                        var launchFile = json.Element("launchFile")?.Value;
                        var executable = string.IsNullOrWhiteSpace(launchFile)
                            ? null
                            : Path.Combine(installLoc, launchFile);

                        apps.Add(new OculusApp(
                            name,
                            json.Element("version")?.Value,
                            "true".Equals(json.Element("isCore")?.Value, StringComparison.OrdinalIgnoreCase),
                            installLoc,
                            executable));
                    }
                    catch (SystemException ex)
                    {
                        LogWriter.WriteExceptionToLog(ex);
                    }
                }
            }

            return apps;
        }

        public static void RemoveApp(string canonicalName)
        {
            Console.WriteLine("Looking for apps with canonical name: " + canonicalName);

            var apps = QueryOculusApps()
                .Where(x => canonicalName.Equals(x.CanonicalName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (apps.Count == 0)
            {
                Console.WriteLine("Invalid app name or app can't be uninstalled");
                throw new Exception($"{canonicalName} is not a recognized or allowed app name");
            }

            foreach (var app in apps)
                RemoveApp(app);
        }

        public static void RemoveApp(OculusApp app)
        {
            if (string.IsNullOrWhiteSpace(app.CanonicalName) ||
                app.CanonicalName.Contains("..") ||
                app.CanonicalName.IndexOfAny(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) >= 0)
            {
                throw new ArgumentException("Invalid Oculus canonical name: " + app.CanonicalName);
            }

            CloseOculusClient();

            Console.WriteLine("Removing Oculus app: " + app.CanonicalName);

            foreach (var libraryLocation in OculusLibraryLocations)
            {
                var exactAppDir = Path.Combine(libraryLocation, "Software", app.CanonicalName);
                if (Directory.Exists(exactAppDir))
                {
                    Console.WriteLine("Deleting " + exactAppDir);
                    DeleteDirectoryNoFollow(exactAppDir);
                }

                var manifestsDir = Path.Combine(libraryLocation, "Manifests");
                foreach (var suffix in new[] { ".json", ".json.mini" })
                {
                    var manifestFile = Path.Combine(manifestsDir, app.CanonicalName + suffix);
                    if (File.Exists(manifestFile))
                    {
                        Console.WriteLine("Deleting " + manifestFile);
                        File.Delete(manifestFile);
                    }
                }
            }

            RestartOculusService();

            Console.WriteLine("Finished");
        }

        private static void DeleteDirectoryNoFollow(string dirPath)
        {
            if (!Directory.Exists(dirPath)) return;
            if ((File.GetAttributes(dirPath) & FileAttributes.ReparsePoint) != 0)
            {
                Directory.Delete(dirPath, false);
                return;
            }
            foreach (var file in Directory.EnumerateFiles(dirPath))
                File.Delete(file);
            foreach (var sub in Directory.EnumerateDirectories(dirPath))
                DeleteDirectoryNoFollow(sub);
            Directory.Delete(dirPath, false);
        }

        /// <summary>
        /// After removing an app the oculus library service has to be restarted to update the state.
        /// </summary>
        private static void RestartOculusService()
        {
            try
            {
                // Library service can't be restarted by itself, have to do it through OVRService
                var serviceController = new ServiceController(@"OVRService");

                if(serviceController.Status.Equals(ServiceControllerStatus.Stopped)) return;

                if (serviceController.Status.Equals(ServiceControllerStatus.Running) || 
                    serviceController.Status.Equals(ServiceControllerStatus.StartPending))
                {
                    Console.WriteLine("Stopping Oculus VR Services...");
                    serviceController.Stop();
                }
                serviceController.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
                Console.WriteLine("Restarting Oculus VR Services...");
                serviceController.Start();
                serviceController.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
            }
            catch (SystemException ex)
            {
                Console.WriteLine("Restarting Oculus VR Service failed - " + ex.Message);
            }
        }

        private static void CloseOculusClient()
        {
            var processes = Process.GetProcessesByName("OculusClient");

            if (processes.Length == 0) return;

            Console.WriteLine("Closing Oculus Client...");

            foreach (var process in processes)
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill(true);
                }
                catch (SystemException ex)
                {
                    Console.WriteLine($"Failed to kill process {process.ProcessName} - {ex.Message}");
                    Console.WriteLine("Please close the Oculus Client manually to continue.");
                }
            }

            Console.WriteLine("Waiting for Oculus Client to close...");

            while (processes.Any(x=>!x.HasExited))
            {
                Thread.Sleep(250);
            }
        }
    }
}
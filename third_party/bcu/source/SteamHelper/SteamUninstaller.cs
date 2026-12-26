/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): disable destructive Steam process kill + raw Directory.Delete in silent mode; always use official Steam uninstall protocol with bounded timeout and safe stdin check.
*/

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace SteamHelper
{
    internal static class SteamUninstaller
    {
        private static readonly TimeSpan MaxWaitDuration = TimeSpan.FromMinutes(20);

        public static void UninstallSteamApp(SteamApplicationInfo appInfo, bool silent)
        {
            Console.WriteLine("Uninstalling SteamApp with ID {0} via official Steam client", appInfo.AppId);
            // OpenUninstall safety policy: never kill Steam.exe or call raw Directory.Delete bypassing SafetyGate/rollback.
            LoudUninstall(appInfo);
        }

        private static void LoudUninstall(SteamApplicationInfo appInfo)
        {
            Console.WriteLine("Running " + appInfo.UninstallString);
            var uninstallCommand = Misc.SeparateArgsFromCommand(appInfo.UninstallString);
            Process.Start(new ProcessStartInfo(uninstallCommand.Key, uninstallCommand.Value) { UseShellExecute = true });

            var deadline = DateTime.UtcNow + MaxWaitDuration;
            while (File.Exists(appInfo.ManifestPath))
            {
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException("Timed out waiting for Steam client to complete uninstall.");

                Thread.Sleep(400);
                try
                {
                    if (!Console.IsInputRedirected && Console.KeyAvailable)
                        throw new OperationCanceledException();
                }
                catch (InvalidOperationException)
                {
                    // Running without an interactive console handle (e.g., GUI host)
                }
            }
        }
    }
}

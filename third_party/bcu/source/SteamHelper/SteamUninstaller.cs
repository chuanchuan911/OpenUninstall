/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): disable destructive Steam process kill + raw Directory.Delete in silent mode; always use official Steam uninstall protocol with bounded timeout and safe stdin check.
    Modified by OpenUninstall (2026): launch only the interactive client with a numeric ID and observe failures with a monotonic timeout.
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

        public static void UninstallSteamApp(SteamApplicationInfo appInfo)
        {
            var start = new ProcessStartInfo(SteamInstallation.Instance.MainExecutableFilename)
            {
                UseShellExecute = false,
                WorkingDirectory = SteamInstallation.Instance.InstallationDirectory
            };
            start.ArgumentList.Add($"steam://uninstall/{appInfo.AppId}");
            using var process = Process.Start(start) ?? throw new IOException("Steam failed to start.");
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                if (process.HasExited && process.ExitCode != 0)
                    throw new IOException($"Steam exited with code {process.ExitCode}.");

                // File.Exists also returns false on access errors. Only an absent file confirms removal.
                try { _ = File.GetAttributes(appInfo.ManifestPath); }
                catch (FileNotFoundException) { return; }

                if (elapsed.Elapsed >= MaxWaitDuration)
                    throw new TimeoutException("Timed out waiting for Steam client to complete uninstall.");

                Thread.Sleep(400);
                try
                {
                    if (!Console.IsInputRedirected && Console.KeyAvailable)
                        throw new OperationCanceledException();
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException)
                {
                    // Running without an interactive console handle (e.g., GUI host)
                }
            }
        }
    }
}

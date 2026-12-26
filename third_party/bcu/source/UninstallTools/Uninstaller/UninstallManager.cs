/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): enforce provider policy in all dispatch paths, remove temporary NSIS execution, surface launch and wait errors.
*/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Klocman.Extensions;
using Klocman.Tools;
using UninstallTools.Factory;

namespace UninstallTools.Uninstaller
{
    public static class UninstallManager
    {
        private static readonly string[] SystemExecutables = { "msiexec", "msiexec.exe", "rundll32", "rundll32.exe", "sdbinst", "sdbinst.exe" };
        internal static readonly TimeSpan MaxProcessWait = TimeSpan.FromMinutes(30);

        // Core runs processes itself to supervise the complete process tree.
        // Keep the provenance checks shared with callers of the legacy API.
        public static bool MatchesProviderCommand(ApplicationUninstallerEntry entry, string command)
        {
            if (entry == null || string.IsNullOrWhiteSpace(command)) return false;
            if (entry.UninstallerKind is UninstallerType.PowerShell or UninstallerType.Chocolatey)
                return FactoryTools.HasPackageCommand(entry) && command == entry.UninstallString;
            if (entry.UninstallerKind == UninstallerType.Steam)
                return SteamFactory.TryGetAppId(entry.RatingId, out var id) &&
                       command == $"\"{SteamFactory.SteamHelperPath}\" uninstall {id}";
            if (entry.UninstallerKind == UninstallerType.StoreApp)
            {
                try { return command == StoreAppFactory.GetHelperCommand(entry.Comment); }
                catch (ArgumentException) { return false; }
            }
            return false;
        }

        private static void CheckRemovalAllowed(ApplicationUninstallerEntry entry)
        {
            ArgumentNullException.ThrowIfNull(entry);
            if (entry.UninstallerKind == UninstallerType.Oculus)
                throw new NotSupportedException(OculusFactory.ManualRemovalMessage);
            if (entry.UninstallerKind is UninstallerType.PowerShell or UninstallerType.Chocolatey &&
                !FactoryTools.HasPackageCommand(entry))
                throw new NoWayToUninstallException();
            if (ApplicationEntryTools.IsInventoryOnly(entry) || entry.UninstallerKind == UninstallerType.SimpleDelete)
                throw new NoWayToUninstallException();
        }

        private static int StartAndWait(ProcessStartInfo info)
        {
            ValidateExecutable(info);
            using var process = Process.Start(info) ?? throw new IOException("The operation did not start a process.");
            if (!process.WaitForExit(MaxProcessWait))
                throw new TimeoutException("The operation timed out. Check its status before retrying.");
            return process.ExitCode;
        }

        /// <summary>
        ///     Rename the uninstaller entry by changing registry data. The entry is not refreshed in the process.
        /// </summary>
        public static bool Rename(this ApplicationUninstallerEntry entry, string newName)
        {
            if (string.IsNullOrEmpty(newName) || newName.ContainsAny(StringTools.InvalidPathChars))
                return false;

            using (var key = entry.OpenRegKey(true))
            {
                key.SetValue(RegistryFactory.RegistryNameDisplayName, newName);
            }
            return true;
        }

        /// <summary>
        ///     Uninstall multiple items in sequence. Items are uninstalled in order specified by the configuration.
        ///     This is a non-blocking method, a controller object is returned for monitoring of the task.
        ///     The task waits until an uninstaller fully exits before running the next one.
        /// </summary>
        /// <param name="targets">Uninstallers to run.</param>
        /// <param name="configuration">How the uninstallers should be ran.</param>
        public static BulkUninstallTask CreateBulkUninstallTask(IReadOnlyList<BulkUninstallEntry> targets,
            BulkUninstallConfiguration configuration)
        {
            return new BulkUninstallTask(targets, configuration);
        }

        /// <summary>
        ///     Start the default uninstaller with normal UI
        /// </summary>
        /// <exception cref="IOException">Uninstaller returned error code.</exception>
        /// <exception cref="NoWayToUninstallException">There are no usable ways of uninstalling this entry </exception>
        /// <exception cref="FormatException">Exception while decoding or attempting to run the uninstaller command. </exception>
        public static Process RunUninstaller(this ApplicationUninstallerEntry entry)
        {
            return RunUninstaller(entry, false, false);
        }

        /// <summary>
        ///     Start selected uninstaller type. If selected type is not available, fall back to the default.
        /// </summary>
        /// <param name="entry">Application to uninstall</param>
        /// <param name="silentIfAvailable">Choose quiet uninstaller if it's available.</param>
        /// <param name="simulate">If true, nothing will actually be uninstalled</param>
        /// <param name="safeMode">Retained for caller compatibility. All modes run the original executable in place.</param>
        /// <exception cref="IOException">Uninstaller returned error code.</exception>
        /// <exception cref="NoWayToUninstallException">There are no usable ways of uninstalling this entry </exception>
        /// <exception cref="FormatException">Exception while decoding or attempting to run the uninstaller command. </exception>
        public static Process RunUninstaller(this ApplicationUninstallerEntry entry, bool silentIfAvailable, bool simulate, bool safeMode = false)
        {
            CheckRemovalAllowed(entry);
            var quiet = silentIfAvailable && entry.QuietUninstallPossible &&
                        entry.UninstallerKind != UninstallerType.Steam;
            var command = quiet ? entry.QuietUninstallString : entry.UninstallString;
            if (entry.UninstallerKind == UninstallerType.Steam)
            {
                if (!SteamFactory.TryGetAppId(entry.RatingId, out var id)) throw new NoWayToUninstallException();
                command = $"\"{SteamFactory.SteamHelperPath}\" uninstall {id}";
            }
            if (entry.UninstallerKind == UninstallerType.StoreApp)
                command = StoreAppFactory.GetHelperCommand(entry.Comment);
            if (entry.UninstallerKind == UninstallerType.Msiexec)
            {
                if (MsiCommandIdentity.TryRead(entry, entry.UninstallString, out var product))
                {
                    if (quiet && !string.IsNullOrWhiteSpace(command) &&
                        (!MsiCommandIdentity.TryRead(entry, command, out var requested) || requested != product))
                        throw new NoWayToUninstallException();
                    command = GetMsiString(product, quiet ? MsiUninstallModes.QuietUninstall : MsiUninstallModes.Uninstall);
                }
                else
                {
                    // Do not turn a Burn bundle into an MSI. Leave Burn to the Core planner.
                    throw new NoWayToUninstallException();
                }
            }
            if (string.IsNullOrWhiteSpace(command)) throw new NoWayToUninstallException();

            // Parse before simulation but never create a temporary executable or launch a shell on parse failure.
            var startInfo = ProcessTools.SeparateArgsFromCommand(command).ToProcessStartInfo();
            if (simulate) return null;
            if (quiet && QuietUninstallerIsCLI(entry)) startInfo.WindowStyle = ProcessWindowStyle.Minimized;
            ValidateExecutable(startInfo);
            startInfo.UseShellExecute = !ApplicationEntryTools.IsProvider(entry);
            return Process.Start(startInfo) ?? throw new IOException("The uninstaller did not start a process.");
        }

        private static void ValidateExecutable(ProcessStartInfo startInfo)
        {
            if (!Path.IsPathFullyQualified(startInfo.FileName))
            {
                var file = startInfo.FileName;
                if (!string.Equals(Path.GetFileName(file), file, StringComparison.Ordinal) ||
                    !SystemExecutables.Contains(file, StringComparer.OrdinalIgnoreCase))
                    throw new NoWayToUninstallException();
                startInfo.FileName = Path.Combine(Environment.SystemDirectory, Path.ChangeExtension(file, ".exe"));
            }
            if (!FactoryTools.IsLocalPath(startInfo.FileName)) throw new NoWayToUninstallException();
        }

        public static bool QuietUninstallerIsCLI(this ApplicationUninstallerEntry entry)
        {
            if (string.IsNullOrEmpty(entry.QuietUninstallString)) return false;
            switch (entry.UninstallerKind)
            {
                case UninstallerType.PowerShell:
                case UninstallerType.Steam:
                case UninstallerType.WindowsFeature:
                case UninstallerType.WindowsUpdate:
                case UninstallerType.StoreApp:
                case UninstallerType.Oculus:
                    return true;

                default:
                    return entry.QuietUninstallString.StartsWith("cmd ", StringComparison.OrdinalIgnoreCase) ||
                        entry.QuietUninstallString.Contains("cmd.exe", StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>
        ///     Uninstall using msiexec in selected mode. If no guid is present nothing is done and -1 is returned.
        /// </summary>
        /// <param name="entry">Application to uninstall</param>
        /// <param name="mode">Mode of the MsiExec run.</param>
        /// <param name="simulate">If true, nothing will be actually uninstalled</param>
        /// <exception cref="IOException">Uninstaller returned error code.</exception>
        /// <exception cref="NoWayToUninstallException">There are no usable ways of uninstalling this entry </exception>
        /// <exception cref="FormatException">Exception while decoding or attempting to run the uninstaller command. </exception>
        public static int UninstallUsingMsi(this ApplicationUninstallerEntry entry, MsiUninstallModes mode,
            bool simulate)
        {
            CheckRemovalAllowed(entry);
            if (ApplicationEntryTools.IsProvider(entry)) throw new NoWayToUninstallException();
            try
            {
                if (!MsiCommandIdentity.TryRead(entry, entry.UninstallString, out var product))
                    throw new NoWayToUninstallException();
                var uninstallPath = GetMsiString(product, mode);
                if (string.IsNullOrEmpty(uninstallPath))
                    return -1;

                var startInfo = ProcessTools.SeparateArgsFromCommand(uninstallPath).ToProcessStartInfo();
                startInfo.UseShellExecute = false;
                if (simulate) return 0;
                return StartAndWait(startInfo);
            }
            catch (IOException)
            {
                throw;
            }
            catch (NoWayToUninstallException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not TimeoutException and not System.ComponentModel.Win32Exception)
            {
                throw new FormatException(ex.Message, ex);
            }
        }

        internal static string GetMsiString(Guid bundleProviderKey, MsiUninstallModes mode)
        {
            if (bundleProviderKey == Guid.Empty) return string.Empty;

            switch (mode)
            {
                case MsiUninstallModes.InstallModify:
                    return $"\"{Path.Combine(Environment.SystemDirectory, "msiexec.exe")}\" /I{bundleProviderKey:B}";

                case MsiUninstallModes.QuietUninstall:
                    return $"\"{Path.Combine(Environment.SystemDirectory, "msiexec.exe")}\" /qb /X{bundleProviderKey:B} REBOOT=ReallySuppress /norestart";

                case MsiUninstallModes.Uninstall:
                    return $"\"{Path.Combine(Environment.SystemDirectory, "msiexec.exe")}\" /X{bundleProviderKey:B}";

                default:
                    throw new ArgumentOutOfRangeException(nameof(mode), mode, @"Unknown mode");
            }
        }

        public static int Modify(this ApplicationUninstallerEntry entry, bool simulate)
        {
            CheckRemovalAllowed(entry);
            if (ApplicationEntryTools.IsProvider(entry)) throw new NoWayToUninstallException();
            try
            {
                if (string.IsNullOrEmpty(entry.ModifyPath)) return -1;

                var startInfo = ProcessTools.SeparateArgsFromCommand(entry.ModifyPath).ToProcessStartInfo();
                startInfo.UseShellExecute = false;
                if (simulate) return 0;
                return StartAndWait(startInfo);
            }
            catch (IOException)
            {
                throw;
            }
            catch (InvalidOperationException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not TimeoutException and not System.ComponentModel.Win32Exception)
            {
                throw new FormatException(ex.Message, ex);
            }
        }
    }
}

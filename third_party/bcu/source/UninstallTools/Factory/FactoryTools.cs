/*
    Copyright (c) 2018 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): guard Process.Start against Win32Exception and enforce bounded async stdout read + exit timeout.
    Modified by OpenUninstall (2026): share a single process deadline, discard failed output and isolate malformed helper records.
    Modified by OpenUninstall (2026): carry completeness with each inventory and distinguish missing paths from unreadable ones.
*/

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace UninstallTools.Factory
{
    // Each factory owns one result per invocation. A partial inventory can still contain useful rows.
    internal sealed class InventoryResult : List<ApplicationUninstallerEntry>
    {
        public bool IsIncomplete { get; set; }

        internal void CheckHelperOutput(string output, bool allowEmpty = true)
        {
            // The process reader reserves null for failure. Some successful queries emit no records.
            if (output == null || (Count == 0 && (!allowEmpty || !string.IsNullOrWhiteSpace(output))))
                IsIncomplete = true;
        }
    }

    internal static class FactoryTools
    {
        // Mirror the optional helpers' registration sources. Access errors must reach the factory runner.
        internal static bool HasRegistration(RegistryKey hive, string path, string valueName = null)
        {
            using var key = hive.OpenSubKey(path);
            return key != null && (valueName == null || key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) != null);
        }

        /// <summary>
        /// Warning: only use with helpers that output unicode and use 0 as success return code.
        /// </summary>
        internal static string StartHelperAndReadOutput(string filename, string args)
            => ReadProcessOutput(filename, args, Encoding.Unicode, 15000);

        internal static string ReadProcessOutput(string filename, string args, Encoding encoding, int timeoutMs)
        {
            if (!IsLocalWithoutLinks(filename) || !File.Exists(filename)) return null;
            try
            {
                using var process = Process.Start(new ProcessStartInfo(filename, args)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = encoding
                });
                if (process == null) return null;
                try
                {
                    process.StandardInput.Close();
                    var output = process.StandardOutput.ReadToEndAsync();
                    var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
                    Task.WhenAll(output, errors, process.WaitForExitAsync())
                        .WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).GetAwaiter().GetResult();
                    if (process.ExitCode == 0) return output.GetAwaiter().GetResult();
                    Trace.WriteLine($"[Helper] {filename} exited with {process.ExitCode}.");
                }
                catch
                {
                    try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                    catch (SystemException ex) { Trace.WriteLine(ex.Message); }
                    throw;
                }
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or TimeoutException or UnauthorizedAccessException)
            {
                Trace.WriteLine($"[Helper] {filename} failed: {ex.Message}");
            }
            return null;
        }

        internal static IEnumerable<Dictionary<string, string>> ExtractAppDataSetsFromHelperOutput(string helperOutput)
        {
            if (string.IsNullOrEmpty(helperOutput)) yield break;
            using var reader = new StringReader(helperOutput);
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var malformed = false;
            while (true)
            {
                var line = reader.ReadLine();
                if (string.IsNullOrWhiteSpace(line))
                {
                    if (!malformed && fields.Count != 0) yield return fields;
                    if (line == null) yield break;
                    fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    malformed = false;
                    continue;
                }
                var split = line.IndexOf(':');
                if (split <= 0 || !fields.TryAdd(line[..split].Trim(), line[(split + 1)..].Trim()))
                    malformed = true;
            }
        }

        internal static bool IsLocalPath(string path) =>
            !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) &&
            char.IsAsciiLetter(path[0]) && path[1] == ':' && !path.AsSpan(2).Contains(':') &&
            !path.Split('\\', '/').Any(part => part.EndsWith('.') || part.EndsWith(' '));

        internal enum LocalPathStatus { Missing, Unsafe, Present }

        internal static bool IsLocalWithoutLinks(string path) => InspectLocalPath(path) == LocalPathStatus.Present;

        internal static LocalPathStatus InspectLocalPath(string path)
        {
            if (!IsLocalPath(path)) return LocalPathStatus.Unsafe;
            try
            {
                var full = Path.GetFullPath(path);
                var current = Path.GetPathRoot(full);
                foreach (var segment in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
                {
                    current = Path.Combine(current, segment);
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return LocalPathStatus.Unsafe;
                }
                return LocalPathStatus.Present;
            }
            catch (FileNotFoundException) { return LocalPathStatus.Missing; }
            catch (DirectoryNotFoundException) { return LocalPathStatus.Missing; }
            catch (SystemException) { return LocalPathStatus.Unsafe; }
        }

        // Inventory objects are mutable and can also be deserialized. Do not take a package command
        // from a similarly named registry record, a stale cache or a different install scope.
        private sealed record PackageCommand(UninstallerType Kind, string Id, string Location, string Command);
        private static readonly ConditionalWeakTable<ApplicationUninstallerEntry, PackageCommand> PackageCommands = new();

        internal static void RecordPackageCommand(ApplicationUninstallerEntry entry)
        {
            PackageCommands.Add(entry, new PackageCommand(entry.UninstallerKind, entry.RatingId, entry.InstallLocation, entry.UninstallString));
        }

        internal static bool HasPackageCommand(ApplicationUninstallerEntry entry) =>
            PackageCommands.TryGetValue(entry, out var command) && command.Kind == entry.UninstallerKind &&
            entry.RegistryPath == null && entry.RatingId == command.Id && command.Location == entry.InstallLocation &&
            command.Command == entry.UninstallString && string.IsNullOrEmpty(entry.QuietUninstallString);

        internal static bool IsPackageId(string name) =>
            name is { Length: > 0 and <= 128 } && (char.IsAsciiLetterOrDigit(name[0]) || name[0] == '_') &&
            !name.EndsWith('.') && !name.Contains("..") &&
            name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+');

        internal static bool CheckIsValid(ApplicationUninstallerEntry target, IEnumerable<Guid> msiProducts)
        {
            if (ApplicationEntryTools.IsInventoryOnly(target))
                return true; // Valid inventory does not imply that removal is possible.
            if (string.IsNullOrEmpty(target.UninstallerFullFilename))
                return false;

            bool isPathRooted;
            try
            {
                isPathRooted = Path.IsPathRooted(target.UninstallerFullFilename);
            }
            catch (ArgumentException)
            {
                isPathRooted = false;
            }

            if (isPathRooted && File.Exists(target.UninstallerFullFilename))
                return true;

            if (target.UninstallerKind == UninstallerType.Msiexec)
                return msiProducts.Contains(target.BundleProviderKey);

            return !isPathRooted;
        }
    }
}

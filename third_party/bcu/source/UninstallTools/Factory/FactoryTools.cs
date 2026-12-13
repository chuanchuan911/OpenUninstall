/*
    Copyright (c) 2018 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): guard Process.Start against Win32Exception and enforce bounded async stdout read + exit timeout.
*/

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Klocman.Extensions;
using Klocman.Forms.Tools;

namespace UninstallTools.Factory
{
    internal static class FactoryTools
    {
        /// <summary>
        /// Warning: only use with helpers that output unicode and use 0 as success return code.
        /// </summary>
        internal static string StartHelperAndReadOutput(string filename, string args)
        {
            if (!File.Exists(filename)) return null;

            try
            {
                using (var process = Process.Start(new ProcessStartInfo(filename, args)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.Unicode
                }))
                {
                    if (process == null) return null;
                    var sw = Stopwatch.StartNew();
                    var readTask = process.StandardOutput.ReadToEndAsync();
                    var completed = readTask.Wait(15000);
                    var remainingMs = (int)Math.Max(100, 15000 - sw.ElapsedMilliseconds);
                    var exited = completed && process.WaitForExit(remainingMs);
                    if (!exited)
                    {
                        try { process.Kill(entireProcessTree: true); } catch { }
                        try { readTask.Wait(500); } catch { }
                        Trace.WriteLine($"[Helper] Timed out running {filename} {args} after {sw.ElapsedMilliseconds}ms");
                        return null;
                    }
                    Trace.WriteLine($"[Performance] Running command {filename} {args} took {sw.ElapsedMilliseconds}ms");
                    return process.ExitCode == 0 ? readTask.GetAwaiter().GetResult() : null;
                }
            }
            catch (Win32Exception ex)
            {
                Trace.WriteLine($"[Helper] Failed to start {filename}: {ex.Message}");
                return null;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or AggregateException)
            {
                Trace.WriteLine($"[Helper] Error running {filename}: {ex.Message}");
                return null;
            }
        }

        internal static IEnumerable<Dictionary<string, string>> ExtractAppDataSetsFromHelperOutput(string helperOutput)
        {
            ICollection<string> allParts = helperOutput.SplitNewlines(StringSplitOptions.None);
            while (allParts.Count > 0)
            {
                var singleAppParts = allParts.TakeWhile(x => !String.IsNullOrEmpty(x)).ToList();
                allParts = allParts.Skip(singleAppParts.Count + 1).ToList();

                if (!singleAppParts.Any())
                    continue;

                yield return singleAppParts.Where(x => x.Contains(':')).ToDictionary(
                    x => x.Substring(0, x.IndexOf(":", StringComparison.Ordinal)).Trim(),
                    x => x.Substring(x.IndexOf(":", StringComparison.Ordinal) + 1).Trim());
            }
        }

        internal static bool CheckIsValid(ApplicationUninstallerEntry target, IEnumerable<Guid> msiProducts)
        {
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
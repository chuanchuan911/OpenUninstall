/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): replaced slow COM Scripting.FileSystemObject fallback with bounded, reparse-point-safe .NET directory size estimation.
*/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Klocman.Extensions;
using Klocman.IO;
using File = System.IO.File;

namespace UninstallTools.Factory.InfoAdders
{
    public class FastSizeGenerator : IMissingInfoAdder
    {
        private static volatile bool _everythingAvailable;

        static FastSizeGenerator()
        {
            try
            {
                if (EvGetSize(UninstallToolsGlobalConfig.AssemblyLocation).GetKbSize() == 0)
                    throw new SystemException("Test failed to get valid BCU directory size");

                _everythingAvailable = true;
            }
            catch (Exception ex)
            {
                _everythingAvailable = false;
                Trace.WriteLine(@"FastSizeGenerator: Everything search engine is not available - " + ex.Message);
            }
        }

        public void AddMissingInformation(ApplicationUninstallerEntry target)
        {
            if (!Directory.Exists(target.InstallLocation) || UninstallToolsGlobalConfig.IsSystemDirectory(target.InstallLocation))
                return;

            if (_everythingAvailable)
            {
                try
                {
                    target.EstimatedSize = EvGetSize(target.InstallLocation);
                    return;
                }
                catch (Exception ex)
                {
                    Trace.WriteLine(ex);
                    _everythingAvailable = false;
                }
            }

            try
            {
                var bytes = EstimateDirectoryBytesBounded(target.InstallLocation, maxMs: 35, maxFiles: 4000);
                if (bytes > 0)
                    target.EstimatedSize = FileSize.FromBytes(bytes);
            }
            catch (Exception ex)
            {
                Trace.WriteLine(ex);
            }
        }

        private static long EstimateDirectoryBytesBounded(string rootPath, int maxMs, int maxFiles)
        {
            long total = 0;
            int count = 0;
            var sw = Stopwatch.StartNew();
            var stack = new Stack<DirectoryInfo>();
            var root = new DirectoryInfo(rootPath);
            if (!root.Exists || (root.Attributes & FileAttributes.ReparsePoint) != 0)
                return 0;

            stack.Push(root);
            while (stack.Count > 0)
            {
                if (sw.ElapsedMilliseconds >= maxMs || count >= maxFiles)
                    break;

                var dir = stack.Pop();
                try
                {
                    foreach (var fi in dir.EnumerateFiles())
                    {
                        total += fi.Length;
                        if (++count >= maxFiles || ((count & 127) == 0 && sw.ElapsedMilliseconds >= maxMs))
                            return total;
                    }

                    foreach (var sub in dir.EnumerateDirectories())
                    {
                        if ((sub.Attributes & FileAttributes.ReparsePoint) != 0)
                            continue;
                        stack.Push(sub);
                    }
                }
                catch
                {
                    // Skip inaccessible subdirectories
                }
            }

            return total;
        }

        private static FileSize EvGetSize(string path)
        {
            path = Path.GetFullPath(path);
            var output = StartHelperAndReadOutput($"-size -a-d -size-leading-zero -no-digit-grouping -size-format 1 path:\"{path}\"").Result;
            var allResults = output.SplitNewlines(StringSplitOptions.RemoveEmptyEntries);

            long sum = 0;
            foreach (var result in allResults)
            {
                var split = result.Split(new[] { ' ' }, 2, StringSplitOptions.None);
                sum += long.Parse(split[0]);
            }
            return FileSize.FromBytes(sum);
        }

        private static async Task<string> StartHelperAndReadOutput(string args)
        {
            var esPath = Path.Combine(UninstallToolsGlobalConfig.AssemblyLocation, "es.exe");
            if (!File.Exists(esPath)) throw new FileNotFoundException();

            using (var process = Process.Start(new ProcessStartInfo(esPath, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            }))
            {
                if (process == null) throw new InvalidOperationException("Could not start a new process");

                var timeoutTask = Task.Delay(TimeSpan.FromSeconds(40));
                var readOutputTask = process.StandardOutput.ReadToEndAsync();
                var readErrorTask = process.StandardError.ReadToEndAsync();

                await Task.WhenAny(readOutputTask, timeoutTask);

                if (!readOutputTask.IsCompleted)
                {
                    try
                    {
                        process.Kill();
                    }
                    catch
                    {
                        // Ignore exceptions from killing the process
                    }
                    throw new TimeoutException("es.exe appears to have hung");
                }

                var output = await readOutputTask;
                var errorOutput = await readErrorTask;
                process.WaitForExit();

                if (process.ExitCode == 0) return output;

                var message = string.IsNullOrWhiteSpace(errorOutput)
                    ? "es.exe failed to connect to Everything"
                    : "es.exe failed to connect to Everything: " + errorOutput.Trim();
                throw new IOException(message, process.ExitCode);
            }
        }

        public string[] RequiredValueNames { get; } = { nameof(ApplicationUninstallerEntry.InstallLocation) };
        public bool RequiresAllValues { get; } = true;
        public bool AlwaysRun { get; } = false;
        public string[] CanProduceValueNames { get; } = { nameof(ApplicationUninstallerEntry.EstimatedSize) };
        public InfoAdderPriority Priority { get; } = InfoAdderPriority.RunLast;
    }
}

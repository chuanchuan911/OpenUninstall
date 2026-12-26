using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using OpenUninstall.Core;
using Xunit;
using Xunit.Abstractions;

namespace OpenUninstall.Tests;

// Read-only end-to-end inventory. Do not write real names, identifiers or paths to test evidence.
public sealed class InventoryPerformanceTests(ITestOutputHelper output)
{
    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr process, uint flags);

    [Fact]
    public async Task RepeatedRealInventoryAndCachedViewsPreserveIdentities()
    {
        using var environment = new TestEnvironment();
        foreach (var name in new[] { "SteamHelper", "StoreAppHelper", "OculusHelper" })
            foreach (var suffix in new[] { ".exe", ".dll", ".runtimeconfig.json", ".deps.json" })
                Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, name + suffix)), name + suffix);

        var engine = new BcuEngineService();
        using var process = Process.GetCurrentProcess();
        // TRX is emitted only at the end of a run. Preserve anonymised samples on interruption.
        var path = Environment.GetEnvironmentVariable("OU_PERF_OUTPUT");
        using var progress = string.IsNullOrWhiteSpace(path) ? null :
            new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            { AutoFlush = true };
        void Sample(string action, int index, int rows, double elapsed)
        {
            process.Refresh();
            var sample = JsonSerializer.Serialize(new
            {
                action, index, rows, ms = Math.Round(elapsed, 2),
                handles = process.HandleCount, threads = process.Threads.Count,
                gdi = GetGuiResources(process.Handle, 0), user = GetGuiResources(process.Handle, 1),
                serializers = AppDomain.CurrentDomain.GetAssemblies()
                    .Count(a => a.IsDynamic && a.GetName().Name == "Microsoft.GeneratedCode"),
                workingSet = process.WorkingSet64, privateBytes = process.PrivateMemorySize64,
                managed = GC.GetTotalMemory(false)
            });
            progress?.WriteLine(sample);
            output.WriteLine("OU_MEASURE " + sample);
        }

        Sample("start", 0, 0, 0);
        var refreshCount = Environment.GetEnvironmentVariable("OU_PERF_REFRESH_COUNT") is string value
            ? int.Parse(value, System.Globalization.CultureInfo.InvariantCulture) : 5;
        Assert.InRange(refreshCount, 5, 60);
        for (var i = 0; i < refreshCount; i++)
        {
            var clock = Stopwatch.StartNew();
            var fresh = await engine.ListAppsAsync(forceRefresh: true, includeSystem: true);
            clock.Stop();
            Assert.NotEmpty(fresh);
            Sample("refresh", i, fresh.Count, clock.Elapsed.TotalMilliseconds);
            var expected = fresh.Select(a => a.Id).ToArray();
            for (var j = 0; j < 5; j++)
            {
                clock.Restart();
                var cached = await engine.ListAppsAsync(forceRefresh: false, includeSystem: true);
                clock.Stop();
                Assert.Equal(expected, cached.Select(a => a.Id).ToArray());
                Sample("cached", i * 5 + j, cached.Count, clock.Elapsed.TotalMilliseconds);
            }
            // Keep collection separate from user-visible times and report both samples.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Sample("settled", i, fresh.Count, 0);
        }
        var query = "OU_Scan_Only_" + Guid.NewGuid().ToString("N");
        for (var i = 0; i < 3; i++)
        {
            var clock = Stopwatch.StartNew();
            var results = await engine.ScanJunkByNameAsync(query);
            clock.Stop();
            Assert.DoesNotContain(results, row => row.DefaultChecked);
            Sample("residue", i, results.Count, clock.Elapsed.TotalMilliseconds);
        }
        Assert.False(engine.IsMutationInProgress);
    }
}

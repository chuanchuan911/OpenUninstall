using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using OpenUninstall.Cli;
using OpenUninstall.Core;
using Xunit;

namespace OpenUninstall.Tests;

// These tests scope all OU_* directories to one fixture and briefly hold the engine's named mutex.
[CollectionDefinition(nameof(CliAndProcessAuditTests), DisableParallelization = true)]
public sealed class CliAndProcessAuditCollection { }

[Collection(nameof(CliAndProcessAuditTests))]
public sealed class CliAndProcessAuditTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ou-cli-" + Guid.NewGuid().ToString("N")).FullName;
    private readonly Dictionary<string, string?> _previous = new();
    private readonly StringWriter _output = new();
    private readonly CliApplication _cli;
    private static string Cmd => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    public CliAndProcessAuditTests()
    {
        _cli = new CliApplication(_output, TextWriter.Null);
        foreach (var key in new[] { "OU_DATA_ROOT", "OU_TRASH_ROOT", "OU_BACKUP_ROOT", "OU_LOGS_ROOT" })
        {
            _previous[key] = Environment.GetEnvironmentVariable(key);
            Environment.SetEnvironmentVariable(key, Path.Combine(_root, key));
        }
    }

    public void Dispose()
    {
        foreach (var (key, value) in _previous) Environment.SetEnvironmentVariable(key, value);
        _output.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private JsonElement ReadOutput()
    {
        var text = _output.ToString();
        _output.GetStringBuilder().Clear();
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    private static AppItemDto App(string id) => new()
    {
        Id = id, Name = "Audit fixture", UninstallString = "raw", QuietUninstallString = "raw quiet",
        StandardPlan = new() { Allowed = true, ModeLabel = "standard", Command = "resolved", Token = "confirmed-" + id },
        SilentPlan = new() { Allowed = true, ModeLabel = "silent", Command = "resolved /S", Token = "quiet-" + id,
            NeedsAdminHint = true, WillBackupReg = true }
    };

    private static Task<UninstallBatchResultDto> NoUninstall(string id, IReadOnlyDictionary<string, string> tokens) =>
        throw new InvalidOperationException("Unexpected uninstall");
    private static Task<CleanJunkResultDto> NoClean(IReadOnlyList<string> ids) =>
        throw new InvalidOperationException("Unexpected clean");

    [Theory]
    [InlineData("version --unknown")]
    [InlineData("uninstall --id a --apply --alow-real")]
    [InlineData("uninstall --target --apply --allow-real")]
    [InlineData("uninstall --target a --target b")]
    [InlineData("uninstall --silent --interactive --id a")]
    [InlineData("uninstall --id")]
    [InlineData("uninstall --apply --allow-real")]
    [InlineData("clean --target a --id b")]
    [InlineData("clean --target a --select *.tmp")]
    [InlineData(@"clean --target a --select C:\tmp\*")]
    [InlineData(@"clean --target a --select C:\tmp\file?")]
    [InlineData(@"clean --target a --select C:\tmp\..\other")]
    [InlineData("clean --target a --select relative")]
    [InlineData("restore --in --apply")]
    [InlineData("residue --target a --apply")]
    [InlineData("unknown")]
    public async Task InvalidArgumentsNeverStartAnEngine(string command)
    {
        Assert.Equal(2, await _cli.RunAsync([.. command.Split(' '), "--json"]));
        Assert.False(ReadOutput().GetProperty("ok").GetBoolean());
        Assert.False(Directory.Exists(CorePaths.BaseDataDir));
    }

    [Fact]
    public async Task HelpAndMissingRealPermissionAreHandledBeforeScanning()
    {
        Assert.Equal(0, await _cli.RunAsync(["--help", "--json"]));
        Assert.Contains("--id", ReadOutput().GetProperty("usage").GetString());
        Assert.Equal(3, await _cli.RunAsync(["uninstall", "--id", Guid.NewGuid().ToString("N"), "--apply", "--json"]));
        Assert.Contains("--allow-real", ReadOutput().GetProperty("error").GetString());
        Assert.False(Directory.Exists(CorePaths.BaseDataDir));
    }

    [Fact]
    public async Task SameNameNeverPicksFirst_ExactIdAndOptionalNameMustAgree()
    {
        var a = App("a");
        var b = App("b") with { Name = "AUDIT FIXTURE" };
        var byName = CliOptions.Parse(["uninstall", "--target", a.Name, "--apply", "--allow-real", "--json"]);
        Assert.Equal(3, await _cli.UninstallAsync(byName, [a, b], NoUninstall));
        Assert.Equal(2, ReadOutput().GetProperty("candidates").GetArrayLength());
        Assert.Equal(3, await _cli.UninstallAsync(byName, [b, a], NoUninstall));
        ReadOutput();
        var byId = byName with { Id = b.Id };
        Assert.Equal(3, await _cli.UninstallAsync(byId, [a, b, b], NoUninstall));
        Assert.Equal(3, await _cli.UninstallAsync(byId with { Target = "other" }, [a, b], NoUninstall));
        Assert.Equal(1, await _cli.UninstallAsync(byId with { Id = "B" }, [a, b], NoUninstall));
        Assert.Equal(3, await _cli.UninstallAsync(byName, [a, a with { Name = "elsewhere" }], NoUninstall));
        foreach (var options in new[] { byId, byId with { Target = null, Silent = false } })
        {
            var called = false;
            Assert.Equal(0, await _cli.UninstallAsync(options, [a, b], (id, tokens) =>
            {
                called = true;
                Assert.Equal("b", id);
                Assert.Single(tokens);
                Assert.Equal(options.Silent ? "quiet-b" : "confirmed-b", tokens[id]);
                return Task.FromResult(new UninstallBatchResultDto
                {
                    Ok = true, Results = [new() { AppId = id, AppName = b.Name, Ok = true }]
                });
            }));
            Assert.True(called);
        }
    }

    [Theory]
    [InlineData("--silent", "resolved /S", "silent", true)]
    [InlineData("--interactive", "resolved", "standard", false)]
    public async Task PreviewUsesTheResolvedPlanWithoutRealPermission(string mode, string command, string label, bool hint)
    {
        var options = CliOptions.Parse(["uninstall", "--id", "a", mode, "--json"]);
        Assert.Equal(0, await _cli.UninstallAsync(options, [App("a")], NoUninstall));
        var result = ReadOutput();
        Assert.True(result.GetProperty("dryRun").GetBoolean());
        Assert.Equal(command, result.GetProperty("command").GetString());
        Assert.Equal(label, result.GetProperty("modeLabel").GetString());
        Assert.Equal(hint, result.GetProperty("needsAdminHint").GetBoolean());
        Assert.Equal(hint, result.GetProperty("willBackupReg").GetBoolean());
        Assert.False(result.TryGetProperty("token", out _));
    }

    [Fact]
    public async Task CriticalRequiresExplicitInteractiveConfirmation_AndCannotOverrideADeniedPlan()
    {
        var options = CliOptions.Parse(["uninstall", "--id", "a", "--apply", "--allow-real", "--json"]);
        var critical = App("a") with { RiskLevel = "critical" };
        Assert.Equal(3, await _cli.UninstallAsync(options, [critical], NoUninstall));
        Assert.Equal(3, await _cli.UninstallAsync(options with { ForceCritical = true }, [critical], NoUninstall));
        Assert.Equal(3, await _cli.UninstallAsync(options with { Silent = false }, [critical], NoUninstall));
        Assert.Equal(3, await _cli.UninstallAsync(options, [App("a") with { IsProtected = true }], NoUninstall));
        Assert.Equal(3, await _cli.UninstallAsync(options, [App("a") with { RiskLevel = "unknown" }], NoUninstall));
        var forced = options with { ForceCritical = true, Silent = false };
        Assert.Equal(3, await _cli.UninstallAsync(forced, [critical with { IsProtected = true }], NoUninstall));
        Assert.Equal(3, await _cli.UninstallAsync(forced, [critical with { StandardPlan = new() { Reason = "denied" } }], NoUninstall));
        Assert.Equal(3, await _cli.UninstallAsync(forced, [critical with { StandardPlan = new() { Allowed = true } }], NoUninstall));
        Assert.Equal(0, await _cli.UninstallAsync(forced, [critical], (id, tokens) =>
        {
            Assert.Equal("confirmed-a", tokens[id]);
            return Task.FromResult(new UninstallBatchResultDto { Ok = true, Results = [new() { AppId = id, AppName = critical.Name, Ok = true }] });
        }));
    }

    [Fact]
    public async Task UncertainOrMissingUninstallResultsNeverReportSuccess()
    {
        var options = CliOptions.Parse(["uninstall", "--id", "a", "--apply", "--allow-real", "--json"]);
        var item = new UninstallAppResultDto { AppId = "a", AppName = "fixture", Ok = true };
        foreach (var result in new[] { item with { ExecutionUncertain = true }, item with { TimedOut = true }, item with { AppId = "b" }, null })
        {
            Assert.Equal(1, await _cli.UninstallAsync(options, [App("a")], (_, _) =>
                Task.FromResult(new UninstallBatchResultDto { Ok = true, Results = result == null ? [] : [result] })));
            var json = ReadOutput();
            Assert.False(json.GetProperty("ok").GetBoolean());
            if (result is { ExecutionUncertain: true } or { TimedOut: true })
            {
                Assert.False(json.GetProperty("result").GetProperty("ok").GetBoolean());
                Assert.Equal(-1, json.GetProperty("result").GetProperty("exitCode").GetInt32());
            }
        }
    }

    private static JunkItemDto Junk(string id, string path, string kind = "file") => new()
    {
        Id = id, Path = path, Kind = kind, KindLabel = kind, SafetyAllowed = true, Confidence = "good", ConfidenceLabel = "good"
    };

    [Fact]
    public async Task ExplicitCleanUsesOnlyTheNamedPaths_WithoutAddingDefaults()
    {
        var file = Junk("file", Path.Combine(_root, "chosen.txt"));
        var dir = Junk("dir", Path.Combine(_root, "Chosen Dir"), "dir");
        var key = Junk("key", @"HKEY_CURRENT_USER\Software\OpenUninstall\" + Guid.NewGuid().ToString("N"), "regKey");
        var other = Junk("default", Path.Combine(_root, "other.txt")) with { DefaultChecked = true };
        JunkItemDto[] junk = [file, dir, key, other, other with { Id = "blocked", Path = other.Path + ".bak", SafetyAllowed = false }];
        var options = CliOptions.Parse(["clean", "--target", "fixture", "--select", file.Path.ToUpperInvariant(),
            "--select", dir.Path, "--select", key.Path.ToLowerInvariant(), "--json"]);
        Assert.Equal(0, await _cli.CleanAsync(options, junk, NoClean));
        var preview = ReadOutput();
        Assert.Equal(3, preview.GetProperty("selectedItems").GetArrayLength());
        Assert.Equal(0, preview.GetProperty("conflicts").GetArrayLength());
        var seen = Array.Empty<string>();
        Assert.Equal(0, await _cli.CleanAsync(options with { Apply = true, AllowReal = true }, junk, ids =>
        {
            seen = ids.ToArray();
            return Task.FromResult(new CleanJunkResultDto { Ok = true, Deleted = ids.Count });
        }));
        Assert.Equal(new[] { file.Id, dir.Id, key.Id }, seen);
        ReadOutput();
        Assert.Equal(0, await _cli.CleanAsync(options with { Selections = [] }, junk, NoClean));
        Assert.Equal("default", ReadOutput().GetProperty("selectedIds")[0].GetString());
    }

    [Fact]
    public async Task AnySelectionConflictRejectsTheWholeBatch()
    {
        var good = Junk("a", Path.Combine(_root, "a"));
        var bad = Junk("b", Path.Combine(_root, "b"));
        var options = CliOptions.Parse(["clean", "--target", "fixture", "--select", good.Path, "--select", bad.Path, "--json"]);
        JunkItemDto[][] cases =
        [
            [good], [good, bad, bad with { Id = "other", Path = bad.Path.ToUpperInvariant() }],
            [good, bad with { SafetyAllowed = false }], [good, bad with { Kind = "regValue" }],
            [good, bad with { Kind = "startup" }], [good, bad with { Kind = "process" }],
            [good, bad with { Id = good.Id }], [good, bad with { Path = bad.Path + ".bak" }]
        ];
        foreach (var junk in cases)
        {
            Assert.Equal(3, await _cli.CleanAsync(options, junk, NoClean));
            Assert.True(ReadOutput().GetProperty("conflicts").GetArrayLength() > 0);
            Assert.Equal(3, await _cli.CleanAsync(options with { Apply = true, AllowReal = true }, junk, NoClean));
            Assert.False(ReadOutput().GetProperty("ok").GetBoolean());
        }
        Assert.Equal(3, await _cli.CleanAsync(options with { Selections = [good.Path, good.Path.ToUpperInvariant()] }, [good], NoClean));
    }

    [Theory]
    [InlineData("manifest.json")]
    [InlineData("fixture.regbak.json")]
    public async Task RestoreRejectsFilesOutsideTheEngineRoots(string name)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, "{}");
        // Wait for external CLI work before the single assertion. The tested CLI still uses a zero-timeout lock.
        using (var slot = BcuEngineService.TryAcquireCrossProcessMutationLock(30_000))
            Assert.NotNull(slot);
        Assert.Equal(3, await _cli.RunAsync(["restore", "--in", path, "--json"]));
        var result = ReadOutput();
        Assert.False(result.GetProperty("ok").GetBoolean());
        Assert.True(result.GetProperty("dryRun").GetBoolean());
        Assert.False(File.Exists(AuditLogService.AuditFilePath));
    }

    [Fact]
    public async Task RestoreReturnsFourWhileBusy_ThenOneOnConflict_NoDuplicateAudit()
    {
        var batch = RollbackTrashService.CreateBatchDir("fixture");
        var manifest = Path.Combine(batch, "manifest.json");
        var original = Path.Combine(_root, "existing.txt");
        var saved = Path.Combine(batch, "saved.txt");
        File.WriteAllText(saved, "saved");
        RollbackTrashService.SaveManifest(manifest, new()
        {
            TargetName = "fixture", TrashDir = batch, Items = [new() { Kind = "file", OriginalPath = original, SavedPath = saved }]
        });
        string[] args = ["restore", "--in", manifest, "--allow-real", "--json"];
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            using var guard = BcuEngineService.TryAcquireCrossProcessMutationLock(30_000);
            ready.SetResult(guard != null);
            if (guard == null) return;
            release.Wait(TimeSpan.FromSeconds(15));
        }) { IsBackground = true };
        holder.Start();
        try
        {
            Assert.True(await ready.Task.WaitAsync(TimeSpan.FromSeconds(35)), "Another process held the mutation lock during fixture setup");
            Assert.Equal(4, await _cli.RunAsync(args));
            var result = ReadOutput();
            Assert.True(result.GetProperty("busy").GetBoolean());
            Assert.Contains("另一个 OpenUninstall", result.GetProperty("error").GetString());
        }
        finally
        {
            release.Set();
            Assert.True(holder.Join(TimeSpan.FromSeconds(5)));
        }

        Assert.Equal(0, await _cli.RunAsync(args));
        Assert.True(ReadOutput().GetProperty("dryRun").GetBoolean());
        Assert.False(File.Exists(original));
        Assert.Single(AuditLogService.ReadRecentAuditLines());
        File.WriteAllText(original, "existing");
        Assert.Equal(1, await _cli.RunAsync(args));
        Assert.False(ReadOutput().GetProperty("ok").GetBoolean());
        Assert.Equal("existing", File.ReadAllText(original));
        Assert.Equal("saved", File.ReadAllText(saved));
        Assert.Equal(2, AuditLogService.ReadRecentAuditLines().Count);
    }

    [Fact]
    public void InvalidArgumentsPreCancellationAndExpiredDeadlineNeverLaunch()
    {
        var marker = Path.Combine(_root, "marker");
        var args = $"/d /c echo test>\"{marker}\"";
        var expired = JobProcessRunner.RunAndWaitTree(Cmd, args, TimeSpan.Zero, false);
        Assert.False(expired.Launched);
        Assert.True(expired.TimedOut);
        Assert.False(expired.Completed);
        var cancelled = JobProcessRunner.RunAndWaitTree(Cmd, args, TimeSpan.FromSeconds(5), false, new CancellationToken(true));
        Assert.False(cancelled.Launched);
        Assert.True(cancelled.Cancelled);
        Assert.False(cancelled.TimedOut);
        var invalid = JobProcessRunner.RunAndWaitTree(Cmd, args + "\0ignored", TimeSpan.FromSeconds(5), false);
        Assert.False(invalid.Launched);
        Assert.Equal(87, invalid.LastWin32Error);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void NormalExitAndLaunchFailureAreDistinct()
    {
        var done = JobProcessRunner.RunAndWaitTree(Cmd, "/d /c exit 7", TimeSpan.FromSeconds(5), false);
        Assert.True(done.Launched);
        Assert.True(done.Completed);
        Assert.False(done.Cancelled);
        Assert.False(done.TimedOut);
        Assert.Equal(7, done.ExitCode);
        var missing = JobProcessRunner.RunAndWaitTree(Path.Combine(_root, "missing.exe"), "", TimeSpan.FromSeconds(5), false);
        Assert.False(missing.Launched);
        Assert.False(missing.Completed);
        Assert.NotEqual(0, missing.LastWin32Error);
        Assert.Equal(-1, missing.ExitCode);
    }

    [Fact]
    public void ApprovedAbsoluteExecutableIsNotExpandedAgain()
    {
        var variable = "OU_CLI_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "cmd");
        try
        {
            var literal = Path.Combine(Environment.SystemDirectory, "%" + variable + "%.exe");
            var result = JobProcessRunner.RunAndWaitTree(literal, "/d /c exit 7", TimeSpan.FromSeconds(3), false);
            Assert.False(result.Launched);
            Assert.False(result.Completed);
            Assert.NotEqual(0, result.LastWin32Error);
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }

    [Fact]
    public async Task CancellingAnActiveWaitDoesNotKillTheProcess()
    {
        var start = Path.Combine(_root, "started");
        var end = Path.Combine(_root, "finished");
        using var cancel = new CancellationTokenSource();
        var wait = Task.Run(() => JobProcessRunner.RunAndWaitTree(Cmd,
            $"/d /c echo start>\"{start}\" & ping.exe -n 3 127.0.0.1 >nul & echo end>\"{end}\"",
            TimeSpan.FromSeconds(12), false, cancel.Token));
        Assert.True(SpinWait.SpinUntil(() => File.Exists(start), TimeSpan.FromSeconds(6)));
        cancel.Cancel();
        var result = await wait;
        Assert.True(result.Launched);
        Assert.True(result.Cancelled);
        Assert.False(result.Completed);
        Assert.False(result.TimedOut);
        Assert.Equal(-1, result.ExitCode);
        Assert.True(SpinWait.SpinUntil(() => File.Exists(end), TimeSpan.FromSeconds(6)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LiveChildNeverReturnsParentsSuccessfulExitCode(bool noJob)
    {
        var args = $"/d /c start \"\" /b \"{Path.Combine(Environment.SystemDirectory, "ping.exe")}\" -n 3 127.0.0.1 >nul";
        var timeout = TimeSpan.FromMilliseconds(500);
        JobProcessRunner.RunResult result;
        if (noJob)
        {
            var floor = DateTime.UtcNow.ToFileTimeUtc();
            using var parent = Process.Start(new ProcessStartInfo(Cmd, args) { UseShellExecute = false, CreateNoWindow = true })!;
            result = JobProcessRunner.WaitForTree(parent.Handle, parent.Id, IntPtr.Zero, floor, Stopwatch.StartNew(), timeout, default);
        }
        else result = JobProcessRunner.RunAndWaitTree(Cmd, args, timeout, allowElevation: false);
        Assert.True(result.Launched);
        Assert.False(result.Completed);
        Assert.True(result.TimedOut);
        Assert.False(result.Cancelled);
        Assert.Equal(-1, result.ExitCode);
    }

    [Fact]
    public void CompletedTreePreservesTheActualParentExitCode()
    {
        var ping = Path.Combine(Environment.SystemDirectory, "ping.exe");
        var clock = Stopwatch.StartNew();
        var result = JobProcessRunner.RunAndWaitTree(Cmd,
            $"/d /c start \"\" /b \"{ping}\" -n 2 127.0.0.1 >nul & exit /b 7", TimeSpan.FromSeconds(8), false);
        Assert.True(result.Completed);
        Assert.Equal(7, result.ExitCode);
        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(500), "Returned while the child was still running");
    }

    [Fact]
    public void AuditDropsSensitiveFieldsIncludingNestedDataAndCrashPaths()
    {
        var secret = "fake_secret_" + Guid.NewGuid().ToString("N");
        AuditLogService.WriteAudit("uninstall", new
        {
            appId = "0123456789abcdef", appName = secret, kind = "Nsis", ok = false, exitCode = 5, timedOut = true,
            command = "--password=" + secret, token = secret, backupPath = _root, error = secret,
            errors = new[] { secret }, restored = new { secret }, plan = new { arguments = secret }
        });
        AuditLogService.WriteAudit("restore", new { kind = "batch", filePath = _root, ok = true, restored = 2 });
        Assert.Empty(AuditLogService.ReadRecentAuditLines(0));
        var lines = AuditLogService.ReadRecentAuditLines();
        Assert.Equal(2, lines.Count);
        Assert.Equal(lines[1], Assert.Single(AuditLogService.ReadRecentAuditLines(1)));
        foreach (var line in lines)
        {
            Assert.DoesNotContain(secret, line);
            Assert.DoesNotContain(Path.GetFileName(_root), line);
        }
        var data = JsonSerializer.Deserialize<JsonElement>(lines[0]).GetProperty("data");
        Assert.Equal("Nsis", data.GetProperty("kind").GetString());
        Assert.False(data.GetProperty("ok").GetBoolean());
        Assert.True(data.GetProperty("timedOut").GetBoolean());
        Assert.Equal(5, data.GetProperty("exitCode").GetInt32());
        Assert.False(data.TryGetProperty("command", out _));
        Assert.False(data.TryGetProperty("restored", out _));
        try { throw new InvalidOperationException(_root + "\n--token=" + secret); }
        catch (InvalidOperationException ex) { AuditLogService.WriteCrash("Fixture", ex); }
        var crash = File.ReadAllText(AuditLogService.CrashFilePath);
        Assert.Contains("InvalidOperationException", crash);
        Assert.DoesNotContain(Path.GetFileName(_root), crash);
        Assert.DoesNotContain(secret, crash);
        Assert.DoesNotContain("CliAndProcessAuditTests.cs:", crash);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string newName, string existingName, IntPtr securityAttributes);

    [Fact]
    public void LogsNeverReadOrAppendToAHardLinkedFixture()
    {
        Directory.CreateDirectory(CorePaths.LogsDir);
        var other = Path.Combine(_root, "other.txt");
        File.WriteAllText(other, "fixture only");
        Assert.True(CreateHardLinkW(AuditLogService.AuditFilePath, other, IntPtr.Zero));
        Assert.True(CreateHardLinkW(AuditLogService.CrashFilePath, other, IntPtr.Zero));
        AuditLogService.WriteAudit("uninstall", new { ok = true });
        AuditLogService.WriteCrash("Fixture", new InvalidOperationException("simulated crash"));
        Assert.Empty(AuditLogService.ReadRecentAuditLines());
        Assert.Equal("fixture only", File.ReadAllText(other));
    }
}

using System.Reflection;
using OpenUninstall.Core;
using Xunit;

namespace OpenUninstall.Tests;

// The engine uses process-wide Windows paths and mutexes. Isolate this collection
// from tests that temporarily change OU_* environment variables.
[CollectionDefinition(nameof(RecoveryAuditTests), DisableParallelization = true)]
public class RecoveryAuditCollection { }

[Collection(nameof(RecoveryAuditTests))]
public class RecoveryAuditTests : IDisposable
{
    private readonly string _root = Path.Combine(SafetyGate.SandboxDir, "journal-" + Guid.NewGuid().ToString("N"));
    private readonly string? _prevTrash = Environment.GetEnvironmentVariable("OU_TRASH_ROOT");
    private readonly string? _prevLogs = Environment.GetEnvironmentVariable("OU_LOGS_ROOT");
    private string Trash => Path.Combine(_root, "batches");

    public RecoveryAuditTests()
    {
        Directory.CreateDirectory(_root);
        Environment.SetEnvironmentVariable("OU_TRASH_ROOT", Trash);
        Environment.SetEnvironmentVariable("OU_LOGS_ROOT", Path.Combine(_root, "logs"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("OU_TRASH_ROOT", _prevTrash);
        Environment.SetEnvironmentVariable("OU_LOGS_ROOT", _prevLogs);
        Assert.True(RollbackTrashService.RemoveDirectorySafe(_root));
    }

    [Fact]
    public void SharedRoots_ProtectChildrenAndFilesWithoutMatchingSiblings()
    {
        var root = Path.Combine(_root, "App");
        var installed = new[] { (root, "App") };
        Assert.True(BcuEngineService.IsSharedOrAncestorOfInstalledApp(Path.Combine(root, "config"), installed, out _));
        Assert.True(BcuEngineService.IsSharedOrAncestorOfInstalledApp(Path.Combine(root, "app.exe"), installed, out _));
        Assert.False(BcuEngineService.IsSharedOrAncestorOfInstalledApp(root + "2", installed, out _));
    }

    [Fact]
    public async Task InterruptionBetweenItems_AlreadyMovedFileHasDurableRecoveryRecord()
    {
        var engine = new BcuEngineService();
        var cache = (Dictionary<string, JunkItemDto>)typeof(BcuEngineService)
            .GetField("_junkDtoById", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(engine)!;
        var name = "AuditSample" + Guid.NewGuid().ToString("N");
        foreach (var id in new[] { "a", "b" })
        {
            var path = Path.Combine(_root, id + ".txt");
            File.WriteAllText(path, "owned-" + id);
            cache.Add(id, new JunkItemDto
            {
                Id = id, AppName = name, Kind = "file", KindLabel = "文件", Path = path,
                Confidence = "good", ConfidenceLabel = "高", SafetyAllowed = true,
                Observation = Fingerprint.Tree(path, false)
            });
        }

        await Assert.ThrowsAsync<OperationCanceledException>(() => engine.CleanJunkAsync(
            new[] { "a", "b" }, name, allowReal: false, onProgress: e =>
            {
                if (e.Stage == "cleaning" && e.Current == 1) throw new OperationCanceledException("simulated interruption");
            }));
        Assert.False(File.Exists(Path.Combine(_root, "a.txt")));
        Assert.Equal("owned-b", File.ReadAllText(Path.Combine(_root, "b.txt")));
        var manifestPath = Assert.Single(Directory.EnumerateFiles(Trash, "manifest.json", SearchOption.AllDirectories));
        var manifest = RollbackTrashService.ReadManifest(manifestPath);
        var item = Assert.Single(manifest!.Items);
        Assert.Equal("owned-a", File.ReadAllText(item.SavedPath));
        var restarted = new BcuEngineService();
        Assert.True((await restarted.RestoreRecoveryAsync(manifestPath, "batch", true, false)).Ok);
        Assert.Equal("owned-a", File.ReadAllText(Path.Combine(_root, "a.txt")));
    }

    [Fact]
    public void OccupiedDestination_NeverDeletesSomeoneElsesBackup()
    {
        var source = Path.Combine(_root, "a.dat");
        Directory.CreateDirectory(Trash);
        var prior = Path.Combine(Trash, "1_a.dat");
        File.WriteAllText(source, "new");
        File.WriteAllText(prior, "prior");
        Assert.False(RollbackTrashService.MovePathToTrash(source, Trash, 1, out _, out _, false));
        Assert.Equal("prior", File.ReadAllText(prior));
        Assert.Equal("new", File.ReadAllText(source));
    }

    [Fact]
    public void LeafJunction_CannotBeReportedAsMovedWithoutRecoverablePayload()
    {
        var source = Path.Combine(_root, "junction");
        var target = Directory.CreateDirectory(Path.Combine(_root, "destination")).FullName;
        Directory.CreateDirectory(Trash);
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/d /c mklink /J \"{source}\" \"{target}\"")
            { UseShellExecute = false, CreateNoWindow = true })!;
        Assert.True(p.WaitForExit(10000));
        Assert.Equal(0, p.ExitCode);
        File.WriteAllText(Path.Combine(target, "outside"), "unchanged");
        Assert.False(RollbackTrashService.MovePathToTrash(source, Trash, 1, out _, out _, false));
        Assert.True(Directory.Exists(source));
        Assert.Equal("unchanged", File.ReadAllText(Path.Combine(target, "outside")));
    }
}

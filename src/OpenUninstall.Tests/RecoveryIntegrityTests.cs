using System.Text.Json.Nodes;
using Microsoft.Win32;
using OpenUninstall.Core;
using Xunit;

namespace OpenUninstall.Tests;

[Collection(nameof(RecoveryAuditTests))]
public sealed class RecoveryIntegrityTests : IDisposable
{
    private readonly string _id = "Integrity_" + Guid.NewGuid().ToString("N");
    private readonly string? _oldTrash = Environment.GetEnvironmentVariable("OU_TRASH_ROOT");
    private string Root => Path.Combine(SafetyGate.SandboxDir, _id);
    private string Key => SafetyGate.SandboxRegRoot + "\\" + _id;

    public RecoveryIntegrityTests()
    {
        Directory.CreateDirectory(Root);
        Environment.SetEnvironmentVariable("OU_TRASH_ROOT", Path.Combine(Root, "trash"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("OU_TRASH_ROOT", _oldTrash);
        Registry.CurrentUser.DeleteSubKeyTree(@"Software\OpenUninstall\" + _id, false);
        Assert.True(RollbackTrashService.RemoveDirectorySafe(Root));
    }

    [Fact]
    public void FailedPrepublicationLeavesOriginalUntouched()
    {
        var journal = new RecoveryJournal(_id);
        Directory.CreateDirectory(journal.ManifestPath);
        var file = Path.Combine(Root, "sample.dat");
        File.WriteAllText(file, "sentinel");
        Assert.ThrowsAny<IOException>(() => journal.Move(file, 1, false, false, out _));
        Assert.Equal("sentinel", File.ReadAllText(file));
        Assert.False(journal.HasItems);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReadablePayloadWithChangedBytesCannotBeRestored(bool directory)
    {
        var journal = new RecoveryJournal(_id);
        var path = Path.Combine(Root, "item");
        if (directory) Directory.CreateDirectory(path);
        File.WriteAllText(directory ? Path.Combine(path, "sample.dat") : path, "before");
        Assert.True(journal.Move(path, 1, directory, false, out _));
        journal.Finish();
        var item = Assert.Single(RollbackTrashService.ReadManifest(journal.ManifestPath)!.Items);
        var data = directory ? Path.Combine(item.SavedPath, "sample.dat") : item.SavedPath;
        var time = File.GetLastWriteTimeUtc(data);
        File.WriteAllText(data, "broken");
        File.SetLastWriteTimeUtc(data, time);
        foreach (var apply in new[] { false, true })
        {
            var result = RollbackTrashService.RestoreBatch(journal.ManifestPath, apply, false);
            Assert.False(result.Ok);
            Assert.Equal(0, result.Restored);
            Assert.False(Path.Exists(path));
            Assert.Equal("broken", File.ReadAllText(data));
        }
    }

    [Fact]
    public void RegistryBackupWithChangedReadableValueIsRejected()
    {
        using (var key = RegBackupService.CreateKey(Key)!) key.SetValue("key", "before");
        var file = Path.Combine(Root, "keys.regbak.json");
        Assert.True(RegBackupService.BackupKey(Key, file).Ok);
        Assert.True(RegBackupService.DeleteBackedUpKey(Key, file, false));
        var doc = JsonNode.Parse(File.ReadAllText(file))!;
        doc["keys"]![0]!["values"]![0]!["stringValue"] = "broken";
        File.WriteAllText(file, doc.ToJsonString());
        Assert.False(RegBackupService.RestoreBackup(file, false, false).Ok);
        Assert.False(RegBackupService.RestoreBackup(file, true, false).Ok);
        Assert.False(RegBackupService.KeyExists(Key));
    }

    [Fact]
    public void BatchValueCorruptionDoesNotCreateAReplacement()
    {
        using (var key = RegBackupService.CreateKey(Key)!) key.SetValue("key", "before");
        var journal = new RecoveryJournal(_id);
        Assert.True(journal.RemoveValue(Key, "key", false));
        journal.Finish();
        var doc = JsonNode.Parse(File.ReadAllText(journal.ManifestPath))!;
        doc["items"]![0]!["savedRegValue"]!["stringValue"] = "broken";
        File.WriteAllText(journal.ManifestPath, doc.ToJsonString());
        Assert.False(RollbackTrashService.RestoreBatch(journal.ManifestPath, false, false).Ok);
        Assert.False(RollbackTrashService.RestoreBatch(journal.ManifestPath, true, false).Ok);
        using var current = RegBackupService.OpenKey(Key, false);
        Assert.Null(current!.GetValue("key"));
    }

    [Fact]
    public void ConflictFollowedByResumeAndRetryNeverOverwritesEarlierResults()
    {
        var journal = new RecoveryJournal(_id);
        var first = Path.Combine(Root, "one.txt");
        var second = Path.Combine(Root, "two.txt");
        File.WriteAllText(first, "old1");
        File.WriteAllText(second, "old2");
        Assert.True(journal.Move(first, 1, false, false, out _));
        Assert.True(journal.Move(second, 2, false, false, out _));
        journal.Finish();
        File.WriteAllText(second, "new2");
        var result = RollbackTrashService.RestoreBatch(journal.ManifestPath, true, false);
        Assert.False(result.Ok);
        Assert.Equal(1, result.Restored);
        Assert.Equal("old1", File.ReadAllText(first));
        Assert.Equal("new2", File.ReadAllText(second));
        File.WriteAllText(first, "new1");
        File.Move(second, second + ".prior");
        Assert.Equal(1, RollbackTrashService.RestoreBatch(journal.ManifestPath, true, false).Restored);
        var repeat = RollbackTrashService.RestoreBatch(journal.ManifestPath, true, false);
        Assert.True(repeat.Ok);
        Assert.Equal(0, repeat.Restored);
        Assert.Equal("new1", File.ReadAllText(first));
        Assert.Equal("old2", File.ReadAllText(second));
        Assert.Equal("new2", File.ReadAllText(second + ".prior"));
    }
}

using OpenUninstall.Core;
using Xunit;
using Xunit.Abstractions;

namespace OpenUninstall.Tests;

[Collection(nameof(RecoveryAuditTests))]
public sealed class TransferAuditTests : IDisposable
{
    private readonly string _sourceRoot;
    private readonly string _other;
    private readonly bool _cross;

    public TransferAuditTests(ITestOutputHelper log)
    {
        var name = "ou-transfer-tests-" + Guid.NewGuid().ToString("N");
        _sourceRoot = Directory.CreateDirectory(Path.Combine(SafetyGate.SandboxDir, name)).FullName;
        var localTemp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp");
        var root = new[] { localTemp, AppContext.BaseDirectory }
            .FirstOrDefault(p => !string.Equals(Path.GetPathRoot(p), Path.GetPathRoot(_sourceRoot), StringComparison.OrdinalIgnoreCase));
        _cross = root != null;
        _other = Directory.CreateDirectory(Path.Combine(root ?? _sourceRoot, name)).FullName;
        log.WriteLine($"Source={Path.GetPathRoot(_sourceRoot)}, destination={Path.GetPathRoot(_other)}, physicalCrossVolume={_cross}");
    }

    public void Dispose()
    {
        Assert.True(RollbackTrashService.RemoveDirectorySafe(_other));
        Assert.True(RollbackTrashService.RemoveDirectorySafe(_sourceRoot));
    }

    private bool Transfer(string source, string dest, bool dir, out string saved, Action<string, string>? checkpoint = null)
        => _cross ? RollbackTrashService.Transfer(source, dest, dir, out saved, checkpoint)
                  : RollbackTrashService.TransferByCopy(source, dest, dir, out saved, checkpoint);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreparedContentChangesBeforeRenameMustStayAtTheSource(bool directory)
    {
        var batch = Directory.CreateDirectory(Path.Combine(_sourceRoot, "batch")).FullName;
        var source = Path.Combine(_sourceRoot, "item");
        var file = directory ? Path.Combine(Directory.CreateDirectory(source).FullName, "child") : source;
        File.WriteAllText(file, "first");
        var prepared = Fingerprint.Tree(source, directory);
        File.WriteAllText(file, "later");
        Assert.NotEqual(prepared, Fingerprint.Tree(source, directory));
        Assert.False(RollbackTrashService.MoveChecked(source, batch, 1, out var saved, out _, false, directory, prepared));
        Assert.Empty(saved);
        Assert.Equal("later", File.ReadAllText(file));
        Assert.Empty(Directory.GetFileSystemEntries(batch));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MatchingCopiesOfNewBytesAreNotThePreparedPayload(bool directory)
    {
        var source = Path.Combine(_sourceRoot, "item");
        var file = directory ? Path.Combine(Directory.CreateDirectory(source).FullName, "child") : source;
        var target = Path.Combine(_other, "destination");
        File.WriteAllText(file, "first");
        var prepared = Fingerprint.Tree(source, directory);
        var stamp = File.GetLastWriteTimeUtc(file);
        var reached = false;
        void ChangeBoth(string original, string staged)
        {
            reached = true;
            foreach (var root in new[] { original, staged })
            {
                var leaf = directory ? Path.Combine(root, "child") : root;
                File.WriteAllText(leaf, "later");
                File.SetLastWriteTimeUtc(leaf, stamp);
            }
            Assert.NotEqual(prepared, Fingerprint.Tree(original, directory));
            Assert.Equal(Fingerprint.Tree(original, directory), Fingerprint.Tree(staged, directory));
        }
        Assert.False(Transfer(source, target, directory, out var saved, ChangeBoth));
        Assert.True(reached);
        Assert.Empty(saved);
        Assert.False(Path.Exists(target));
        Assert.Equal("later", File.ReadAllText(file));
        Assert.Empty(Directory.GetFileSystemEntries(_other));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RoundTrip_OnlyPublishesCompleteData(bool directory)
    {
        var source = Path.Combine(_sourceRoot, "样本");
        var dest = Path.Combine(_other, "copy");
        var leaf = directory ? Path.Combine(Directory.CreateDirectory(Path.Combine(source, "深层")).FullName, "data.bin") : source;
        var bytes = new byte[131071];
        new Random(91).NextBytes(bytes);
        File.WriteAllBytes(leaf, bytes);
        var checkpoint = false;
        Assert.True(Transfer(source, dest, directory, out var saved, (_, _) => checkpoint = true));
        Assert.True(checkpoint);
        Assert.False(Path.Exists(source));
        Assert.Equal(dest, saved);
        Assert.Equal(bytes, File.ReadAllBytes(directory ? Path.Combine(saved, "深层", "data.bin") : saved));
        Assert.True(Transfer(dest, source, directory, out _));
        Assert.Equal(bytes, File.ReadAllBytes(leaf));
        Assert.Empty(Directory.GetFileSystemEntries(_other));
    }

    [Theory]
    [InlineData("copyFailed")]
    [InlineData("targetAppeared")]
    [InlineData("sourceChanged")]
    [InlineData("newFile")]
    [InlineData("wrongBytes")]
    public void InterruptedOrStaleCopy_NeverRemovesOriginalOrForeignTarget(string fault)
    {
        var source = Directory.CreateDirectory(Path.Combine(_sourceRoot, "original")).FullName;
        var file = Path.Combine(source, "payload");
        var target = Path.Combine(_other, "incoming");
        File.WriteAllText(file, "old");
        var reached = false;
        Assert.False(Transfer(source, target, true, out var published, (_, stage) =>
        {
            reached = true;
            switch (fault)
            {
                case "copyFailed": throw new IOException("simulated disk full", unchecked((int)0x80070070));
                case "targetAppeared":
                    Directory.CreateDirectory(target);
                    File.WriteAllText(Path.Combine(target, "new.txt"), "unrelated");
                    break;
                case "sourceChanged": File.WriteAllText(file, "new"); break;
                case "newFile": File.WriteAllText(Path.Combine(source, "other"), "not backed up"); break;
                case "wrongBytes": File.WriteAllText(Path.Combine(stage, "payload"), "bad"); break;
            }
        }));
        Assert.True(reached);
        Assert.Empty(published);
        Assert.Equal(fault == "sourceChanged" ? "new" : "old", File.ReadAllText(file));
        if (fault == "newFile") Assert.Equal("not backed up", File.ReadAllText(Path.Combine(source, "other")));
        if (fault == "targetAppeared") Assert.Equal("unrelated", File.ReadAllText(Path.Combine(target, "new.txt")));
        else Assert.False(Path.Exists(target));
        Assert.Empty(Directory.GetFileSystemEntries(_other, ".ou-transfer-*"));
    }

    [Fact]
    public void LockedFile_LeavesSiblingsAndContentsUntouched()
    {
        var source = Directory.CreateDirectory(Path.Combine(_sourceRoot, "app")).FullName;
        var target = Path.Combine(_other, "save");
        var locked = Path.Combine(source, "locked");
        var sibling = Path.Combine(source, "another");
        File.WriteAllText(locked, "locked");
        File.WriteAllText(sibling, "intact");
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.False(Transfer(source, target, true, out _));
        Assert.Equal("intact", File.ReadAllText(sibling));
        Assert.Equal("locked", File.ReadAllText(locked));
        Assert.False(Path.Exists(target));
    }
}

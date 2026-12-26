using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using OpenUninstall.Core;
using Xunit;
using static OpenUninstall.Core.RollbackTrashService;

namespace OpenUninstall.Tests;

[Collection(nameof(RecoveryAuditTests))]
public sealed class RecoveryRecheckTests : IDisposable
{
    private readonly string _id = "RecoveryRecheck_" + Guid.NewGuid().ToString("N");
    private readonly string? _oldTrash = Environment.GetEnvironmentVariable("OU_TRASH_ROOT");
    private readonly string _root;
    private readonly string _other;
    private readonly bool _crossVolume;

    public RecoveryRecheckTests()
    {
        _root = Directory.CreateDirectory(Path.Combine(SafetyGate.SandboxDir, _id)).FullName;
        var temp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp");
        _crossVolume = !string.Equals(Path.GetPathRoot(temp), Path.GetPathRoot(_root), StringComparison.OrdinalIgnoreCase);
        _other = Directory.CreateDirectory(Path.Combine(_crossVolume ? temp : _root, _id)).FullName;
        Environment.SetEnvironmentVariable("OU_TRASH_ROOT", Path.Combine(_root, "trash"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("OU_TRASH_ROOT", _oldTrash);
        var cleaned = RemoveDirectorySafe(_other);
        Assert.True(RemoveDirectorySafe(_root));
        Assert.True(cleaned);
    }

    private string Source => Path.Combine(_root, "sample");
    private string Destination => Path.Combine(_other, "published");

    // Exercise real volume boundaries when TEMP is on another volume. On single-volume
    // machines the same copy/verify/delete path is available directly.
    private bool Copy(bool directory, out string published, Action<string, string>? checkpoint = null) =>
        _crossVolume
            ? Transfer(Source, Destination, directory, out published, checkpoint)
            : TransferByCopy(Source, Destination, directory, out published, checkpoint);

    [Theory]
    [InlineData("file")]
    [InlineData("directory")]
    [InlineData("nested-directory")]
    [InlineData("nested-file")]
    public void CopyRefusesNamedStreamsBeforeRemovingAnySource(string location)
    {
        var directory = location != "file";
        var folder = directory ? Directory.CreateDirectory(Path.Combine(Source, "child")).FullName : Source;
        var leaf = directory ? Path.Combine(folder, "item") : Source;
        File.WriteAllText(leaf, "default");
        var stream = (location switch
        {
            "directory" => Source,
            "nested-directory" => folder,
            _ => leaf
        }) + ":notes";
        File.WriteAllText(stream, "notes");
        Assert.False(Copy(directory, out var published));
        Assert.Empty(published);
        Assert.Equal("default", File.ReadAllText(leaf));
        Assert.Equal("notes", File.ReadAllText(stream));
        Assert.Empty(Directory.GetFileSystemEntries(_other));
    }

    [Fact]
    public void NamedStreamAddedDuringCopyRetainsItsNewContent()
    {
        File.WriteAllText(Source, "default");
        Assert.False(Copy(false, out var published, (source, _) => File.WriteAllText(source + ":notes", "new")));
        Assert.Empty(published);
        Assert.Equal("default", File.ReadAllText(Source));
        Assert.Equal("new", File.ReadAllText(Source + ":notes"));
        Assert.Empty(Directory.GetFileSystemEntries(_other));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SameVolumeRenamePreservesNamedStreams(bool directory)
    {
        var leaf = directory ? Path.Combine(Directory.CreateDirectory(Source).FullName, "item") : Source;
        File.WriteAllText(leaf, "default");
        File.WriteAllText(Source + ":notes", "notes");
        var journal = new RecoveryJournal(_id);
        Assert.True(journal.Move(Source, 1, directory, false, out _));
        journal.Finish();
        Assert.False(Path.Exists(Source));
        Assert.True(RestoreBatch(journal.ManifestPath, true, false).Ok);
        Assert.Equal("default", File.ReadAllText(leaf));
        Assert.Equal("notes", File.ReadAllText(Source + ":notes"));
    }

    [Fact]
    public void ReadOnlyFileDoesNotLeaveAnUntrackedStagingCopy()
    {
        File.WriteAllText(Source, "original");
        File.SetAttributes(Source, FileAttributes.ReadOnly);
        Assert.False(Copy(false, out var published));
        Assert.Empty(published);
        Assert.Equal("original", File.ReadAllText(Source));
        Assert.True(File.GetAttributes(Source).HasFlag(FileAttributes.ReadOnly));
        Assert.Empty(Directory.GetFileSystemEntries(_other));
    }

    [Theory]
    [InlineData(FileAttributes.Normal)]
    [InlineData(FileAttributes.Hidden | FileAttributes.System)]
    public void PublishingAFileWithArchiveClearedPreservesItsAttributes(FileAttributes attributes)
    {
        File.WriteAllText(Source, "original");
        File.SetAttributes(Source, attributes);
        var stamp = new DateTime(2020, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Source, stamp);
        Assert.Equal(attributes, File.GetAttributes(Source));
        Assert.True(Copy(false, out var published));
        Assert.Equal(Destination, published);
        Assert.False(File.Exists(Source));
        Assert.Equal(attributes, File.GetAttributes(published));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(published));
        Assert.Equal("original", File.ReadAllText(published));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint attributes,
        uint creation, uint flags, nint template);

    [Fact]
    public void OccupiedSubdirectoryDoesNotStrandChildrenInACopy()
    {
        var child = Directory.CreateDirectory(Path.Combine(Source, "child")).FullName;
        var leaf = Path.Combine(child, "item");
        var sibling = Path.Combine(Source, "sibling");
        File.WriteAllText(leaf, "inside");
        File.WriteAllText(sibling, "outside");
        // Hold the subdirectory open for listing and deny delete sharing. Files are unlocked.
        using (var handle = CreateFileW(child, 1, 3, 0, 3, 0x02000000, 0))
        {
            Assert.False(handle.IsInvalid);
            Assert.False(Copy(true, out _));
        }
        Assert.Equal("inside", File.ReadAllText(leaf));
        Assert.Equal("outside", File.ReadAllText(sibling));
    }

    [Fact]
    public void CopyPreservesSpecialDirectoryMetadataOrKeepsTheOriginal()
    {
        var child = Directory.CreateDirectory(Path.Combine(Source, "child")).FullName;
        File.WriteAllText(Path.Combine(child, "item"), "inside");
        var stamp = new DateTime(2020, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetAttributes(child, FileAttributes.Hidden | FileAttributes.System);
        File.SetAttributes(Source, FileAttributes.Hidden);
        Directory.SetLastWriteTimeUtc(child, stamp);
        Directory.SetLastWriteTimeUtc(Source, stamp);
        var moved = Copy(true, out var published);
        var root = moved ? published : Source;
        var sub = Path.Combine(root, "child");
        Assert.True(File.GetAttributes(root).HasFlag(FileAttributes.Hidden));
        Assert.True(File.GetAttributes(sub).HasFlag(FileAttributes.Hidden | FileAttributes.System));
        Assert.Equal(stamp, Directory.GetLastWriteTimeUtc(root));
        Assert.Equal(stamp, Directory.GetLastWriteTimeUtc(sub));
        Assert.Equal("inside", File.ReadAllText(Path.Combine(sub, "item")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TruncatingBatchOrPayloadNamesKeepsTheManifestPathUsable(bool longBatchName)
    {
        var boundary = new string('a', 59) + "\U0001F34A.bin";
        var file = longBatchName ? Source : Path.Combine(_root, boundary);
        File.WriteAllText(file, "original");
        var journal = new RecoveryJournal(longBatchName ? boundary : _id);
        Assert.True(journal.Move(file, 1, false, false, out _));
        journal.Finish();
        var item = Assert.Single(ReadManifest(journal.ManifestPath)!.Items);
        Assert.True(File.Exists(item.SavedPath));
        Assert.True(RestoreBatch(journal.ManifestPath, true, false).Ok);
        Assert.Equal("original", File.ReadAllText(file));
    }

    [Fact]
    public void ReadLockedManifestPreventsTransferUntilTheRestoreCanBeRecorded()
    {
        File.WriteAllText(Source, "original");
        var journal = new RecoveryJournal(_id);
        Assert.True(journal.Move(Source, 1, false, false, out _));
        journal.Finish();
        var item = Assert.Single(ReadManifest(journal.ManifestPath)!.Items);
        using (File.OpenRead(journal.ManifestPath))
        {
            var result = RestoreBatch(journal.ManifestPath, true, false);
            Assert.False(result.Ok);
            Assert.Equal(0, result.Restored);
            Assert.False(Path.Exists(Source));
            Assert.Equal("original", File.ReadAllText(item.SavedPath));
        }
        var retry = RestoreBatch(journal.ManifestPath, true, false);
        Assert.True(retry.Ok, retry.Error);
        Assert.Equal(1, retry.Restored);
        Assert.Equal("original", File.ReadAllText(Source));
        Assert.Equal("restored", Assert.Single(ReadManifest(journal.ManifestPath)!.Items).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedRestoreOnlyAcknowledgesAMatchingPublishedFile(bool changed)
    {
        File.WriteAllText(Source, "original");
        var journal = new RecoveryJournal(_id);
        Assert.True(journal.Move(Source, 1, false, false, out _));
        journal.Finish();
        var manifest = ReadManifest(journal.ManifestPath)!;
        var item = Assert.Single(manifest.Items);
        item.State = "restoring";
        SaveManifest(journal.ManifestPath, manifest);
        // Simulate the rename completing just before interruption of the final state write.
        File.Move(item.SavedPath, Source);
        if (changed) File.WriteAllText(Source, "modified");

        var before = File.ReadAllBytes(journal.ManifestPath);
        var preview = RestoreBatch(journal.ManifestPath, false, false);
        Assert.Equal(!changed, preview.Ok);
        Assert.Equal(before, File.ReadAllBytes(journal.ManifestPath));
        var retry = RestoreBatch(journal.ManifestPath, true, false);
        Assert.Equal(!changed, retry.Ok);
        Assert.Equal(changed ? "modified" : "original", File.ReadAllText(Source));
        var recorded = Assert.Single(ReadManifest(journal.ManifestPath)!.Items);
        if (changed)
        {
            Assert.NotEqual("restored", recorded.State);
            Assert.Equal(0, retry.Restored);
        }
        else
        {
            Assert.Equal("restored", recorded.State);
            Assert.Equal(0, RestoreBatch(journal.ManifestPath, true, false).Restored);
        }
    }

    [Fact]
    public void InterruptedCleanupWithPublishedPayloadIsRecoverable()
    {
        File.WriteAllText(Source, "original");
        var journal = new RecoveryJournal(_id);
        Assert.True(journal.Move(Source, 1, false, false, out _));
        var manifest = ReadManifest(journal.ManifestPath)!;
        Assert.False(manifest.Complete);
        var item = Assert.Single(manifest.Items);
        item.State = "prepared";
        SaveManifest(journal.ManifestPath, manifest);
        var result = RestoreBatch(journal.ManifestPath, true, false);
        Assert.True(result.Ok, result.Error);
        Assert.Equal(1, result.Restored);
        Assert.Equal("original", File.ReadAllText(Source));
        Assert.Equal("restored", Assert.Single(ReadManifest(journal.ManifestPath)!.Items).State);
    }

    [Fact]
    public void AbsoluteLiteralNameCannotSelectADifferentExpandedFile()
    {
        var variable = "OU_" + _id;
        var literal = Path.Combine(_root, $"%{variable}%.txt");
        var expanded = Path.Combine(_root, "expanded.txt");
        File.WriteAllText(literal, "literal");
        File.WriteAllText(expanded, "unrelated");
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, "expanded");
            var journal = new RecoveryJournal(_id);
            var moved = journal.Move(literal, 1, false, false, out _);
            journal.Finish();
            Assert.Equal("unrelated", File.ReadAllText(expanded));
            if (moved) Assert.True(RestoreBatch(journal.ManifestPath, true, false).Ok);
            Assert.Equal("literal", File.ReadAllText(literal));
        }
        finally { Environment.SetEnvironmentVariable(variable, previous); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScanObservationDistinguishesEqualLengthChangesWithPreservedTimes(bool changed)
    {
        File.WriteAllText(Source, "before");
        var observed = Fingerprint.Tree(Source, false);
        var stamp = File.GetLastWriteTimeUtc(Source);
        var length = new FileInfo(Source).Length;
        if (changed)
        {
            File.WriteAllText(Source, "change");
            File.SetLastWriteTimeUtc(Source, stamp);
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(Source));
            Assert.Equal(length, new FileInfo(Source).Length);
        }

        var journal = new RecoveryJournal(_id);
        var moved = journal.Move(Source, 1, false, false, out var backed, observed);
        journal.Finish();
        Assert.Equal(!changed, moved);
        Assert.Equal(!changed, backed);
        if (changed)
        {
            Assert.False(journal.HasItems);
            Assert.Equal("change", File.ReadAllText(Source));
        }
        else
        {
            Assert.False(File.Exists(Source));
            Assert.True(RestoreBatch(journal.ManifestPath, true, false).Ok);
            Assert.Equal("before", File.ReadAllText(Source));
        }
    }

    [Fact]
    public void ChangedRegistryKeyDoesNotLeaveAnOrphanBackup()
    {
        var sub = @"Software\OpenUninstall\" + _id;
        var full = @"HKEY_CURRENT_USER\" + sub;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(sub);
            key.SetValue("item", "before");
            var observed = RegBackupService.ObserveKey(full);
            key.SetValue("item", "change");
            var journal = new RecoveryJournal(_id);
            Assert.False(journal.RemoveKey(full, 1, _id, false, observed));
            journal.Finish();
            Assert.Equal("change", key.GetValue("item"));
            Assert.False(journal.HasItems);
            Assert.Empty(Directory.EnumerateFiles(_root, "*.regbak.json", SearchOption.AllDirectories));
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(sub, false); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedRegistryDeletionCannotBeReplayedAsASuccessfulCleanup(bool tree)
    {
        var sub = @"Software\OpenUninstall\" + _id;
        var full = @"HKEY_CURRENT_USER\" + sub;
        var journal = new RecoveryJournal(_id);
        File.WriteAllText(Source, "recoverable");
        Assert.True(journal.Move(Source, 1, false, false, out _));
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(sub)) key.SetValue("item", "before");
            using (var owner = Registry.CurrentUser.OpenSubKey(sub, RegistryKeyPermissionCheck.ReadWriteSubTree,
                       RegistryRights.ReadPermissions | RegistryRights.ChangePermissions)!)
            {
                var saved = owner.GetAccessControl(AccessControlSections.Access);
                var denied = owner.GetAccessControl(AccessControlSections.Access);
                using var me = WindowsIdentity.GetCurrent();
                denied.AddAccessRule(new RegistryAccessRule(me.User!,
                    tree ? RegistryRights.Delete : RegistryRights.SetValue, AccessControlType.Deny));
                try
                {
                    owner.SetAccessControl(denied);
                    Assert.False(tree ? journal.RemoveKey(full, 2, _id, false)
                                      : journal.RemoveValue(full, "item", false));
                }
                finally
                {
                    var restored = owner.GetAccessControl(AccessControlSections.Access);
                    restored.SetSecurityDescriptorBinaryForm(saved.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
                    owner.SetAccessControl(restored);
                }
            }
            journal.Finish();
            using (var original = Registry.CurrentUser.OpenSubKey(sub))
                Assert.Equal("before", original!.GetValue("item"));

            // A separate action subsequently removes the test key. Only the file was cleaned.
            Registry.CurrentUser.DeleteSubKeyTree(sub);
            var result = RestoreBatch(journal.ManifestPath, true, false);
            Assert.True(result.Ok, result.Error);
            Assert.Equal("recoverable", File.ReadAllText(Source));
            using var replayed = Registry.CurrentUser.OpenSubKey(sub);
            Assert.Null(replayed);
            Assert.Equal(1, result.Restored);
            Assert.Empty(Directory.EnumerateFiles(_root, "*.regbak.json", SearchOption.AllDirectories));
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(sub, false); }
    }
}

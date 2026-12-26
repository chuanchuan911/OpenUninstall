using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using OpenUninstall.Core;
using Xunit;

namespace OpenUninstall.Tests;

[Collection(nameof(RecoveryAuditTests))]
public sealed class TransferMetadataTests : IDisposable
{
    private readonly string _root;
    private readonly string _other;
    private readonly bool _crossVolume;
    private string Source => Path.Combine(_root, "original");
    private string Target => Path.Combine(_other, "published");

    public TransferMetadataTests()
    {
        var id = "ou-metadata-" + Guid.NewGuid().ToString("N");
        _root = Directory.CreateDirectory(Path.Combine(SafetyGate.SandboxDir, id)).FullName;
        var temp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp");
        _crossVolume = !string.Equals(Path.GetPathRoot(temp), Path.GetPathRoot(_root), StringComparison.OrdinalIgnoreCase);
        _other = Directory.CreateDirectory(Path.Combine(_crossVolume ? temp : _root, id)).FullName;
    }

    public void Dispose()
    {
        Assert.True(RollbackTrashService.RemoveDirectorySafe(_other));
        Assert.True(RollbackTrashService.RemoveDirectorySafe(_root));
    }

    private bool Move(string from, string to, bool directory, out string published, Action<string, string>? checkpoint = null)
        => _crossVolume ? RollbackTrashService.Transfer(from, to, directory, out published, checkpoint)
                        : RollbackTrashService.TransferByCopy(from, to, directory, out published, checkpoint);

    [Fact]
    public void HiddenFileWithArchiveClearedCanBeRestoredWithoutConflict()
    {
        File.WriteAllText(Source, "original");
        File.SetAttributes(Source, FileAttributes.Hidden);
        var previous = Environment.GetEnvironmentVariable("OU_TRASH_ROOT");
        try
        {
            Environment.SetEnvironmentVariable("OU_TRASH_ROOT", _other);
            var journal = new RecoveryJournal("hidden-" + Guid.NewGuid().ToString("N"));
            Assert.True(journal.Move(Source, 1, false, false, out var backedUp));
            Assert.True(backedUp);
            journal.Finish();
            Assert.False(Path.Exists(Source));
            var saved = Assert.Single(RollbackTrashService.ReadManifest(journal.ManifestPath)!.Items).SavedPath;
            if (_crossVolume) Assert.Equal(FileAttributes.Hidden, File.GetAttributes(saved));
            var result = RollbackTrashService.RestoreBatch(journal.ManifestPath, true, false);
            Assert.True(result.Ok, result.Error);
            Assert.Equal(1, result.Restored);
            Assert.False(Path.Exists(saved));
            Assert.Equal("original", File.ReadAllText(Source));
            if (_crossVolume) Assert.Equal(FileAttributes.Hidden, File.GetAttributes(Source));
        }
        finally { Environment.SetEnvironmentVariable("OU_TRASH_ROOT", previous); }
    }

    [Fact]
    public void ArchiveAddedBeforeRenameStillAborts()
    {
        File.WriteAllText(Source, "original");
        File.SetAttributes(Source, FileAttributes.Normal);
        var reached = false;
        Assert.False(Move(Source, Target, false, out var published, (_, staged) =>
        {
            reached = true;
            Assert.Equal(FileAttributes.Normal, File.GetAttributes(staged));
            File.SetAttributes(staged, FileAttributes.Archive);
        }));
        Assert.True(reached);
        Assert.Empty(published);
        Assert.Equal(FileAttributes.Normal, File.GetAttributes(Source));
        Assert.Equal("original", File.ReadAllText(Source));
        Assert.Empty(Directory.GetFileSystemEntries(_other));
    }

    [Fact]
    public void AllPagesOfLongUnicodeChildNamesSurviveVerification()
    {
        Directory.CreateDirectory(Source);
        // FILE_FULL_DIR_INFO records exceed one 16 KiB enumeration buffer.
        var names = Enumerable.Range(0, 48).Select(i => $"{i:D3}-{new string('长', 190)}.bin").ToArray();
        foreach (var name in names) File.WriteAllText(Path.Combine(Source, name), name);
        Assert.True(Move(Source, Target, true, out var published));
        Assert.Equal(Target, published);
        Assert.False(Path.Exists(Source));
        Assert.Equal(names.Length, Directory.GetFileSystemEntries(Target).Length);
        foreach (var name in names) Assert.Equal(name, File.ReadAllText(Path.Combine(Target, name)));
    }

    [Fact]
    public void ReaderSharingDeleteCannotStrandASibling()
    {
        Directory.CreateDirectory(Source);
        var first = Path.Combine(Source, "first");
        var second = Path.Combine(Source, "second");
        File.WriteAllText(first, "one");
        File.WriteAllText(second, "two");
        using var reader = File.Open(first, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Assert.False(Move(Source, Target, true, out var published));
        Assert.Empty(published);
        Assert.Empty(Directory.GetFileSystemEntries(_other));
        Assert.Equal("one", File.ReadAllText(first));
        Assert.Equal("two", File.ReadAllText(second));
    }

    [Fact]
    public void RoundTripPreservesMetadataAndEmptyDirectories()
    {
        var paths = new[] { "", "child", @"child\empty", @"child\file" };
        Directory.CreateDirectory(Path.Combine(Source, paths[2]));
        File.WriteAllText(Path.Combine(Source, paths[3]), "data");
        var stamp = new DateTime(2020, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        var attrs = new[] { FileAttributes.Hidden, FileAttributes.System | FileAttributes.Hidden,
            FileAttributes.NotContentIndexed, FileAttributes.Hidden | FileAttributes.Archive };
        for (var i = paths.Length - 1; i >= 0; --i)
        {
            var path = Path.Combine(Source, paths[i]);
            File.SetAttributes(path, attrs[i]);
            FileSystemInfo info = i < 3 ? new DirectoryInfo(path) : new FileInfo(path);
            info.CreationTimeUtc = stamp.AddDays(-1).AddTicks(i);
            info.LastWriteTimeUtc = stamp.AddTicks(i);
        }

        foreach (var (from, to) in new[] { (Source, Target), (Target, Source) })
        {
            Assert.True(Move(from, to, true, out var published));
            Assert.Equal(to, published);
            Assert.False(Path.Exists(from));
            for (var i = 0; i < paths.Length; ++i)
            {
                var path = Path.Combine(to, paths[i]);
                Assert.Equal(attrs[i] | (i < 3 ? FileAttributes.Directory : 0), File.GetAttributes(path));
                Assert.Equal(stamp.AddDays(-1).AddTicks(i), File.GetCreationTimeUtc(path));
                Assert.Equal(stamp.AddTicks(i), File.GetLastWriteTimeUtc(path));
            }
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(to, paths[2])));
            Assert.Equal("data", File.ReadAllText(Path.Combine(to, paths[3])));
        }
    }

    [Theory]
    [InlineData("sourceDirStream")]
    [InlineData("copyDirStream")]
    [InlineData("copyFileStream")]
    [InlineData("copyTime")]
    [InlineData("copyFlags")]
    [InlineData("copyReadOnly")]
    public void ChangesAfterStagingAbortBeforePublish(string change)
    {
        var child = Directory.CreateDirectory(Path.Combine(Source, "child")).FullName;
        var file = Path.Combine(child, "data");
        File.WriteAllText(file, "contents");
        var reached = false;
        Assert.False(Move(Source, Target, true, out var published, (_, staging) =>
        {
            reached = true;
            var folder = Path.Combine(staging, "child");
            var copy = Path.Combine(folder, "data");
            switch (change)
            {
                case "sourceDirStream": AddStream(child); break;
                case "copyDirStream": AddStream(folder); break;
                case "copyFileStream": AddStream(copy); break;
                case "copyTime": Directory.SetLastWriteTimeUtc(folder, DateTime.UnixEpoch); break;
                case "copyFlags": File.SetAttributes(folder, FileAttributes.System); break;
                case "copyReadOnly": File.SetAttributes(copy, FileAttributes.ReadOnly); break;
            }
        }));
        Assert.True(reached);
        Assert.Empty(published);
        Assert.Equal("contents", File.ReadAllText(file));
        if (change == "sourceDirStream") Assert.Equal("new", File.ReadAllText(child + ":added"));
        Assert.Empty(Directory.GetFileSystemEntries(_other));

        static void AddStream(string path)
        {
            var time = File.GetLastWriteTimeUtc(path);
            File.WriteAllText(path + ":added", "new");
            File.SetLastWriteTimeUtc(path, time);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CleanupDoesNotDeleteAReplacementOrAnUntrackedChild(bool directory)
    {
        var sourceFile = directory ? Path.Combine(Directory.CreateDirectory(Source).FullName, "data") : Source;
        File.WriteAllText(sourceFile, "ours");
        var foreign = "";
        Assert.False(Move(Source, Target, directory, out var published, (_, stage) =>
        {
            if (!directory) File.Move(stage, Path.Combine(_other, "moved"));
            foreign = directory ? Path.Combine(stage, "added") : stage;
            File.WriteAllText(foreign, "unrelated");
            File.SetAttributes(foreign, FileAttributes.ReadOnly);
        }));
        Assert.Empty(published);
        Assert.False(Path.Exists(Target));
        Assert.Equal("ours", File.ReadAllText(sourceFile));
        Assert.Equal("unrelated", File.ReadAllText(foreign));
        Assert.True(File.GetAttributes(foreign).HasFlag(FileAttributes.ReadOnly));
        if (directory) Assert.Single(Directory.GetFileSystemEntries(Path.GetDirectoryName(foreign)!));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string path, string existing, IntPtr security);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsProtectedOrExplicitAccessRules(bool protect)
    {
        File.WriteAllText(Source, "original");
        var file = new FileInfo(Source);
        var permissions = file.GetAccessControl(AccessControlSections.Access);
        using var user = WindowsIdentity.GetCurrent();
        if (protect) permissions.SetAccessRuleProtection(true, true);
        else permissions.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.Read, AccessControlType.Allow));
        file.SetAccessControl(permissions);
        var before = file.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        Assert.False(Move(Source, Target, false, out var published));
        Assert.Empty(published);
        Assert.Empty(Directory.GetFileSystemEntries(_other));
        Assert.Equal("original", File.ReadAllText(Source));
        Assert.Equal(before, file.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint attributes,
        uint creation, uint flags, nint template);

    [Theory]
    [InlineData(false, 3u)]
    [InlineData(true, 3u)]
    [InlineData(false, 7u)]
    [InlineData(true, 7u)]
    public void DirectoryLockedAfterStagingBlocksPublicationAndAllDeletions(bool lockRoot, uint share)
    {
        var empty = Directory.CreateDirectory(Path.Combine(Source, "child", "empty")).FullName;
        var sibling = Path.Combine(Source, "sibling");
        var nested = Path.Combine(Source, "child", "data");
        File.WriteAllText(sibling, "outer");
        File.WriteAllText(nested, "inner");
        SafeFileHandle? locked = null;
        try
        {
            Assert.False(Move(Source, Target, true, out var published, (_, _) =>
            {
                locked = CreateFileW(lockRoot ? Source : empty, 1, share, 0, 3, 0x02000000, 0);
                Assert.False(locked.IsInvalid);
            }));
            Assert.NotNull(locked);
            Assert.Empty(published);
            Assert.Empty(Directory.GetFileSystemEntries(_other));
            Assert.Equal("outer", File.ReadAllText(sibling));
            Assert.Equal("inner", File.ReadAllText(nested));
            Assert.Empty(Directory.GetFileSystemEntries(empty));
        }
        finally { locked?.Dispose(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MultipleLinksAreRejectedEvenIfAddedAfterStaging(bool late)
    {
        File.WriteAllText(Source, "original");
        var alias = Path.Combine(_root, "alias");
        if (!late) Assert.True(CreateHardLinkW(alias, Source, IntPtr.Zero));
        Assert.False(Move(Source, Target, false, out var published, (_, _) =>
        {
            if (late) Assert.True(CreateHardLinkW(alias, Source, IntPtr.Zero));
        }));
        Assert.Empty(published);
        Assert.Equal("original", File.ReadAllText(Source));
        Assert.Equal("original", File.ReadAllText(alias));
        Assert.Empty(Directory.GetFileSystemEntries(_other));
    }
}

using OpenUninstall.Core;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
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
        _sourceRoot = CreateFixtureRoot(SafetyGate.SandboxDir, name);
        var localTemp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp");
        var root = new[] { localTemp, AppContext.BaseDirectory }
            .FirstOrDefault(p => !string.Equals(Path.GetPathRoot(p), Path.GetPathRoot(_sourceRoot), StringComparison.OrdinalIgnoreCase));
        _cross = root != null;
        _other = CreateFixtureRoot(root ?? _sourceRoot, name);
        log.WriteLine($"Source={Path.GetPathRoot(_sourceRoot)}, destination={Path.GetPathRoot(_other)}, physicalCrossVolume={_cross}");
    }

    private static string CreateFixtureRoot(string parent, string name)
    {
        // Hosted workspaces can give newly created directories explicit rules.
        // Set permissions only on the new fixture parent. All payloads, including
        // the production-created staging tree, must inherit their ACL naturally.
        using var user = WindowsIdentity.GetCurrent();
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        var root = new DirectoryInfo(Path.Combine(parent, name));
        Assert.False(Path.Exists(root.FullName));
        root.Create(acl);
        return root.FullName;
    }

    public void Dispose()
    {
        Assert.True(RollbackTrashService.RemoveDirectorySafe(_other));
        Assert.True(RollbackTrashService.RemoveDirectorySafe(_sourceRoot));
    }

    private bool Transfer(string source, string dest, bool dir, out string saved, Action<string, string>? checkpoint = null)
        => _cross ? RollbackTrashService.Transfer(source, dest, dir, out saved, checkpoint)
                  : RollbackTrashService.TransferByCopy(source, dest, dir, out saved, checkpoint);

    // Transfer intentionally turns IO failures into a refusal. For a positive test,
    // preserve the failing phase and native error without logging paths or content.
    private string RequireTransfer(string from, string to, bool directory)
    {
        var thread = Environment.CurrentManagedThreadId;
        Exception? failure = null;
        var staged = false;
        void Observe(object? _, FirstChanceExceptionEventArgs e)
        {
            if (Environment.CurrentManagedThreadId == thread &&
                e.Exception is IOException or UnauthorizedAccessException or NotSupportedException)
                failure ??= e.Exception;
        }

        string saved;
        bool moved;
        int native;
        AppDomain.CurrentDomain.FirstChanceException += Observe;
        try
        {
            moved = Transfer(from, to, directory, out saved, (_, _) => staged = true);
            native = Marshal.GetLastPInvokeError();
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= Observe; }

        if (!moved)
        {
            var frames = failure == null ? "" : string.Join(" > ", new StackTrace(failure, true).GetFrames()
                .Where(f => f.GetMethod()?.DeclaringType?.Assembly == typeof(RollbackTrashService).Assembly)
                .Select(f => $"{f.GetMethod()?.Name}#{f.GetFileLineNumber()}"));
            var code = (failure?.InnerException as Win32Exception)?.NativeErrorCode;
            Assert.Fail($"Transfer refused: staged={staged}, published={saved.Length > 0}, " +
                $"sourceExists={Path.Exists(from)}, targetExists={Path.Exists(to)}, " +
                $"error={failure?.GetType().Name}, HRESULT={failure?.HResult:X8}, Win32={code}, " +
                $"lastPInvoke={native}, frames={frames}");
        }
        Assert.True(staged);
        Assert.Equal(to, saved);
        Assert.False(Path.Exists(from));
        return saved;
    }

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
        var saved = RequireTransfer(source, dest, directory);
        Assert.Equal(bytes, File.ReadAllBytes(directory ? Path.Combine(saved, "深层", "data.bin") : saved));
        RequireTransfer(dest, source, directory);
        Assert.Equal(bytes, File.ReadAllBytes(leaf));
        Assert.Empty(Directory.GetFileSystemEntries(_other));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NestedDirectoryRoundTripPreservesTimesAndIndexFlags(bool sourceNotIndexed)
    {
        var source = Path.Combine(_sourceRoot, "original");
        var target = Path.Combine(_other, "restore");
        var paths = new[] { "", "nested", Path.Combine("nested", "data.bin") };
        Directory.CreateDirectory(Path.Combine(source, paths[1]));
        var bytes = new byte[131071];
        new Random(91).NextBytes(bytes);
        File.WriteAllBytes(Path.Combine(source, paths[2]), bytes);
        File.SetAttributes(_other, sourceNotIndexed ? FileAttributes.Normal : FileAttributes.NotContentIndexed);
        var stamp = new DateTime(2022, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        for (var i = paths.Length - 1; i >= 0; i--)
        {
            var path = Path.Combine(source, paths[i]);
            File.SetAttributes(path, sourceNotIndexed ? FileAttributes.NotContentIndexed : FileAttributes.Normal);
            FileSystemInfo info = i == paths.Length - 1 ? new FileInfo(path) : new DirectoryInfo(path);
            info.CreationTimeUtc = stamp.AddTicks(i);
            info.LastWriteTimeUtc = stamp.AddSeconds(1).AddTicks(i);
        }
        var attrs = paths.Select(p => File.GetAttributes(Path.Combine(source, p))).ToArray();
        foreach (var (from, to) in new[] { (source, target), (target, source) })
        {
            RequireTransfer(from, to, true);
            for (var i = 0; i < paths.Length; i++)
            {
                var path = Path.Combine(to, paths[i]);
                Assert.Equal(attrs[i], File.GetAttributes(path));
                Assert.Equal(stamp.AddTicks(i), File.GetCreationTimeUtc(path));
                Assert.Equal(stamp.AddSeconds(1).AddTicks(i), File.GetLastWriteTimeUtc(path));
            }
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(to, paths[2])));
        }
        Assert.Empty(Directory.GetFileSystemEntries(_other));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void CustomStagedDirectoryPermissionsBlockPublication(bool nested, bool protect)
    {
        var source = Path.Combine(_sourceRoot, "original");
        var child = Directory.CreateDirectory(Path.Combine(source, "nested"));
        var payload = Path.Combine(child.FullName, "data");
        File.WriteAllText(payload, "original");
        var target = Path.Combine(_other, "copy");
        var changed = false;
        Assert.False(Transfer(source, target, true, out var saved, (_, staged) =>
        {
            var dir = new DirectoryInfo(nested ? Path.Combine(staged, "nested") : staged);
            var acl = dir.GetAccessControl(AccessControlSections.Access);
            Assert.False(acl.AreAccessRulesProtected);
            Assert.Empty(acl.GetAccessRules(true, false, typeof(SecurityIdentifier)));
            Assert.NotEmpty(acl.GetAccessRules(false, true, typeof(SecurityIdentifier)));
            using var user = WindowsIdentity.GetCurrent();
            if (protect) acl.SetAccessRuleProtection(true, true);
            else acl.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.Read, AccessControlType.Allow));
            dir.SetAccessControl(acl);
            var installed = dir.GetAccessControl(AccessControlSections.Access);
            Assert.Equal(protect, installed.AreAccessRulesProtected);
            Assert.NotEmpty(installed.GetAccessRules(true, false, typeof(SecurityIdentifier)));
            changed = true;
        }));
        Assert.True(changed);
        Assert.Empty(saved);
        Assert.Equal("original", File.ReadAllText(payload));
        Assert.False(Path.Exists(target));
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

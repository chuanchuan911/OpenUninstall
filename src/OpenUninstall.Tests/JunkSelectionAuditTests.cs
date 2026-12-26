using System.Reflection;
using Microsoft.Win32;
using OpenUninstall.Core;
using UninstallTools;
using UninstallTools.Factory;
using UninstallTools.Junk.Containers;
using Xunit;

namespace OpenUninstall.Tests;

[Collection(nameof(RecoveryAuditTests))]
public sealed class JunkSelectionAuditTests : IDisposable
{
    private readonly string _name = "OwnedByTest_" + Guid.NewGuid().ToString("N");
    private readonly string? _trash = Environment.GetEnvironmentVariable("OU_TRASH_ROOT");
    private readonly string? _logs = Environment.GetEnvironmentVariable("OU_LOGS_ROOT");
    private readonly BcuEngineService _engine = new();
    private string Root => Path.Combine(SafetyGate.SandboxDir, _name);
    private string Folder => Path.Combine(Root, "sample");
    private string Child => Path.Combine(Folder, "value.bin");
    private string RegSub => @"Software\OpenUninstall\" + _name;
    private string Reg => @"HKEY_CURRENT_USER\" + RegSub;
    private Dictionary<string, JunkItemDto> Cache => (Dictionary<string, JunkItemDto>)typeof(BcuEngineService)
        .GetField("_junkDtoById", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_engine)!;

    public JunkSelectionAuditTests()
    {
        Environment.SetEnvironmentVariable("OU_TRASH_ROOT", Path.Combine(Root, "trash"));
        Environment.SetEnvironmentVariable("OU_LOGS_ROOT", Path.Combine(Root, "logs"));
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Child, "before");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("OU_TRASH_ROOT", _trash);
        Environment.SetEnvironmentVariable("OU_LOGS_ROOT", _logs);
        Registry.CurrentUser.DeleteSubKeyTree(RegSub, false);
        Assert.True(RollbackTrashService.RemoveDirectorySafe(Root));
    }

    private JunkItemDto Item(string id, string kind, string path, string observation) => new()
    {
        Id = id, AppName = _name, Kind = kind, KindLabel = kind, Path = path, Observation = observation,
        SafetyAllowed = true, Confidence = "good", ConfidenceLabel = "高置信", DefaultChecked = true
    };

    [Fact]
    public async Task SyntheticInstallFolderRetainsItsSourceAndOriginalScope()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var type = typeof(BcuEngineService);
        type.GetField("_lastScanDrives", flags)!.SetValue(_engine, true);
        type.GetField("_allEntries", flags)!.SetValue(_engine,
            new List<ApplicationUninstallerEntry> { new() { DisplayName = "Unrelated" } });
        var results = await _engine.ScanJunkByNameAsync(_name, installLocation: Folder);
        var item = Assert.Single(results, r => r.Path == Folder);
        var raw = (Dictionary<string, IJunkResult>)type.GetField("_junkById", flags)!.GetValue(_engine)!;
        Assert.True(raw.TryGetValue(item.Id, out var candidate));
        Assert.Equal(_name, candidate.Application.DisplayName);
        Assert.Equal(item.AppId, BcuEngineService.ComputeEntryId(candidate.Application));
        type.GetField("_lastScanDrives", flags)!.SetValue(_engine, false);
        Assert.True(item.RequiresDriveScan);
        Assert.DoesNotContain("RequiresDriveScan", System.Text.Json.JsonSerializer.Serialize(item), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(typeof(DirectoryFactory))]
    [InlineData(typeof(SteamFactory))]
    public async Task MissingOwnershipEvidenceProtectsManuallyDiscoveredFolders(Type missing)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var type = typeof(BcuEngineService);
        type.GetField("_lastScanDrives", flags)!.SetValue(_engine, true);
        type.GetField("_allEntries", flags)!.SetValue(_engine,
            new List<ApplicationUninstallerEntry> { new() { DisplayName = "Another installation" } });
        type.GetField("_incompleteSources", flags)!.SetValue(_engine, new HashSet<Type> { missing });
        var results = await _engine.ScanJunkByNameAsync(_name, installLocation: Folder);
        var item = Assert.Single(results, r => r.Path == Folder);
        Assert.False(item.SafetyAllowed);
        Assert.False(item.DefaultChecked);
        Assert.Empty(item.Observation);
        Assert.Contains("来源", item.SafetyReason);
        Assert.Equal("before", File.ReadAllText(Child));
    }

    [Fact]
    public async Task UnverifiedFolderRequiresOptInEvenWhenTheDirectoryExists()
    {
        var results = await _engine.ScanJunkByNameAsync(_name, installLocation: Folder);
        var found = Assert.Single(results, i => i.Path == Folder);
        Assert.True(found.SafetyAllowed, found.SafetyReason);
        Assert.False(found.DefaultChecked);
        Assert.Equal(Fingerprint.Tree(Folder, true), found.Observation);
        Assert.Equal("before", File.ReadAllText(Child));
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("missing")]
    [InlineData("restore")]
    [InlineData("uninstall")]
    public async Task ANewActionInvalidatesPreviouslyOfferedSelectionsEvenOnEarlyReturn(string action)
    {
        Cache["stale"] = Item("stale", "file", Child, Fingerprint.Tree(Child, false));
        if (action == "empty") Assert.Empty(await _engine.ScanJunkByNameAsync("  "));
        if (action == "missing") Assert.Empty(await _engine.ScanJunkByAppIdsAsync([Guid.NewGuid().ToString("N")]));
        if (action == "restore") Assert.False((await _engine.RestoreRecoveryAsync(Child, "batch", true, false)).Ok);
        if (action == "uninstall") Assert.False((await _engine.UninstallBatchAsync([], false, false, false)).Ok);
        Assert.Empty(Cache);
        Assert.Equal("before", File.ReadAllText(Child));
    }

    [Fact]
    public void ComServerThatGainsChildDataIsNoLongerAnIsolatedLeaf()
    {
        var root = @"Software\Classes\CLSID\" + Guid.NewGuid().ToString("B");
        var leaf = root + @"\InprocServer32";
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(leaf);
            key.SetValue("", Path.Combine(Folder, "missing.dll"));
            using var other = key.CreateSubKey("OtherOwner");
            other.SetValue("data", "keep");
            var method = typeof(BcuEngineService).GetMethod("IsLiveComClsidKey", BindingFlags.Static | BindingFlags.NonPublic)!;
            Assert.True((bool)method.Invoke(null, [@"HKEY_CURRENT_USER\" + leaf])!);
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(root, false); }
    }

    [Fact]
    public async Task UnselectedChildBlocksTheParentButLeavesOtherSelectionsReviewable()
    {
        Cache["root"] = Item("root", "dir", Folder, Fingerprint.Tree(Folder, true));
        Cache["child"] = Item("child", "file", Child, Fingerprint.Tree(Child, false));
        var result = await _engine.CleanJunkAsync(["root"], _name, false);
        Assert.False(result.Ok);
        Assert.Equal(0, result.Deleted);
        Assert.Equal("before", File.ReadAllText(Child));
        Assert.Equal(2, Cache.Count);
    }

    [Fact]
    public async Task ReplacedFileAfterScanAlsoInvalidatesTheSelectedParent()
    {
        Cache["root"] = Item("root", "dir", Folder, Fingerprint.Tree(Folder, true));
        Cache["child"] = Item("child", "file", Child, Fingerprint.Tree(Child, false));
        var result = await _engine.CleanJunkAsync(["root", "child"], _name, false, progress =>
        {
            if (progress.Stage != "cleaning") return;
            var stamp = File.GetLastWriteTimeUtc(Child);
            File.WriteAllText(Child, "change");
            File.SetLastWriteTimeUtc(Child, stamp);
        });
        Assert.False(result.Ok);
        Assert.Equal(0, result.Deleted);
        Assert.Equal("change", File.ReadAllText(Child));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChangedRegistryValueBlocksKeyAndValueOperations(bool wholeKey)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(RegSub)) key.SetValue("Item", "before");
        var observed = wholeKey ? RegBackupService.ObserveKey(Reg) :
            Fingerprint.Json(RegBackupService.CaptureSingleValue(Reg, "Item"));
        Cache["reg"] = Item("reg", wholeKey ? "regKey" : "regValue", Reg, observed) with { ValueName = wholeKey ? "" : "Item" };
        using (var key = Registry.CurrentUser.OpenSubKey(RegSub, true)) key!.SetValue("Item", "changed");
        var result = await _engine.CleanJunkAsync(["reg"], _name, false);
        Assert.False(result.Ok);
        Assert.Equal(0, result.Deleted);
        using var after = Registry.CurrentUser.OpenSubKey(RegSub);
        Assert.Equal("changed", after!.GetValue("Item"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ComLeafIsRecheckedAtItsActualDefaultValue(bool typeLib)
    {
        var branch = typeLib ? "TypeLib" : "CLSID";
        var root = @"Software\Classes\" + branch + "\\" + Guid.NewGuid().ToString("B");
        var leaf = root + (typeLib ? @"\1.0\0\win64" : @"\InprocServer32");
        var method = typeof(BcuEngineService).GetMethod("IsLiveComClsidKey", BindingFlags.Static | BindingFlags.NonPublic)!;
        bool IsLive() => (bool)method.Invoke(null, [@"HKEY_CURRENT_USER\" + leaf])!;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(leaf);
            key.SetValue("", Child);
            Assert.True(IsLive());
            key.SetValue("", Path.Combine(Folder, "missing.dll"));
            Assert.False(IsLive());
            key.SetValue("", "relative.dll");
            Assert.True(IsLive());
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(root, false); }
    }

    [Fact]
    public void LiveOwnershipRejectsReinstallAndOverlappingRoots()
    {
        var item = Item("id", "file", Child, Fingerprint.Tree(Child, false));
        var installed = new ApplicationUninstallerEntry { DisplayName = _name, InstallLocation = Path.Combine(Root, "elsewhere") };
        Assert.NotNull(new BcuEngineService.LiveOwnership([installed]).Reject(item, null, false));
        installed.DisplayName = "A different application";
        Assert.Null(new BcuEngineService.LiveOwnership([installed]).Reject(item, null, false));
        installed.InstallLocation = Folder;
        Assert.NotNull(new BcuEngineService.LiveOwnership([installed]).Reject(item, null, false));
    }

    [Fact]
    public async Task FailedRescanRevokesBothThePreviousAndAnyPartiallyPublishedList()
    {
        Cache["old"] = Item("old", "file", Child, Fingerprint.Tree(Child, false));
        await Assert.ThrowsAsync<IOException>(() => _engine.ReplaceJunkSelectionAsync(() =>
        {
            Assert.Empty(Cache);
            Cache["partial"] = Item("partial", "file", Child, Fingerprint.Tree(Child, false));
            throw new IOException("injected after first result");
        }));
        Assert.Empty(Cache);
        Assert.False(_engine.IsMutationInProgress);
        Assert.Equal("before", File.ReadAllText(Child));
    }

    [Fact]
    public void DifferentMissingDllCannotInheritAComCandidate()
    {
        var a = Path.Combine(Folder, "a.dll");
        using var key = Registry.CurrentUser.CreateSubKey(RegSub);
        key.SetValue("", a);
        var raw = new UninstallTools.Junk.Containers.RegistryKeyJunk(Reg, new ApplicationUninstallerEntry(), null)
            { ExpectedComServer = a };
        var item = Item("com", "regKey", Reg, "");
        var baseline = BcuEngineService.Observe(item, raw);
        Assert.True(baseline.SafetyAllowed, baseline.SafetyReason);
        Assert.Equal(RegBackupService.ObserveKey(Reg), baseline.Observation);
        key.SetValue("", Path.Combine(Folder, "b.dll"));
        var changed = BcuEngineService.Observe(item, raw);
        Assert.False(changed.SafetyAllowed);
        Assert.Empty(changed.Observation);
        key.SetValue("", a);
        using var child = key.CreateSubKey("other");
        Assert.False(BcuEngineService.Observe(item, raw).SafetyAllowed);
    }
}

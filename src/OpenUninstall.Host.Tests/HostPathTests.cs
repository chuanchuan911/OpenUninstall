using System.Diagnostics;
using OpenUninstall.Core;
using UninstallTools;
using Xunit;

namespace OpenUninstall.Host.Tests;

public sealed class HostPathTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory,
        "host-test-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        if (!Path.GetDirectoryName(_root)!.Equals(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
                StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(_root).StartsWith("host-test-", StringComparison.Ordinal))
            throw new IOException("临时目录越界");
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void OffscreenMaintainsLegacyArgumentsAndOnlyWritesNewPng()
    {
        var path = Path.Combine(_root, "子目录", "预览, 截图.png");
        var options = StartupOptions.Parse(["--offscreen", "--theme", "paper", "--view", "apps",
            "--select", "fixture", "--query", "模拟", "--screenshot", path, "--delay", "10"]);
        Assert.True(options.Automation);
        Assert.True(options.Offscreen);
        Assert.Equal("paper", options.Theme);
        Assert.Equal(path, options.Screenshot);
        Assert.Equal(500, options.DelayMs);
        Assert.Equal(15000, StartupOptions.Parse(["--delay", "18000"]).DelayMs);
        Assert.Equal(2600, StartupOptions.Parse(["--offscreen"]).DelayMs);
        Assert.Equal(Path.GetFullPath(@".\no-write.png"),
            StartupOptions.Parse(["--offscreen", "--screenshot", @".\no-write.png"]).Screenshot);
        using var png = new MemoryStream();
        Assert.Throws<InvalidDataException>(() => StartupOptions.SaveScreenshot(path, png));
        Assert.False(File.Exists(path));
        var data = new IconCacheService().GetIconPng("", null);
        png.Write(data);
        StartupOptions.SaveScreenshot(path, png);
        Assert.Equal(data, File.ReadAllBytes(path));
        png.WriteByte(0);
        Assert.Throws<IOException>(() => StartupOptions.SaveScreenshot(path, png));
        Assert.Equal(data, File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".err.txt"));
    }

    [Fact]
    public void ParserRejectsMissingDuplicateAndConflictingArguments()
    {
        Assert.Throws<ArgumentException>(() => StartupOptions.Parse(["--query", "--offscreen"]));
        Assert.Throws<ArgumentException>(() => StartupOptions.Parse(["--offscreen", "--screenshot"]));
        Assert.Throws<ArgumentException>(() => StartupOptions.Parse(["--offscreen", "--OFFSCREEN"]));
        Assert.Throws<ArgumentException>(() => StartupOptions.Parse(["--delay", "broken"]));
        Assert.Throws<ArgumentException>(() => StartupOptions.Parse(["--handoff", "bad"]));
        Assert.Throws<ArgumentException>(() => StartupOptions.Parse(["--offscreen", "--handoff", Guid.NewGuid().ToString("N")]));
        Assert.Throws<ArgumentException>(() => StartupOptions.Parse(["--screenshot", Path.Combine(_root, "bad.txt")]));
    }

    [Theory]
    [InlineData(@"\\machine.invalid\share\test.png")]
    [InlineData(@"//machine.invalid/share/test.png")]
    [InlineData(@"\\?\C:\test.png")]
    [InlineData(@"\\.\C:\test.png")]
    [InlineData(@"C:relative.png")]
    [InlineData(@"\rooted.png")]
    [InlineData(@"C:\normal.txt:stream.png")]
    [InlineData(@"C:\nul.png")]
    [InlineData(@"C:\CoM¹.png")]
    [InlineData(@"C:\dir.\test.png")]
    [InlineData(@".\dir.\test.png")]
    [InlineData(@"C:\dir \test.png")]
    public void RejectsNetworkDevicesAmbiguousSegmentsAndStreamsBeforeWriting(string path)
    {
        Assert.False(LocalResourcePath.TryValidate(path, out _, allowMissing: true));
        Assert.Throws<ArgumentException>(() => StartupOptions.Parse(["--screenshot", path]));
    }

    [Fact]
    public void RejectsExistingJunctionAndMissingLeafBelowIt()
    {
        Directory.CreateDirectory(Path.Combine(_root, "source"));
        using var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/d /c mklink /J link source")
        {
            WorkingDirectory = _root,
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        Assert.True(child.WaitForExit(5000));
        Assert.Equal(0, child.ExitCode);
        var junction = Path.Combine(_root, "link");
        try
        {
            Assert.False(LocalResourcePath.TryValidate(junction, out _));
            var leaf = Path.Combine(junction, "new.png");
            Assert.False(LocalResourcePath.TryValidate(leaf, out _, allowMissing: true));
            Assert.Throws<ArgumentException>(() => StartupOptions.Parse(["--offscreen", "--screenshot", leaf]));
            Assert.False(File.Exists(Path.Combine(_root, "source", "new.png")));
        }
        finally { Directory.Delete(junction); }
    }

    [Fact]
    public void RecoveryRequiresMatchingRootKindAndFilename()
    {
        var trash = Directory.CreateDirectory(Path.Combine(_root, "trash")).FullName;
        var backup = Directory.CreateDirectory(Path.Combine(_root, "backup")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(_root, "trash-other")).FullName;
        var manifest = Path.Combine(trash, "manifest.json");
        var registry = Path.Combine(backup, "fixture.regbak.json");
        var outside = Path.Combine(other, "manifest.json");
        foreach (var file in new[] { manifest, registry, outside }) File.WriteAllText(file, "{}");
        Assert.Equal(manifest, HostPolicy.ValidateRecoveryPath(manifest, "batch", trash, backup));
        Assert.Equal(registry, HostPolicy.ValidateRecoveryPath(registry, "regBackup", trash, backup));
        Assert.Throws<ArgumentException>(() => HostPolicy.ValidateRecoveryPath(registry, "batch", trash, backup));
        Assert.Throws<ArgumentException>(() => HostPolicy.ValidateRecoveryPath(registry, "other", trash, backup));
        Assert.Throws<ArgumentException>(() => HostPolicy.ValidateRecoveryPath(outside, "batch", trash, backup));
    }

    [Fact]
    public async Task RestoreRequiresFreshSingleUsePreviewBoundToKindPathAndContents()
    {
        var gate = new RecoveryGate();
        var manifest = Path.Combine(_root, "manifest.json");
        var other = Path.Combine(_root, "other.json");
        File.WriteAllText(manifest, "A");
        File.WriteAllText(other, "A");
        var writes = 0;
        Task<RestoreResultDto> SimulatedRestore(bool apply)
        {
            if (apply)
            {
                writes++;
                File.WriteAllText(manifest, "C");
            }
            return Task.FromResult(new RestoreResultDto { DryRun = !apply, Ok = true });
        }
        Task<RestoreResultDto> Preview() => gate.RestoreAsync("batch", manifest, false, SimulatedRestore);
        Task<RestoreResultDto> Apply() => gate.RestoreAsync("batch", manifest, true, SimulatedRestore);

        await Assert.ThrowsAsync<InvalidOperationException>(Apply);
        await Preview();
        await Assert.ThrowsAsync<InvalidOperationException>(() => gate.RestoreAsync("batch", other, true, SimulatedRestore));
        await Preview();
        await Assert.ThrowsAsync<InvalidOperationException>(() => gate.RestoreAsync("regBackup", manifest, true, SimulatedRestore));
        await Preview();
        File.WriteAllText(manifest, "B");
        await Assert.ThrowsAsync<InvalidOperationException>(Apply);
        await Preview();
        gate.Reset();
        await Assert.ThrowsAsync<InvalidOperationException>(Apply);
        Assert.Equal(0, writes);
        await Preview();
        Assert.False((await Apply()).DryRun);
        Assert.Equal("C", File.ReadAllText(manifest));
        await Assert.ThrowsAsync<InvalidOperationException>(Apply);
        Assert.Equal(1, writes);
    }

    [Fact]
    public void FastInventoryDefersIconDecodingUntilTheHostRequestsIt()
    {
        var file = Path.Combine(_root, "declared.ico");
        using (var stream = File.Create(file)) System.Drawing.SystemIcons.Application.Save(stream);
        var entry = new ApplicationUninstallerEntry { DisplayName = "OU icon test", DisplayIcon = file };
        var previous = UninstallToolsGlobalConfig.FastStartupMode;
        try
        {
            UninstallToolsGlobalConfig.FastStartupMode = true;
            new UninstallTools.Factory.InfoAdders.InfoAdderManager().AddMissingInformation(entry);
            Assert.Null(entry.GetIcon());
            Assert.Equal(file, entry.DisplayIcon);
            Assert.NotNull(new IconCacheService().GetRealIconPng("lazy", entry));
            Assert.Null(entry.GetIcon());
        }
        finally { UninstallToolsGlobalConfig.FastStartupMode = previous; }
    }

    [Theory]
    [InlineData("app.ico", false)]
    [InlineData("logo.ico", true)]
    public void IconCacheLazilyReadsKnownNamesInValidatedFolders(string name, bool uninstaller)
    {
        var file = Path.Combine(_root, name);
        using (var stream = File.Create(file)) System.Drawing.SystemIcons.Application.Save(stream);
        var entry = new ApplicationUninstallerEntry();
        if (uninstaller) entry.UninstallerLocation = _root;
        else entry.InstallLocation = _root;
        var cache = new IconCacheService();
        Assert.NotNull(cache.GetRealIconPng("known", entry));
        Assert.Null(entry.GetIcon());
        File.Delete(file);
        cache.Clear();
        Assert.Null(cache.GetRealIconPng("known", entry));
    }

    [Fact]
    public void IconCacheRejectsOfflineMetadataBeforeReading()
    {
        var file = Path.Combine(_root, "icon.ico");
        using (var stream = File.Create(file)) System.Drawing.SystemIcons.Application.Save(stream);
        var attrs = File.GetAttributes(file);
        try
        {
            File.SetAttributes(file, attrs | FileAttributes.Offline);
            Assert.True(File.GetAttributes(file).HasFlag(FileAttributes.Offline));
            Assert.False(LocalResourcePath.TryValidate(file, out _));
            Assert.Null(new IconCacheService().GetRealIconPng("offline", new() { InstallLocation = _root, DisplayIcon = file }));
        }
        finally { File.SetAttributes(file, attrs); }
    }

    [Fact]
    public void IconCacheHandlesDamagedImageAndReleasesNativeIconFile()
    {
        var cache = new IconCacheService();
        var damaged = Path.Combine(_root, "damaged.png");
        File.WriteAllText(damaged, "not an image");
        Assert.Null(cache.GetRealIconPng("bad", new ApplicationUninstallerEntry { DisplayIcon = damaged }));
        var file = Path.Combine(_root, "sample.ico");
        using (var stream = File.Create(file))
            System.Drawing.SystemIcons.Application.Save(stream);
        var png = cache.GetRealIconPng("icon", new ApplicationUninstallerEntry { DisplayIcon = file });
        Assert.NotNull(png);
        Assert.Equal(new byte[] { 137, 80, 78, 71 }, png[..4]);
        File.Delete(file);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void IconCacheDoesNotReuseFailedEntryWhenSameIdIsReinstalled()
    {
        var cache = new IconCacheService();
        var missing = new ApplicationUninstallerEntry();
        Assert.Null(cache.GetRealIconPng("same-id", missing));
        var image = Path.Combine(_root, "fixture.png");
        File.WriteAllBytes(image, cache.GetIconPng("fallback", null));
        var replacement = new ApplicationUninstallerEntry { DisplayIcon = image };
        var png = cache.GetRealIconPng("same-id", replacement);
        Assert.NotNull(png);
        Assert.Same(png, cache.GetRealIconPng("same-id", replacement));
        File.Delete(image);
        cache.Clear();
        Assert.Null(cache.GetRealIconPng("same-id", replacement));
    }
}

using System.Diagnostics;
using System.Reflection;
using System.Text;
using UninstallTools.Junk.Containers;
using UninstallTools;
using UninstallTools.Factory;
using UninstallTools.Factory.InfoAdders;
using UninstallTools.Startup;
using UninstallTools.Uninstaller;
using Xunit;

namespace OpenUninstall.Tests;

public class BcuProviderAuditTests
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private static Type FactoryTools => typeof(SteamFactory).Assembly.GetType("UninstallTools.Factory.FactoryTools", true)!;
    private static object? Call(Type type, string method, params object?[] args)
        => type.GetMethod(method, Static)!.Invoke(null, args);

    private sealed class Fixture : IDisposable
    {
        public readonly string Root = Directory.CreateTempSubdirectory($"bcu-{Guid.NewGuid():N}-").FullName;
        public string Dir(string relative) => Directory.CreateDirectory(Path.Combine(Root, relative)).FullName;
        public string FileAt(string relative, string contents = "")
        {
            var path = Path.Combine(Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, contents);
            return path;
        }
        public void Dispose() => Directory.Delete(Root, true);
    }

    [Theory]
    [InlineData("Steam App -1")]
    [InlineData("Steam App 073")]
    [InlineData("Steam App 0")]
    [InlineData("Other 73")]
    public void RejectInvalidSteamIdentity(string id)
    {
        var e = new ApplicationUninstallerEntry { UninstallerKind = UninstallerType.Steam, RatingId = id };
        new GenerateSteamHelperStrings().AddMissingInformation(e);
        Assert.False(e.UninstallPossible);
    }

    [Fact]
    public void SteamUsesExactInteractiveHelperEvenWithOldQuietCommand()
    {
        var e = new ApplicationUninstallerEntry { UninstallerKind = UninstallerType.Steam, RatingId = "Steam App 73",
            UninstallString = "steam.exe steam://uninstall/730", QuietUninstallString = "SteamHelper.exe u /s 73" };
        new GenerateSteamHelperStrings().AddMissingInformation(e);
        Assert.EndsWith("SteamHelper.exe\" uninstall 73", e.UninstallString);
        Assert.False(e.QuietUninstallPossible);
    }

    [Fact]
    public void SteamCacheNeedsOwnedLibraryAndCanonicalId()
    {
        using var f = new Fixture();
        var e = new ApplicationUninstallerEntry { UninstallerKind = UninstallerType.Steam, RatingId = "Steam App 73",
            InstallLocation = f.Dir(@"other\common\game") };
        f.Dir(@"other\shadercache\73");
        Assert.Empty(new SteamFactory().FindJunk(e));
        e.InstallLocation = f.Dir(@"steamapps\common\game");
        f.Dir("victim");
        e.RatingId = @"Steam App ..\..\victim";
        f.Dir(@"steamapps\temp");
        Assert.Empty(new SteamFactory().FindJunk(e));
    }

    [Fact]
    public void ProviderIdsOutrankSameFolder()
    {
        using var f = new Fixture();
        var a = new ApplicationUninstallerEntry { RatingId = "Steam App 73", UninstallerKind = UninstallerType.Steam, InstallLocation = f.Root };
        var b = new ApplicationUninstallerEntry { RatingId = "Steam App 730", UninstallerKind = UninstallerType.Steam, InstallLocation = f.Root };
        Assert.True(ApplicationEntryTools.AreEntriesRelated(a, b) < 1);
    }

    [Fact]
    public void SameBatchProviderDuplicateIsCoalesced()
    {
        var rows = new List<ApplicationUninstallerEntry>();
        var pair = Enumerable.Range(0, 2).Select(_ => new ApplicationUninstallerEntry
            { UninstallerKind = UninstallerType.Steam, RatingId = "Steam App 73", DisplayName = "Fixture" }).ToList();
        Call(typeof(ApplicationUninstallerFactory), "MergeResults", rows, pair, null);
        Assert.Single(rows);
    }

    [Fact]
    public void CacheCannotResurrectBlockedCommands()
    {
        var target = new ApplicationUninstallerEntry { UninstallerKind = UninstallerType.Oculus, RatingId = "demo" };
        new InfoAdderManager().CopyMissingInformation(target, new ApplicationUninstallerEntry
            { UninstallerKind = UninstallerType.Oculus, UninstallString = "OculusHelper.exe /uninstall demo" });
        Assert.False(target.UninstallPossible);
    }

    [Fact]
    public void ProtectedStorePackageNeverExported()
    {
        var target = new ApplicationUninstallerEntry { UninstallerKind = UninstallerType.StoreApp, IsProtected = true,
            Comment = "Microsoft.WindowsStore_1.0.0.0_x64__8wekyb3d8bbwe" };
        Assert.Empty(StoreAppFactory.ToPowerShellRemoveCommands([target]));
    }

    [Fact]
    public void RejectUntrustedPackageName()
        => Assert.Throws<ArgumentException>(() => StoreAppFactory.GetPowerShellRemoveCommand("a; echo bad"));

    [Fact]
    public void SkipDuplicateHelperFieldsWithoutLosingNextRecord()
    {
        var rows = (IEnumerable<Dictionary<string, string>>)Call(FactoryTools, "ExtractAppDataSetsFromHelperOutput",
            "AppId: 1\r\nAppId: 2\r\n\r\nAppId: 3\r\nName: A:B\r\n\r\n")!;
        Assert.Equal("A:B", Assert.Single(rows)["Name"]);
    }

    [Fact]
    public void InvalidScoopOptionRejectedBeforePathLookup()
        => Assert.Throws<ArgumentException>(() => ScoopFactory.CreateUninstallerEntry("--purge", "1", false, new AppExecutablesSearcher()));

    [Fact]
    public void DiscardOutputFromFailedMockProcess()
    {
        var command = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        Assert.Null(Call(FactoryTools, "ReadProcessOutput", command, "/d /c echo synthetic & exit /b 7", System.Text.Encoding.UTF8, 5000));
    }

    private sealed class FakeStartup : StartupEntryBase
    {
        public FakeStartup(string file) => CommandFilePath = file;
        public override bool Disabled { get; set; }
        public override void Delete() => throw new NotSupportedException();
        public override bool StillExists() => true;
        public override void CreateBackup(string backupPath) => throw new NotSupportedException();
    }

    [Fact]
    public void StartupDirectoryBoundary()
    {
        using var f = new Fixture();
        var app = new ApplicationUninstallerEntry { InstallLocation = f.Dir("Editor") };
        StartupManager.AssignStartupEntries([app], [new FakeStartup(Path.Combine(f.Root, @"EditorPro\app.exe"))]);
        Assert.False(app.HasStartups);
    }

    [Fact]
    public void SimulationNeverCopiesAnNsisUninstaller()
    {
        using var f = new Fixture();
        var e = new ApplicationUninstallerEntry { UninstallerKind = UninstallerType.Nsis,
            UninstallString = $"\"{Path.Combine(f.Root, "missing-uninstall.exe")}\"", DisplayName = "Mock" };
        Assert.Null(e.RunUninstaller(false, true));
    }

    [Theory]
    [InlineData(UninstallerType.Steam, 1460, UninstallStatus.Failed)]
    [InlineData(UninstallerType.Nsis, 1627, UninstallStatus.Failed)]
    [InlineData(UninstallerType.StoreApp, 1223, UninstallStatus.Skipped)]
    [InlineData(UninstallerType.Msiexec, 1602, UninstallStatus.Skipped)]
    [InlineData(UninstallerType.Msiexec, 3010, UninstallStatus.Completed)]
    [InlineData(UninstallerType.Chocolatey, 3010, UninstallStatus.Failed)]
    [InlineData(UninstallerType.Steam, 0, UninstallStatus.Completed)]
    public void ProcessExitPolicy(UninstallerType kind, int code, UninstallStatus expected)
        => Assert.Equal(expected, Call(typeof(BulkUninstallEntry), "ClassifyExit", kind, code));

    [Fact]
    public void MockHelperSuccessAndMissingExecutable()
    {
        using var f = new Fixture();
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        Assert.Equal("synthetic", ((string)Call(FactoryTools, "ReadProcessOutput", cmd,
            "/d /c echo synthetic", Encoding.UTF8, 5000)!).Trim());
        Assert.Null(Call(FactoryTools, "ReadProcessOutput", Path.Combine(f.Root, "missing.exe"),
            "", Encoding.UTF8, 5000));
    }

    [Fact]
    public void HungMockHelperDiscardsPartialOutput()
    {
        var sw = Stopwatch.StartNew();
        var result = Call(FactoryTools, "ReadProcessOutput", Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/d /c echo partial & for /l %i in (1,1,50000000) do @rem wait", Encoding.UTF8, 200);
        Assert.Null(result);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8));
    }

    private static IList<ApplicationUninstallerEntry> Inventory(Type factory, params object?[] args)
        => (IList<ApplicationUninstallerEntry>)Call(factory, "ReadInventory", args)!;

    private static void NoAdditionalJunk(ApplicationUninstallerEntry entry)
    {
        var junk = typeof(ApplicationUninstallerEntry).GetField("AdditionalJunk", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.Empty((IEnumerable<IJunkResult>)junk.GetValue(entry)!);
    }

    [Fact]
    public void ScoopInventoryKeepsScopesSeparateAndNeverOffersSharedTrees()
    {
        using var f = new Fixture();
        var user = f.Dir("test scoop");
        var global = f.Dir("shared");
        f.FileAt(@"test scoop\shims\scoop.ps1");
        foreach (var dir in new[] { "test scoop", "shared" })
        {
            foreach (var pkg in new[] { "editor-plus", "--purge", "all", "a&b", "scoop" })
            {
                var folder = Path.Combine(dir, "apps", pkg, "current");
                f.FileAt(Path.Combine(folder, "install.json"), "{}");
                f.FileAt(Path.Combine(folder, "manifest.json"), """{"version":"1.2.3","bin":"..\\escape.exe"}""");
            }
        }
        f.FileAt(@"test scoop\apps\editor-plus\escape.exe");
        f.FileAt(@"test scoop\apps\partial\current\manifest.json", "null");
        var rows = Inventory(typeof(ScoopFactory), user, global);
        Assert.Equal(3, rows.Count);
        Assert.Equal(3, rows.Select(row => row.GetCacheId()).Distinct().Count());
        Assert.All(rows, NoAdditionalJunk);
        var manager = Assert.Single(rows, e => e.RatingId == "Scoop");
        Assert.False(manager.UninstallPossible);
        var local = Assert.Single(rows, e => e.InstallLocation == Path.Combine(user, "apps", "editor-plus"));
        var machine = Assert.Single(rows, e => e.InstallLocation == Path.Combine(global, "apps", "editor-plus"));
        Assert.Empty(local.GetSortedExecutables());
        Assert.Contains("-NoProfile -NonInteractive -File \"", local.UninstallString);
        Assert.EndsWith("scoop.ps1\" uninstall editor-plus", local.UninstallString);
        Assert.EndsWith("scoop.ps1\" uninstall editor-plus --global", machine.UninstallString);
        Assert.True(ApplicationEntryTools.AreEntriesRelated(local, machine) < 1);
        Assert.Null(local.RunUninstaller(false, true));
        local.UninstallString = machine.UninstallString;
        Assert.Throws<NoWayToUninstallException>(() => local.RunUninstaller(false, true));
    }

    [Fact]
    public void ChocolateyRequiresInstalledMatchingPackageAndNeverSchedulesJunkProcess()
    {
        using var f = new Fixture();
        f.FileAt(@"bin\choco.exe"); // inert placeholder, no CLI invocation
        foreach (var id in new[] { "one", "two.install", "chocolatey", "all", "--help", "corrupt", "mismatch" })
        {
            f.FileAt($@"lib\{id}\{id}.nupkg");
            var name = id == "mismatch" ? "unrelated" : id;
            var xml = $"<package xmlns='urn:fixture'><metadata><id>{name}</id><version>1.0</version></metadata></package>";
            f.FileAt($@"lib\{id}\{id}.nuspec", id == "corrupt" ? "<" : xml);
        }
        var rows = Inventory(typeof(ChocolateyFactory), f.Root);
        Assert.Equal(3, rows.Count);
        Assert.All(rows, NoAdditionalJunk);
        var manager = Assert.Single(rows, e => e.RatingId == "Choco chocolatey");
        Assert.False(manager.UninstallPossible);
        Assert.All(rows.Where(e => !e.IsProtected), e =>
        {
            Assert.Null(e.RunUninstaller(false, true));
            Assert.Equal(UninstallerType.Chocolatey, e.UninstallerKind);
            Assert.Equal($"\"{Path.Combine(f.Root, "bin", "choco.exe")}\" uninstall {e.RatingId[6..]} -y -r", e.UninstallString);
        });
    }

    [Theory]
    [InlineData("IsProtected: True")]
    [InlineData("IsProtected: bad")]
    [InlineData("")]
    public void StoreIncompleteOrProtectedDataCannotGainCommands(string flag)
    {
        using var f = new Fixture();
        var fullName = "Fixture.App_1.0.0.0_x64__8wekyb3d8bbwe";
        var output = $"FullName: {fullName}\nInstalledLocation: {f.Root}\n{flag}\n\n";
        var entry = Assert.Single((IEnumerable<ApplicationUninstallerEntry>)Call(typeof(StoreAppFactory), "ParseInventory", output)!);
        new InfoAdderManager().AddMissingInformation(entry);
        Assert.True(entry.IsProtected);
        Assert.False(entry.UninstallPossible);
        Assert.False(entry.QuietUninstallPossible);
        Assert.Throws<NoWayToUninstallException>(() => entry.RunUninstaller(false, true));
    }

    [Fact]
    public void ValidStoreExportsStillRequireLiveHelperCheck()
    {
        var script = StoreAppFactory.GetPowerShellRemoveCommand("Fixture.App_1.0.0.0_x64__8wekyb3d8bbwe");
        Assert.Contains("StoreAppHelper.exe' /uninstall 'Fixture.App_", script);
        Assert.DoesNotContain("Remove-AppxPackage", script);
    }

    [Fact]
    public void OculusInventoryStaysManualEvenWithAStaleCommandOrPortableMatch()
    {
        using var f = new Fixture();
        var path = f.Dir(@"Software\sample-game");
        f.FileAt(@"Software\sample-game\uninstall.exe");
        var output = $"CanonicalName: sample-game\nInstallLocation: {path}\nIsCore: False\n\n";
        var rows = (IList<ApplicationUninstallerEntry>)Call(typeof(OculusFactory), "ParseInventory", output)!;
        var entry = Assert.Single(rows);
        Assert.Contains("official Meta Quest", entry.Comment);
        Assert.False(entry.UninstallPossible);
        entry.QuietUninstallString = entry.UninstallString = "OculusHelper.exe /uninstall sample-game";
        var blocked = Assert.Throws<NotSupportedException>(() => entry.RunUninstaller(true, true));
        Assert.Contains("official Meta Quest", blocked.Message);
        new InfoAdderManager().AddMissingInformation(entry);
        Assert.False(entry.UninstallPossible);
        Assert.False(entry.QuietUninstallPossible);
        var orphan = new ApplicationUninstallerEntry { IsOrphaned = true, InstallLocation = path };
        Call(typeof(ApplicationUninstallerFactory), "MergeResults", rows, new[] { orphan }, null);
        Assert.Single(rows);
    }

    [Fact]
    public void SteamOnlySuggestsTheConfirmedGamesCacheAfterManifestDisappears()
    {
        using var f = new Fixture();
        var path = f.Dir(@"steamapps\common\sample");
        var manifest = f.FileAt(@"steamapps\appmanifest_73.acf", "\"appid\" \"73\"");
        var cache = f.Dir(@"steamapps\shadercache\73");
        f.Dir(@"steamapps\shadercache\730");
        var output = $"AppId: 73\nManifestPath: {manifest}\nInstallDirectory: {path}\nUninstallString: unexpected.exe\n\n";
        var game = Assert.Single((IEnumerable<ApplicationUninstallerEntry>)Call(typeof(SteamFactory), "ParseGames", output)!);
        Assert.EndsWith("SteamHelper.exe\" uninstall 73", game.UninstallString);
        var factory = new SteamFactory();
        Assert.Empty(factory.FindJunk(game));
        var registryRow = new ApplicationUninstallerEntry { UninstallerKind = UninstallerType.Steam, RatingId = "Steam App 73" };
        new InfoAdderManager().CopyMissingInformation(registryRow, game);
        File.Delete(manifest);
        Assert.Equal(cache, Assert.IsType<FileSystemJunk>(Assert.Single(factory.FindJunk(registryRow))).Path.FullName);
        registryRow.RatingId = "Steam App 730";
        Assert.Empty(factory.FindJunk(registryRow));
    }

    [Fact]
    public void MatchingFoldersCannotMergeDifferentRegistryScopes()
    {
        using var f = new Fixture();
        var user = new ApplicationUninstallerEntry { RegistryPath = @"HKEY_CURRENT_USER\Software\Fixture", InstallLocation = f.Root };
        var machine = new ApplicationUninstallerEntry { RegistryPath = @"HKEY_LOCAL_MACHINE\Software\Fixture", InstallLocation = f.Root };
        Assert.True(ApplicationEntryTools.AreEntriesRelated(user, machine) < 1);
    }

    [Fact]
    public void DistinctStoreVersionsAndSourcesCannotMerge()
    {
        var first = new ApplicationUninstallerEntry { UninstallerKind = UninstallerType.StoreApp,
            DisplayName = "Same app", RatingId = "Same", Comment = "Same_1.0.0.0_x64__8wekyb3d8bbwe" };
        var second = new ApplicationUninstallerEntry { UninstallerKind = UninstallerType.StoreApp,
            DisplayName = "Same app", RatingId = "Same", Comment = "Same_2.0.0.0_x64__8wekyb3d8bbwe" };
        var registered = new ApplicationUninstallerEntry { DisplayName = "Same app", RegistryKeyName = "Same" };
        Assert.True(ApplicationEntryTools.AreEntriesRelated(first, second) < 1);
        Assert.True(ApplicationEntryTools.AreEntriesRelated(first, registered) < 1);
    }

    [Theory]
    [InlineData(UninstallerType.Chocolatey, "Choco demo", "choco.exe uninstall all -y")]
    [InlineData(UninstallerType.PowerShell, "Scoop demo", "powershell.exe -File spoof.ps1 uninstall demo")]
    public void UnverifiedPackageCommandsCannotRun(UninstallerType kind, string rating, string command)
    {
        var entry = new ApplicationUninstallerEntry { UninstallerKind = kind, RatingId = rating, UninstallString = command };
        Assert.Throws<NoWayToUninstallException>(() => entry.RunUninstaller(false, true));
    }

    [Fact]
    public void CacheReadFailurePreservesOriginalFile()
    {
        using var f = new Fixture();
        var path = f.FileAt("broken.xml", "<");
        new ApplicationUninstallerFactoryCache(path).Read();
        Assert.Equal("<", File.ReadAllText(path));
    }

    [Fact]
    public void ActualCachePassNeverTransfersCommands()
    {
        using var f = new Fixture();
        var cache = new ApplicationUninstallerFactoryCache(Path.Combine(f.Root, "inventory.xml"));
        cache.TryCacheItem(new ApplicationUninstallerEntry { RatingId = "Fixture-ID", QuietUninstallString = "old.exe" });
        var entry = new ApplicationUninstallerEntry { RatingId = "Fixture-ID" };
        Call(typeof(ApplicationUninstallerFactory), "ApplyCache", new[] { entry }, cache);
        Assert.False(entry.QuietUninstallPossible);
    }

    [Fact]
    public void ReadOnlyScanningCannotCallPersistentNoteSetter()
    {
        var fields = typeof(InfoAdderManager).GetField("TargetProperties", Static)!;
        var mapped = (System.Collections.IDictionary)fields.GetValue(null)!;
        Assert.False(mapped.Contains(nameof(ApplicationUninstallerEntry.CustomNote)));
        var script = (PropertyInfo[])typeof(ScriptFactory).GetField("EntryProps", Static)!.GetValue(null)!;
        Assert.DoesNotContain(script, p => p.Name == nameof(ApplicationUninstallerEntry.CustomNote));
    }

#if PROVIDER_HELPERS
    [Fact]
    public void SteamProtocolPathDelimiterMustBeEarliest()
        => Assert.Equal(3, SteamHelper.Misc.IndexOfAny("abc?1 later", " ?", 0));

    [Theory]
    [InlineData("Microsoft.WindowsStore")]
    [InlineData("Microsoft.DesktopAppInstaller")]
    [InlineData("MicrosoftWindows.Client.CBS")]
    [InlineData("Microsoft.Windows.SecHealthUI")]
    public void InboxPackageIdentityProtected(string name)
        => Assert.True((bool)Call(typeof(StoreAppHelper.AppManager), "IsCriticalInboxStorePackage", name)!);

    [Fact]
    public void StoreConfirmsRemovalAgainstFreshPackageNamesWithoutManifestMetadata()
    {
        const string name = "Fixture.App_1.0.0.0_x64__8wekyb3d8bbwe";
        void Verify(params string[] names) => Call(typeof(StoreAppHelper.AppManager), "VerifyRemoved", name, names);
        Assert.IsType<IOException>(Assert.Throws<TargetInvocationException>(() => Verify("Other", name.ToLowerInvariant())).InnerException);
        Assert.IsType<IOException>(Assert.Throws<TargetInvocationException>(() => Verify("")).InnerException);
        Verify("Other");
        Verify();
    }

    [Fact]
    public void SteamMismatchedManifestDoesNotReachInstallationLookup()
    {
        using var f = new Fixture();
        var manifest = new FileInfo(f.FileAt(@"steamapps\appmanifest_73.acf", "\"appid\" \"730\""));
        var info = typeof(SteamHelper.Misc).Assembly.GetType("SteamHelper.SteamApplicationInfo", true)!;
        Assert.Null(Call(info, "FromAppManifest", manifest, manifest.Directory));
        Assert.Null(Call(info, "GetManifestValue", new[] { "\"appid\" \"73\"", "\"appid\" \"730\"" }, "appid"));
    }

    [Fact]
    public void OculusHasNoRemovalImplementation()
    {
        var manager = Assembly.Load("OculusHelper").GetType("OculusHelper.OculusManager", true)!;
        Assert.DoesNotContain(manager.GetMethods(Static), m => m.Name == "RemoveApp");
    }

    [Fact]
    public void SteamSilentParserRejectsBeforeLookup()
    {
        var type = typeof(SteamHelper.Misc).Assembly.GetType("SteamHelper.Program", true)!;
        var ex = Assert.Throws<TargetInvocationException>(() => Call(type, "ProcessCommandlineArguments",
            (object)new[] { "uninstall", "/silent", "73" }));
        Assert.IsType<FormatException>(ex.InnerException);
    }

    [Fact]
    public void MissingStoreIdentityIsProtected()
        => Assert.True((bool)Call(typeof(StoreAppHelper.AppManager), "IsCriticalInboxStorePackage", "")!);
#endif
}

using System.Reflection;
using Klocman.Tools;
using UninstallTools;
using UninstallTools.Junk;
using UninstallTools.Junk.Confidence;
using UninstallTools.Junk.Containers;
using UninstallTools.Junk.Finders;
using UninstallTools.Junk.Finders.Drive;
using UninstallTools.Junk.Finders.Misc;
using UninstallTools.Junk.Finders.Registry;
using Xunit;
using Xunit.Abstractions;

namespace OpenUninstall.Tests;

public sealed class BcuScannerAuditTests(ITestOutputHelper output) : IDisposable
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("OpenUninstall-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => _root.Delete(true);

    private string Dir(string name) => _root.CreateSubdirectory(name).FullName;

    private static ApplicationUninstallerEntry App(string name = "Orbit Studio", string? path = null,
        string publisher = "Northwind") => new() { DisplayName = name, Publisher = publisher, InstallLocation = path };

    private static void Add(IJunkResult result, ConfidenceRecord record) =>
        typeof(ConfidenceCollection).GetMethod("Add", Instance, [typeof(ConfidenceRecord)])!
            .Invoke(result.Confidence, [record]);

    private static IJunkResult[] Merge(params IJunkResult[] results) =>
        ((IEnumerable<IJunkResult>)typeof(JunkManager).GetMethod("RemoveDuplicates", Static)!
            .Invoke(null, [results])!).ToArray();

    private static bool High(IJunkResult result) =>
        result.Confidence.GetConfidence() is ConfidenceLevel.Good or ConfidenceLevel.VeryGood;

    private FileSystemJunk[] Scan(ApplicationUninstallerEntry target, params ApplicationUninstallerEntry[] others)
    {
        var scanner = new CommonDriveJunkScanner();
        typeof(JunkCreatorBase).GetProperty("AllUninstallers", Instance)!.SetValue(scanner, others.Append(target).ToList());
        return ((IEnumerable<FileSystemJunk>)typeof(CommonDriveJunkScanner).GetMethod("FindJunkRecursively", Instance)!
            .Invoke(scanner, [_root, target, 0])!).ToArray();
    }

    [Fact]
    public void RuntimeInventory()
    {
        var types = ReflectionTools.GetTypesImplementingBase<IJunkCreator>([typeof(IJunkCreator).Assembly])
            .OrderBy(t => t.Name, StringComparer.Ordinal).ToArray();
        foreach (var type in types)
        {
            output.WriteLine(type.FullName!);
            Assert.IsAssignableFrom<IJunkCreator>(Activator.CreateInstance(type));
        }

        string[] finders =
        [
            "AppCompatFlagScanner", "AudioPolicyConfigScanner", "ComScanner", "CommonDriveJunkScanner",
            "DebugTracingScanner", "EventLogScanner", "FirewallRuleScanner", "HeapLeakDetectionScanner",
            "InstallLocationScanner", "InstallerFoldersScanner", "PrefetchScanner", "RegisteredApplicationsFinder",
            "ShortcutJunk", "SoftwareRegKeyScanner", "SpecificUninstallerKindScanner", "StartupJunk", "TracingScanner",
            "UninstallerKeySearcher", "UninstallerLocationScanner", "UserAssistScanner", "WerScanner"
        ];
        Assert.Equal(finders, types.Where(t => t.Namespace!.StartsWith("UninstallTools.Junk.Finders.")).Select(t => t.Name));
        Assert.Equal(new[] { "ProgramFilesOrphans", "SteamFactory" },
            types.Where(t => !t.Namespace!.StartsWith("UninstallTools.Junk.Finders.")).Select(t => t.Name));
    }

    [Fact]
    public void KnownTruth_NameRecognitionAndSelection()
    {
        (string product, string folder, bool owned)[] cases =
        [
            ("Orbit Studio", "Orbit Studio", true), ("Orbit Studio", "ORBIT_STUDIO", true),
            ("Orbit Studio 2.4", "Orbit Studio", true), ("Orbit Studio 2.4", "Orbit Studio 2.4", true),
            ("轻舟笔记", "轻舟笔记", true), ("云笺", "云笺", true),
            ("Northwind Orbit Studio", "Orbit Studio", true), ("Orbit.Tools", "Orbit.Tools", true),
            ("Orbit Studio", "Orbit Studio Pro", false), ("Orbit Studio", "Orbit StudioX", false),
            ("Orbit Studio", "Orbit Studi0", false), ("Orbit Studio", "Orbit Studio.old", false),
            ("Orbit Studio 2.4", "Orbit Studio 2.5", false), ("Orbit Studio", "MyOrbit Studio", false),
            ("轻舟笔记", "轻舟笔记本", false), ("轻舟笔记", "轻舟日记", false),
            ("Northwind Orbit Studio", "Northwind", false), ("Northwind Orbit Studio", "Northwinds Orbit Studio", false),
            ("Orbit Studio Helper", "Orbit Studio", false), ("Orbit Studio", "Orbit", false),
            ("Orbit Studio", "Orbit Studio 2", false), ("Orbit Studio", "Other Vendor", false)
        ];
        var tp = 0;
        var fp = 0;
        var high = 0;
        foreach (var (product, folder, owned) in cases)
        {
            var path = Dir(folder);
            var results = Scan(App(product)).Where(x => x.Path.FullName == path).ToArray();
            if (results.Length != 0)
            {
                if (owned) tp++;
                else fp++;
            }
            if (results.Any(High)) high++;
            output.WriteLine($"{product} / {folder} expected={owned} detected={results.Length} high={results.Any(High)}");
        }
        output.WriteLine($"TP={tp}, FP={fp}, FN={cases.Count(c => c.owned) - tp}, TN={cases.Count(c => !c.owned) - fp}, high={high}");
        Assert.Equal(cases.Count(c => c.owned), tp);
        Assert.Equal(0, fp);
        Assert.Equal(0, high);
    }

    [Theory]
    [InlineData(@"C:\Apps\Orbit", @"C:\Apps\OrbitPro", false)]
    [InlineData(@"C:\Apps\Orbit\", @"C:\APPS\Orbit", true)]
    [InlineData(@"C:\Apps\Orbit", @"C:\Apps\Orbit\Plugins", true)]
    [InlineData(@"C:\Apps\Orbit\Plugins", @"C:\Apps\Orbit", true)]
    [InlineData(@"C:\Apps\Orbit", @"C:/Apps/Orbit/Helper", true)]
    public void SharedDirectoryBoundary(string candidate, string other, bool shared) =>
        Assert.Equal(shared, JunkCreatorBase.CheckIfDirIsStillUsed(candidate, [other]));

    [Fact]
    public void SameProductTwoVersionsAndSimilarPublishers()
    {
        Dir("Orbit Studio");
        Dir(@"Northwind\Orbit Studio");
        Dir(@"Northwind Labs\Orbit Studio");
        Dir(@"North\Orbit Studio");
        var target = App("Orbit Studio 2.4");
        var items = Scan(target, App("Orbit Studio 2.5", publisher: "Northwind Labs"));
        Assert.Contains(items, i => i.Path.FullName.EndsWith(@"Northwind\Orbit Studio") &&
            i.Confidence.Contains(ConfidenceRecords.CompanyNameMatch));
        Assert.DoesNotContain(items, High);
        Assert.DoesNotContain(items, i => i.Path.FullName.Contains("Northwind Labs"));
        Assert.DoesNotContain(items, i => i.Path.FullName.Contains(@"North\") &&
            i.Confidence.Contains(ConfidenceRecords.CompanyNameMatch));
    }

    [Fact]
    public void DirectorySharedWithAnotherUninstallerCannotBeHigh()
    {
        var root = Dir("Orbit Studio");
        var other = App("Satellite");
        other.UninstallerLocation = Dir(@"Orbit Studio\bootstrap");
        var target = App(path: root);
        var scanner = new InstallLocationScanner();
        scanner.Setup([target, other]);
        Assert.DoesNotContain(scanner.FindJunk(target), High);
    }

    [Fact]
    public void UnrelatedInstallShieldParentAndSharedUninstallerFileAreNotHigh()
    {
        var shared = Dir("Shared");
        var exe = Path.Combine(shared, "setup.exe");
        File.WriteAllText(exe, "sample");
        var app = App(path: Dir("Orbit Studio"));
        app.UninstallerKind = UninstallerType.InstallShield;
        app.UninstallerFullFilename = exe;
        var other = App("Satellite");
        other.UninstallerFullFilename = exe;
        var scanner = new SpecificUninstallerKindScanner();
        scanner.Setup([app, other]);
        Assert.DoesNotContain(scanner.FindJunk(app), High);
        app.UninstallerKind = UninstallerType.InnoSetup;
        Assert.DoesNotContain(scanner.FindJunk(app), High);
    }

    [Fact]
    public void OrphansCannotIncludeLiveAncestorsOrRecommendNonemptyFolders()
    {
        var live = Dir(@"Northwind\Orbit Studio");
        var parent = Path.GetDirectoryName(live)!;
        var data = Dir("Offline Notes");
        File.WriteAllText(Path.Combine(data, "private.txt"), "keep");
        var empty = Dir("Vacant");
        var scanner = new ProgramFilesOrphans();
        scanner.Setup([App(path: live)]);
        typeof(ProgramFilesOrphans).GetField("_programFilesDirectories", Instance)!
            .SetValue(scanner, new List<DirectoryInfo> { _root });
        var results = scanner.FindAllJunk().OfType<FileSystemJunk>().ToArray();
        Assert.Contains(results, x => x.Path.FullName == empty);
        Assert.DoesNotContain(results, x => x.Path.FullName == parent || x.Path.FullName == live);
        Assert.DoesNotContain(results, x => x.Path.FullName == data && High(x));
    }

    [Fact]
    public void MergeUsesRegistryIdentityAndNotDisplayText()
    {
        var app = App();
        var key = @"HKEY_CURRENT_USER\Software\" + Guid.NewGuid().ToString("N");
        var one = new RegistryValueJunk(key, "one", app, null) { DisplayValueName = "alias" };
        var two = new RegistryValueJunk(key, "two", app, null) { DisplayValueName = "alias" };
        var same = new RegistryValueJunk(key, "ONE", app, null) { DisplayValueName = "different" };
        var plain = new RegistryKeyJunk(key + " => alias", app, null);
        Assert.Equal(3, Merge(one, two, plain).Length);
        Assert.Single(Merge(one, same));
    }

    [Fact]
    public void MergeCannotOutvoteRiskOrMutateFactoryEvidence()
    {
        var app = App();
        var path = new DirectoryInfo(Dir("Shared"));
        var one = new FileSystemJunk(path, app, null);
        var two = new FileSystemJunk(path, app, new InstallLocationScanner());
        Add(one, ConfidenceRecords.DirectoryStillUsed);
        Add(two, ConfidenceRecords.ExplicitConnection);
        Add(two, ConfidenceRecords.ProductNamePerfectMatch);
        Add(two, ConfidenceRecords.AllSubdirsMatched);
        var merged = Assert.Single(Merge(one, two, two));
        Assert.False(High(merged));
        Assert.Single(one.Confidence);
        Assert.False(High(Assert.Single(Merge(two, one))));
    }

    [Fact]
    public void EmptyAndNumericEvidenceAreSafe()
    {
        var item = new RegistryKeyJunk(@"HKCU\Software\Sample", App(), null);
        Assert.Equal("", item.Confidence.GetWorstOffender());
        var numeric = new ConfidenceRecord(2);
        Assert.Equal(new ConfidenceRecord(2).GetHashCode(), numeric.GetHashCode());
        Add(item, numeric);
        Add(item, numeric);
        Assert.Single(item.Confidence);
    }

    [Theory]
    [InlineData("steam://rungameid/73", true)]
    [InlineData("\"C:\\Steam\\steam.exe\" -applaunch 73 -novid", true)]
    [InlineData("steam://rungameid/730", false)]
    [InlineData("steam://rungameid/999?other=73", false)]
    [InlineData(@"C:\Steam\logs\73\app.exe", false)]
    [InlineData(@"C:\Steam\other.exe -applaunch 73", false)]
    public void SteamNeedsAnActualLaunchId(string command, bool match) =>
        Assert.Equal(match, ShortcutJunk.MatchesSteamAppId(command, "73"));

    [Fact]
    public void PrivateInstallationAndUninstallerRetainPositiveEvidence()
    {
        var root = Dir("Orbit Studio");
        var app = App(path: root);
        var exe = Path.Combine(root, "unins000.exe");
        File.WriteAllText(exe, "fixture, never executed");
        app.UninstallerKind = UninstallerType.InnoSetup;
        app.UninstallerFullFilename = exe;
        var sibling = App("Orbit Studio Pro", Dir("Orbit Studio Pro"));
        var install = new InstallLocationScanner();
        var uninstaller = new SpecificUninstallerKindScanner();
        var location = new UninstallerLocationScanner();
        foreach (var scanner in new JunkCreatorBase[] { install, uninstaller, location })
            scanner.Setup([app, sibling]);
        typeof(UninstallerLocationScanner).GetField("_allProgramFiles", Instance)!.SetValue(location, new[] { _root.FullName });
        Assert.True(High(Assert.Single(install.FindJunk(app))));
        Assert.True(High(Assert.Single(uninstaller.FindJunk(app))));
        Assert.True(High(Assert.Single(location.FindJunk(app))));
        Assert.Equal("fixture, never executed", File.ReadAllText(exe));
        app.UninstallerLocation = Dir("Another Vendor");
        Assert.Empty(location.FindJunk(app));
    }

    [Fact]
    public void LongProductWithUserDataAndSameNamedSoftwareKeyRemainVisibleForReview()
    {
        const string name = "OpenUninstall V2 Fixture";
        var folder = Dir(name);
        var file = Path.Combine(Dir(name + @"\缓存目录"), "用户数据.dat");
        File.WriteAllText(file, "retain");
        var entry = App(name, publisher: "");
        var candidate = Assert.Single(Scan(entry));
        Assert.Equal(folder, candidate.Path.FullName);
        Assert.False(High(candidate));
        Assert.Equal("retain", File.ReadAllText(file));

        var scanner = new SoftwareRegKeyScanner();
        scanner.Setup([entry]);
        var getEvidence = typeof(SoftwareRegKeyScanner).GetMethod("GetNameEvidence", Instance)!;
        List<ConfidenceRecord> Evidence(string key) => (List<ConfidenceRecord>)getEvidence.Invoke(scanner,
            [key, @"HKEY_CURRENT_USER\SOFTWARE", 0, entry])!;
        Assert.Contains(ConfidenceRecords.ProductNamePerfectMatch, Evidence(name));
        Assert.Empty(Evidence(name + " Tools"));
        scanner.Setup([entry, App(name + " 3.1")]);
        Assert.Empty(Evidence(name));
    }

    [Fact]
    public void AdditionalJunkRequiresOwnerAndPrivatePathAndNeverExecutes()
    {
        var app = App("Scoop", Dir("Scoop"));
        var other = App("Sample", Dir(@"Shared\apps\Sample"));
        var privateFolder = new DirectoryInfo(Dir("ScoopGlobal"));
        var file = new FileSystemJunk(privateFolder, app, null);
        Add(file, ConfidenceRecords.ExplicitConnection);
        var extras = (List<IJunkResult>)typeof(ApplicationUninstallerEntry).GetField("AdditionalJunk", Instance)!.GetValue(app)!;
        extras.AddRange([
            file,
            new FileSystemJunk(new DirectoryInfo(Dir("Shared")), app, null),
            new FileSystemJunk(new DirectoryInfo(Dir("Unrelated")), other, null),
            new RegistryKeyJunk(@"HKEY_CURRENT_USER\Software\Other", app, null),
            new RunProcessJunk(app, null, new ProcessStartCommand(Path.Combine(_root.FullName, "never.exe")), "sample")
        ]);
        var method = typeof(JunkManager).GetMethod("AdditionalResults", Static)!;
        var result = Assert.Single((IEnumerable<IJunkResult>)method.Invoke(null, [app, new[] { app, other }])!);
        Assert.Equal(privateFolder.FullName, result.GetDisplayName());
        Assert.False(High(result));
        Assert.True(High(file));
        Assert.Single(file.Confidence);
    }

    [Fact]
    public void DuplicateResourceAcrossApplicationsPreservesBothOwnersAndDowngradesBoth()
    {
        var root = new DirectoryInfo(Dir("Shared"));
        var one = new FileSystemJunk(root, App(), null);
        var two = new FileSystemJunk(root, App("Other"), null);
        Add(one, ConfidenceRecords.ExplicitConnection);
        Add(two, ConfidenceRecords.ExplicitConnection);
        var results = Merge(one, two, one);
        Assert.Equal(2, results.Length);
        Assert.All(results, item => Assert.Equal(ConfidenceLevel.Bad, item.Confidence.GetConfidence()));
        Assert.True(High(one));
        Assert.True(High(two));
    }

    [Fact]
    public void RegistryPathTruthIncludesPrefixCollisionsOtherDrivesAndTraversal()
    {
        var app = App(path: Dir("Orbit Studio"));
        var scanner = new AppCompatFlagScanner();
        scanner.Setup([app]);
        bool Owns(string? path) => (bool)typeof(JunkCreatorBase).GetMethod("OwnsPath", Instance)!
            .Invoke(scanner, [app, path, false])!;
        var root = app.InstallLocation!;
        var exe = Path.Combine(root, "程序.exe");
        (string path, bool owned)[] truth =
        [
            (exe, true), (exe.ToUpperInvariant(), true), (exe.Replace('\\', '/'), true), ('"' + exe + '"', true),
            (root, false), (root + @"X\程序.exe", false), (root + @" Pro\程序.exe", false),
            (root + @"\..\Other\程序.exe", false), (root + @"\程序.exe:stream", false),
            ((root[0] == 'Z' ? "Y" : "Z") + exe[1..], false), (exe[3..], false),
            (@"\\?\" + exe, false), (@"\\server\share\程序.exe", false), (root + @"\*\程序.exe", false)
        ];
        foreach (var (path, owned) in truth)
            Assert.Equal(owned, Owns(path));

        var audio = typeof(AudioPolicyConfigScanner).GetMethod("GetExecutablePath", Static)!;
        var rule = typeof(FirewallRuleScanner).GetMethod("GetApplication", Static)!;
        Assert.True(Owns((string?)audio.Invoke(null, [@"\??\" + exe + "%b{fixture}"])));
        Assert.False(Owns((string?)audio.Invoke(null, [@"\Device\HarddiskVolume3\" + exe[3..]])));
        Assert.True(Owns((string?)rule.Invoke(null, ["v2|App=" + exe + "|Action=Allow|"])));
        Assert.False(Owns((string?)rule.Invoke(null, ["v2|App=" + exe + "|App=elsewhere|"])));
        Assert.False(Owns((string?)rule.Invoke(null, ["v2|OtherApp=" + exe + "|"])));
        scanner.Setup([app, App("Other", root)]);
        Assert.False(Owns(exe));
    }

    [Theory]
    [InlineData(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Uninstall\Orbit", true)]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Orbit", true)]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\", false)]
    [InlineData(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Uninstall\Orbit\Child", false)]
    [InlineData(@"HKEY_CURRENT_USER\Software\Other", false)]
    public void UninstallKeyMustBeOneProductLeaf(string path, bool valid) =>
        Assert.Equal(valid, (bool)typeof(UninstallerKeySearcher).GetMethod("IsUninstallKey", Static)!.Invoke(null, [path])!);

    [Theory]
    [InlineData(@"Software\Northwind\Orbit Studio\Capabilities", true)]
    [InlineData(@"C:\Software\Northwind\Capabilities", false)]
    [InlineData(@"Software\..\Windows\Capabilities", false)]
    [InlineData(@"Software\Northwind\Capabilities\Other", false)]
    [InlineData(@"Software\Northwind/Other\Capabilities", false)]
    public void RegisteredApplicationRequiresScopedCapabilities(string path, bool valid) =>
        Assert.Equal(valid, (bool)typeof(RegisteredApplicationsFinder).GetMethod("IsCapabilitiesPath", Static)!.Invoke(null, [path])!);

    [Fact]
    public void ComDoesNotCrossHivesOrTypeLibVersions()
    {
        var target = App(path: Dir("Orbit Studio"));
        var scanner = new ComScanner();
        typeof(JunkCreatorBase).GetProperty("AllUninstallers", Instance)!.SetValue(scanner, new[] { target });
        var servers = (List<(string, string)>)typeof(ComScanner).GetField("_servers", Instance)!.GetValue(scanner)!;
        var guid = Guid.NewGuid().ToString("B");
        var match = @"HKEY_CURRENT_USER\SOFTWARE\Classes\TypeLib\" + guid + @"\1.0\0\win32";
        servers.Add((match, target.InstallLocation + @"\orbit.dll"));
        servers.Add((match.Replace("1.0", "2.0"), target.InstallLocation + @" Pro\orbit.dll"));
        servers.Add((match.Replace("CURRENT_USER", "LOCAL_MACHINE"), Dir("Another") + @"\orbit.dll"));
        var found = Assert.Single(scanner.FindJunk(target));
        Assert.Equal(match, found.GetDisplayName());
        Assert.False(High(found));
        File.WriteAllText(Path.Combine(target.InstallLocation!, "orbit.dll"), "live");
        Assert.Empty(scanner.FindJunk(target));
    }

    [Fact]
    public void ExecutableBasenameCachesAreManualAndRejectSharedNames()
    {
        var app = App(path: Dir("Orbit Studio"));
        var other = App("Other", Dir("Other"));
        var sorted = typeof(ApplicationUninstallerEntry).GetProperty("SortedExecutables", Instance)!;
        sorted.SetValue(app, new[] { app.InstallLocation + @"\Orbit_App.exe" });
        sorted.SetValue(other, new[] { other.InstallLocation + @"\ORBIT_APP.exe" });
        var report = Dir("AppCrash_Orbit_App.exe_fixture");
        var prefix = Dir("AppCrash_Orbit_fixture");
        var longer = Dir("AppCrash_Orbit_App.exe2_fixture");
        var prefetch = Path.Combine(_root.FullName, "ORBIT_APP.EXE-01234567.pf");
        File.WriteAllText(prefetch, "keep");
        var wer = new WerScanner();
        var pf = new PrefetchScanner();
        var heap = new HeapLeakDetectionScanner();
        typeof(WerScanner).GetField("_werReportPaths", Instance)!.SetValue(wer, new[] { report, prefix, longer });
        typeof(PrefetchScanner).GetField("_pfFiles", Instance)!.SetValue(pf, new[] { prefetch }.ToLookup(_ => "orbit_app.exe"));
        typeof(HeapLeakDetectionScanner).GetField("_lookup", Instance)!.SetValue(heap,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Orbit_App.exe"] = "Orbit_App.exe" });

        foreach (var scanner in new JunkCreatorBase[] { wer, pf, heap })
        {
            var all = typeof(JunkCreatorBase).GetProperty("AllUninstallers", Instance)!;
            all.SetValue(scanner, new[] { app });
            var hit = Assert.Single(scanner.FindJunk(app));
            Assert.False(High(hit));
            if (scanner == wer) Assert.Equal(report, hit.GetDisplayName());
            all.SetValue(scanner, new[] { app, other });
            Assert.Empty(scanner.FindJunk(app));
        }
    }

    public sealed class SetupFailure : JunkCreatorBase
    {
        public override void Setup(ICollection<ApplicationUninstallerEntry> all) =>
            throw new InvalidOperationException("Synthetic setup failure");
        public override IEnumerable<IJunkResult> FindJunk(ApplicationUninstallerEntry target) =>
            throw new InvalidOperationException("Should not run");
        public override string CategoryName => "test";
    }

    public sealed class PartialFailure : JunkCreatorBase
    {
        public override IEnumerable<IJunkResult> FindJunk(ApplicationUninstallerEntry target)
        {
            yield return new RegistryKeyJunk(@"HKEY_CURRENT_USER\Software\Partial", target, this);
            throw new IOException("Synthetic mid-enumeration failure");
        }
        public override string CategoryName => "test";
    }

    [Fact]
    public void ScannerFailureDropsPartialOutputAndKeepsUnrelatedScannerAndFactoryResults()
    {
        var target = App(path: Dir("Orbit Studio"));
        var extras = (List<IJunkResult>)typeof(ApplicationUninstallerEntry).GetField("AdditionalJunk", Instance)!.GetValue(target)!;
        var extra = new FileSystemJunk(new DirectoryInfo(Dir("OtherData")), target, null);
        extras.Add(extra);
        var run = typeof(JunkManager).GetMethod("RunScanners", Static)!;
        Type[] scanners = [typeof(SetupFailure), typeof(PartialFailure), typeof(InstallLocationScanner)];
        var apps = new[] { target };
        var items = ((IEnumerable<IJunkResult>)run.Invoke(null, [scanners, apps, apps, null])!).ToArray();
        Assert.Equal(2, items.Length);
        Assert.All(items, item => Assert.IsType<FileSystemJunk>(item));
        Assert.Contains(items, item => item.GetDisplayName() == target.InstallLocation && High(item));
        Assert.Contains(items, item => item.GetDisplayName() == extra.GetDisplayName() && !High(item));
        Assert.True(extra.Confidence.IsEmpty);
    }

    [Fact]
    public void ReparseRootAndAncestorsAreSkippedByDriveScans()
    {
        var outside = Dir(@"Redirected\Orbit Studio");
        var payload = Path.Combine(outside, "keep.txt");
        File.WriteAllText(payload, "untouched");
        var link = Path.Combine(_root.FullName, "ScanRoot");
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/d /c mklink /J ScanRoot Redirected")
        {
            WorkingDirectory = _root.FullName, UseShellExecute = false, CreateNoWindow = true
        };
        using var process = System.Diagnostics.Process.Start(start)!;
        Assert.True(process.WaitForExit(5000));
        Assert.Equal(0, process.ExitCode);
        try
        {
            var target = App(path: Path.Combine(link, "Orbit Studio"));
            var install = new InstallLocationScanner();
            install.Setup([target]);
            Assert.Empty(install.FindJunk(target));
            var scanner = new CommonDriveJunkScanner();
            var recurse = typeof(CommonDriveJunkScanner).GetMethod("FindJunkRecursively", Instance)!;
            Assert.Empty((IEnumerable<FileSystemJunk>)recurse.Invoke(scanner, [new DirectoryInfo(link), target, 0])!);
            var orphans = new ProgramFilesOrphans();
            orphans.Setup([]);
            typeof(ProgramFilesOrphans).GetField("_programFilesDirectories", Instance)!
                .SetValue(orphans, new List<DirectoryInfo> { new(link) });
            Assert.Empty(orphans.FindAllJunk());
            Assert.Equal("untouched", File.ReadAllText(payload));
        }
        finally
        {
            Directory.Delete(link, false);
        }
    }

    [Fact]
    public void StartupUsesTheTargetCommandAndRejectsASharedTree()
    {
        var app = App(path: Dir("Orbit Studio"));
        var folder = Dir("Startup");
        var type = typeof(UninstallTools.Startup.Normal.StartupEntry);
        var pointType = type.Assembly.GetType("UninstallTools.Startup.Normal.StartupPointData")!;
        var point = Activator.CreateInstance(pointType, false, false, false, false, "Fixture", folder)!;
        var ctor = Assert.Single(type.GetConstructors(Instance));
        UninstallTools.Startup.StartupEntryBase Entry(string name, string root)
        {
            var file = Path.Combine(root, "sample.exe");
            StartupIdentityTests.WriteLink(Path.Combine(folder, name), file);
            return (UninstallTools.Startup.StartupEntryBase)ctor.Invoke([point, name, file]);
        }
        app.StartupEntries = [Entry("owned.lnk", app.InstallLocation!), Entry("other.lnk", Dir("Orbit Studio Pro"))];
        var scanner = new StartupJunk();
        scanner.Setup([app]);
        var found = Assert.IsType<StartupJunkNode>(Assert.Single(scanner.FindJunk(app)));
        Assert.Equal("owned.lnk", found.Entry.EntryLongName);
        Assert.False(High(found));
        scanner.Setup([app, App("Other", app.InstallLocation)]);
        Assert.Empty(scanner.FindJunk(app));
    }

    [Fact]
    public void UserAssistHandlesAllFourGuidKeysAndPreservesUnicodePaths()
    {
        var keys = (IEnumerable<string>)typeof(UserAssistScanner).GetField("UserAssistGuids", Static)!.GetValue(null)!;
        Assert.Equal(4, keys.Select(Guid.Parse).Distinct().Count());
        var rot = typeof(UserAssistScanner).GetMethod("Rot13", Static)!;
        string Encode(string s) => (string)rot.Invoke(null, [s])!;
        const string original = @"C:\Apps\中文\Orbit.exe";
        Assert.Equal(@"P:\Nccf\中文\Beovg.rkr", Encode(original));
        Assert.Equal(original, Encode(Encode(original)));
    }

    [Fact]
    public void EventSourcesInstallerFoldersAndTracingRequireExactScope()
    {
        var target = App(path: Dir("Orbit Studio"));
        var other = Dir("Orbit Studio Pro");
        var events = new EventLogScanner();
        var folders = new InstallerFoldersScanner();
        events.Setup([target]);
        folders.Setup([target]);
        var check = typeof(EventLogScanner).GetMethod("OwnsMessageFiles", Instance)!;
        var exe = Path.Combine(target.InstallLocation!, "app.exe");
        var dll = Path.Combine(target.InstallLocation!, "app.dll");
        Assert.True((bool)check.Invoke(events, [target, exe + ";" + dll])!);
        Assert.False((bool)check.Invoke(events, [target, exe + ";" + Path.Combine(other, "other.dll")])!);
        var owns = typeof(JunkCreatorBase).GetMethod("OwnsPath", Instance)!;
        Assert.True((bool)owns.Invoke(folders, [target, target.InstallLocation + "\\", true])!);
        Assert.False((bool)owns.Invoke(folders, [target, other, true])!);
        folders.Setup([target, App("Other", Path.Combine(target.InstallLocation!, "Other"))]);
        Assert.False((bool)owns.Invoke(folders, [target, target.InstallLocation, true])!);
        var trace = typeof(TracingScanner).GetMethod("TraceName", Static)!;
        Assert.Equal("Orbit_App", trace.Invoke(null, ["Orbit_App_rasapi32"]));
        Assert.Equal("Orbit_App", trace.Invoke(null, ["Orbit_App_RASMANCS"]));
        Assert.Null(trace.Invoke(null, ["Orbit_App_RASMANCS_BAK"]));
        Assert.Null(trace.Invoke(null, ["Orbit_App_Internal"]));
    }
}

using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using OpenUninstall.Core;
using UninstallTools;
using UninstallTools.Junk;
using UninstallTools.Junk.Confidence;
using UninstallTools.Junk.Containers;
using UninstallTools.Junk.Finders.Misc;
using UninstallTools.Startup.Normal;
using Xunit;

namespace OpenUninstall.Tests;

public sealed class StartupIdentityTests : IDisposable
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly TestEnvironment _env = new();
    private readonly string _name = "Launch_" + Guid.NewGuid().ToString("N");
    private readonly ApplicationUninstallerEntry _app;
    private readonly StartupJunk _scanner = new();
    private readonly string _folder;
    private string FilePath => Path.Combine(_folder, _name + ".lnk");
    private string Target => Path.Combine(_app.InstallLocation, "sample.exe");
    private string Other => Path.Combine(_app.InstallLocation + " Pro", "sample.exe");
    private string Command => $"\"{Target}\" --quiet";
    private string KeyPath => _env.RegistryRoot + @"\Run";
    private RegistryKey Run() => Registry.CurrentUser.CreateSubKey(_env.SandboxSubKey + @"\Run");

    public StartupIdentityTests()
    {
        _folder = Directory.CreateDirectory(Path.Combine(SafetyGate.SandboxDir, "Startup")).FullName;
        _app = new ApplicationUninstallerEntry
        {
            DisplayName = _name,
            InstallLocation = Directory.CreateDirectory(Path.Combine(SafetyGate.SandboxDir, "Orbit Studio")).FullName
        };
        _scanner.Setup([_app]);
    }

    public void Dispose() => _env.Dispose();

    internal static void WriteLink(string path, string target, string arguments = "")
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
        try
        {
            dynamic link = shell.CreateShortcut(path);
            try
            {
                link.TargetPath = target;
                link.Arguments = arguments;
                link.Save();
            }
            finally { Marshal.FinalReleaseComObject(link); }
        }
        finally { Marshal.FinalReleaseComObject(shell); }
    }

    private object Point(bool registry, bool runOnce = false)
    {
        var pointType = typeof(StartupEntry).Assembly.GetType("UninstallTools.Startup.Normal.StartupPointData")!;
        return Activator.CreateInstance(pointType, false, registry, runOnce, false, "Fixture", registry ? KeyPath : _folder)!;
    }

    private void Entry(bool registry, string command)
    {
        var ctor = Assert.Single(typeof(StartupEntry).GetConstructors(Instance));
        var entry = (StartupEntry)ctor.Invoke([Point(registry), registry ? _name : Path.GetFileName(FilePath), command]);
        _app.StartupEntries = [entry];
    }

    private StartupJunkNode Scan(bool registry)
    {
        if (registry)
        {
            using var key = Run();
            key.SetValue(_name, Command);
        }
        else WriteLink(FilePath, Target, "--quiet");
        Entry(registry, registry ? Command : Target);
        return Assert.IsType<StartupJunkNode>(Assert.Single(_scanner.FindJunk(_app)));
    }

    private static (JunkItemDto Item, string Key) Map(IJunkResult raw)
    {
        var method = typeof(BcuEngineService).GetMethod("MapJunkDto", BindingFlags.Static | BindingFlags.NonPublic)!;
        object?[] args = [raw, Array.Empty<(string, string)>(), new HashSet<string>(), new HashSet<string>(),
            new HashSet<string>(), false, null];
        return (Assert.IsType<JunkItemDto>(method.Invoke(null, args)), Assert.IsType<string>(args[^1]));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void ReplacementBeforeResidualScanIsNotTheOriginalStartup(bool registry, bool argumentsOnly)
    {
        var original = Scan(registry);
        var destination = argumentsOnly ? Target : Other;
        if (registry)
        {
            using var key = Run();
            key.SetValue(_name, $"\"{destination}\" --new");
        }
        else
        {
            var stamp = File.GetLastWriteTimeUtc(FilePath);
            WriteLink(FilePath, destination, "--new");
            File.SetLastWriteTimeUtc(FilePath, stamp);
        }
        Assert.Empty(_scanner.FindJunk(_app));
        Assert.False(original.Entry.StillExists());
    }

    [Fact]
    public void SameExpandedCommandWithDifferentRawValueOrKindIsRejected()
    {
        using var key = Run();
        var raw = Command.Replace(Path.GetTempPath(), @"%TEMP%\", StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(raw, Command);
        key.SetValue(_name, raw, RegistryValueKind.ExpandString);
        Entry(true, Command);
        Assert.Single(_scanner.FindJunk(_app));
        key.SetValue(_name, Command, RegistryValueKind.ExpandString);
        Assert.Empty(_scanner.FindJunk(_app));
        Entry(true, Command);
        Assert.Single(_scanner.FindJunk(_app));
        key.SetValue(_name, Command, RegistryValueKind.String);
        Assert.Empty(_scanner.FindJunk(_app));
    }

    [Fact]
    public void AmbiguousUnquotedExecutableIsNotDirectOwnership()
    {
        using var key = Run();
        key.SetValue(_name, Target + " --quiet");
        Entry(true, Target + " --quiet");
        Assert.Empty(_scanner.FindJunk(_app));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MentioningTheAppOnlyInArgumentsCannotProveOwnership(bool registry)
    {
        var command = $"\"{Other}\" \"{Target}\"";
        if (registry)
        {
            using var key = Run();
            key.SetValue(_name, command);
        }
        else WriteLink(FilePath, Other, $"\"{Target}\"");
        Entry(registry, registry ? command : Other);
        var entry = Assert.IsType<StartupEntry>(Assert.Single(_app.StartupEntries));
        Assert.True(entry.StillExists());
        Assert.Empty(_scanner.FindJunk(_app));
        var node = new StartupJunkNode(entry, _app, _scanner);
        var item = BcuEngineService.Observe(Map(node).Item, node);
        Assert.False(item.SafetyAllowed);
        Assert.Empty(item.Observation);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ObservationCannotAdoptChangedContentAndCleanupRechecksIdentity(bool registry)
    {
        var node = Scan(registry);
        var dto = Map(node).Item;
        var live = new BcuEngineService.LiveOwnership([]);
        Assert.Null(live.Reject(dto, node, false));
        var observed = BcuEngineService.Observe(dto, node);
        Assert.True(observed.SafetyAllowed, observed.SafetyReason);
        Assert.False(observed.DefaultChecked);
        Assert.Equal(registry ? Fingerprint.Json(RegBackupService.CaptureSingleValue(KeyPath, _name)) :
            Fingerprint.Tree(FilePath, false), observed.Observation);
        Assert.Null(live.Reject(observed, node, false));
        Assert.NotNull(live.Reject(observed with { Observation = new string('0', 64) }, node, false));
        if (registry)
        {
            using var key = Run();
            key.SetValue(_name, $"\"{Other}\" \"{Target}\"");
        }
        else WriteLink(FilePath, Other, $"\"{Target}\"");
        var late = BcuEngineService.Observe(dto, node);
        Assert.False(late.SafetyAllowed);
        Assert.Empty(late.Observation);
        Assert.NotNull(live.Reject(observed, node, false));
        var replacement = registry ? Fingerprint.Json(RegBackupService.CaptureSingleValue(KeyPath, _name)) :
            Fingerprint.Tree(FilePath, false);
        Assert.NotEqual(observed.Observation, replacement);
        Assert.NotNull(live.Reject(observed with { Observation = replacement }, node, false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FactoryBindsOriginalDataAndFailsClosedOnInvalidReplacement(bool registry)
    {
        using var key = Run();
        if (registry) key.SetValue(_name, Command);
        else WriteLink(FilePath, Target);
        var method = typeof(StartupEntryFactory).GetMethod(registry ? "GetRegStartupItems" : "GetDriveStartupItems",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var items = (IEnumerable<StartupEntry>)method.Invoke(null, [Point(registry, runOnce: registry)])!;
        var original = Assert.Single(items);
        Assert.Equal(Target, original.CommandFilePath);
        _app.StartupEntries = [original];
        var node = Assert.Single(_scanner.FindJunk(_app));
        var dto = BcuEngineService.Observe(Map(node).Item, node);
        Assert.True(dto.SafetyAllowed, dto.SafetyReason);
        Assert.False(dto.DefaultChecked);
        Assert.Equal(registry ? 1 : 6, dto.ConfidenceScore);
        if (registry) key.SetValue(_name, 1, RegistryValueKind.DWord);
        else File.WriteAllText(FilePath, "invalid");
        Assert.Empty(_scanner.FindJunk(_app));
        Assert.NotNull(new BcuEngineService.LiveOwnership([]).Reject(dto, node, false));
    }

    [Fact]
    public void ShellLinksInBothStartupFoldersAreReservedEvenIfTheOriginalDisappears()
    {
        var startup = Scan(false);
        var common = Directory.CreateDirectory(Path.Combine(SafetyGate.SandboxDir, "Common Startup")).FullName;
        var adjacent = Directory.CreateDirectory(_folder + "Plus").FullName;
        var commonLink = Path.Combine(common, _name + ".lnk");
        var regularLink = Path.Combine(adjacent, _name + ".lnk");
        WriteLink(commonLink, Target);
        WriteLink(regularLink, Target);
        var scan = new ShortcutJunk();
        var resolve = typeof(ShortcutJunk).GetMethod("ResolveShortcuts", BindingFlags.Static | BindingFlags.NonPublic)!;
        var links = typeof(ShortcutJunk).GetField("_links", Instance)!;
        FileSystemJunk[] Generic()
        {
            string[] files = [FilePath, commonLink, regularLink, regularLink.ToUpperInvariant()];
            links.SetValue(scan, resolve.Invoke(null, [files, _folder, common]));
            return scan.FindJunk(_app).OfType<FileSystemJunk>().ToArray();
        }
        Assert.Equal(regularLink, Assert.Single(Generic()).Path.FullName);
        var dto = Map(startup).Item;
        Assert.False(dto.DefaultChecked);
        Assert.True(BcuEngineService.ContainsCandidate(dto with { Kind = "dir", Id = "parent", Path = _folder }, dto, startup));
        WriteLink(FilePath, Target, "--replacement");
        Assert.Empty(_scanner.FindJunk(_app));
        Assert.Equal(regularLink, Assert.Single(Generic()).Path.FullName);
    }

    [Fact]
    public void EnvironmentRetargetWithUnchangedRawBytesIsRejected()
    {
        var variable = "OU_" + _name;
        using var key = Run();
        try
        {
            Environment.SetEnvironmentVariable(variable, Target);
            key.SetValue(_name, $"\"%{variable}%\" --quiet", RegistryValueKind.ExpandString);
            Entry(true, Command);
            var node = Assert.Single(_scanner.FindJunk(_app));
            var item = BcuEngineService.Observe(Map(node).Item, node);
            Assert.True(item.SafetyAllowed, item.SafetyReason);
            Environment.SetEnvironmentVariable(variable, Other);
            Assert.Equal(item.Observation, Fingerprint.Json(RegBackupService.CaptureSingleValue(KeyPath, _name)));
            Assert.Empty(_scanner.FindJunk(_app));
            Assert.NotNull(new BcuEngineService.LiveOwnership([]).Reject(item, node, false));
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CleanupRejectsAnUnchangedCommandIfItsInstallTreeIsReclaimed(bool registry)
    {
        var node = Scan(registry);
        var item = BcuEngineService.Observe(Map(node).Item, node);
        var other = new ApplicationUninstallerEntry { DisplayName = "New owner", InstallLocation = _app.InstallLocation };
        Assert.NotNull(new BcuEngineService.LiveOwnership([other]).Reject(item, node, false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GenericAndStartupCandidatesShareOnePhysicalKey(bool registry)
    {
        var startup = Map(Scan(registry));
        IJunkResult alias = registry
            ? new RegistryValueJunk(KeyPath, _name, _app, _scanner)
            : new FileSystemJunk(new FileInfo(FilePath), _app, new ShortcutJunk());
        var generic = Map(alias);
        Assert.Equal(generic.Key, startup.Key, ignoreCase: true);
    }

    [Fact]
    public void WeakerConfidenceLevelWinsEvenWhenItHasMorePoints()
    {
        var startup = Map(Scan(false)).Item;
        var alias = new FileSystemJunk(new FileInfo(FilePath), _app, new ShortcutJunk());
        typeof(ConfidenceCollection).GetMethod("Add", Instance, [typeof(ConfidenceRecord)])!
            .Invoke(alias.Confidence, [ConfidenceRecords.ExplicitConnection]);
        var file = Map(alias).Item;
        Assert.True(file.DefaultChecked);
        Assert.False(startup.DefaultChecked);
        Assert.True(startup.ConfidenceScore > file.ConfidenceScore);
        foreach (var merged in new[] { BcuEngineService.MergeEvidence(startup, file), BcuEngineService.MergeEvidence(file, startup) })
        {
            Assert.False(merged.DefaultChecked);
            Assert.Equal("questionable", merged.Confidence);
            Assert.Equal(startup.ConfidenceScore, merged.ConfidenceScore);
        }
        var blocked = BcuEngineService.MergeEvidence(startup, file with { SafetyAllowed = false, SafetyReason = "blocked" });
        Assert.False(blocked.SafetyAllowed);
        Assert.Equal("blocked", blocked.SafetyReason);
        Assert.False(BcuEngineService.MergeEvidence(startup, file with { AppId = "other" }).SafetyAllowed);
    }
}

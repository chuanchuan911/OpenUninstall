using System.Reflection;
using Microsoft.Win32;
using OpenUninstall.Cli;
using OpenUninstall.Core;
using UninstallTools;
using UninstallTools.Factory;
using UninstallTools.Factory.InfoAdders;
using UninstallTools.Junk.Containers;
using UninstallTools.Uninstaller;
using Xunit;
using static OpenUninstall.Core.BcuEngineService;

namespace OpenUninstall.Tests;

// Only plan resolution, one synthetic registration at a time and in-memory postconditions.
// No installer enumeration, process launch, mutation entry points or named mutex.
public sealed class EngineRecheckTests : IDisposable
{
    private readonly TestEnvironment _test = new();
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static string Root => SafetyGate.SandboxDir;
    private static string Sample(string relative)
    {
        var path = Path.Combine(Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "inert test fixture");
        return path;
    }

    public void Dispose() => _test.Dispose();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SameLengthAndWriteTimeDoNotLetAChangedExecutableReuseConfirmation(bool replace)
    {
        var exe = Sample(@"product\uninstall.exe");
        var app = Registration("Fixture", $"\"{exe}\"", null, Guid.NewGuid());
        var before = BuildPlan(app, false, false);
        Assert.True(before.Allowed, before.Reason);
        var modified = File.GetLastWriteTimeUtc(exe);
        var bytes = File.ReadAllBytes(exe);
        bytes[bytes.Length / 2] ^= 1;
        if (replace) File.Move(exe, exe + ".old");
        File.WriteAllBytes(exe, bytes);
        File.SetLastWriteTimeUtc(exe, modified);
        Assert.Equal(modified, File.GetLastWriteTimeUtc(exe));
        Assert.Equal(bytes.Length, new FileInfo(exe).Length);
        Assert.False(MatchesConfirmedPlan(BuildPlan(app, false, false), before.Token));
    }

    [Fact]
    public void ARegisteredButMissingVendorExecutableIsNotAnActionablePlan()
    {
        var exe = Sample(@"product\gone.exe");
        var app = Registration("Example Editor", $"\"{exe}\"", null, Guid.NewGuid());
        Assert.True(BuildPlan(app, false, false).Allowed);
        File.Delete(exe);
        var plan = BuildPlan(app, false, false);
        Assert.False(plan.Allowed);
        Assert.Empty(plan.Token);
    }

    [Fact]
    public void ExecutableIsProtectedOnlyAcrossDispatchAndStaleBytesAreNeverRun()
    {
        var exe = Sample(@"product\uninstall.exe");
        var observed = ExecutableObservation.Preview(exe);
        using (var held = ExecutableObservation.Acquire(exe, observed))
        {
            Assert.Throws<IOException>(() => File.Move(exe, exe + ".old"));
            Assert.Throws<IOException>(() => File.WriteAllText(exe, "other"));
        }
        File.WriteAllText(exe, "modified inert text");
        Assert.Throws<IOException>(() => JobProcessRunner.RunAndWaitTree(exe, "", TimeSpan.FromSeconds(2),
            allowElevation: false, expectedExecutable: observed));
        File.Move(exe, exe + ".new");
        Assert.False(File.Exists(exe));
    }

    private ApplicationUninstallerEntry Registration(string name, string? standard, string? quiet,
        Guid keyId, bool windowsInstaller = false)
    {
        using var root = Registry.CurrentUser.OpenSubKey(_test.SandboxSubKey, true);
        using var key = root!.CreateSubKey(keyId.ToString("B"));
        key.SetValue("DisplayName", name);
        if (standard != null) key.SetValue("UninstallString", standard);
        if (quiet != null) key.SetValue("QuietUninstallString", quiet);
        if (windowsInstaller) key.SetValue("WindowsInstaller", 1);
        var factory = new RegistryFactory(Array.Empty<Guid>());
        var read = typeof(RegistryFactory).GetMethod("TryCreateFromRegistry", Instance)!;
        return Assert.IsType<ApplicationUninstallerEntry>(read.Invoke(factory, [key, true]));
    }

    [Fact]
    public void RegisteredMsiCannotChangeProductWhenSilent()
    {
        var path = Sample("msiexec.exe");
        var product = Guid.NewGuid();
        var other = Guid.NewGuid();
        var entry = Registration("Example Editor", $"\"{path}\" /I{product:B}",
            $"\"{path}\" /X{other:B} /qn", product, true);
        var quiet = BuildPlan(entry, true, false);
        Assert.False(quiet.Allowed && quiet.Arguments.Contains(other.ToString("B"), StringComparison.OrdinalIgnoreCase),
            $"Silent plan selected another product: {quiet.Command}");
    }

    [Fact]
    public void RegisteredMsiCannotUseAConflictingStandardProductCode()
    {
        var path = Sample("msiexec.exe");
        var product = Guid.NewGuid();
        var other = Guid.NewGuid();
        var entry = Registration("Example Editor", $"\"{path}\" /I{other:B}", null, product, true);
        var standard = BuildPlan(entry, false, false);
        Assert.False(standard.Allowed && standard.Arguments.Contains(other.ToString("B"), StringComparison.OrdinalIgnoreCase),
            $"Standard plan selected another product: {standard.Command}");
    }

    [Fact]
    public void BurnWithoutQuietRegistrationCannotSwitchToAnInferredMsi()
    {
        var bundle = Guid.NewGuid();
        var vendor = Sample($@"Package Cache\{bundle:B}\setup.exe");
        var entry = Registration("Example Suite", $"\"{vendor}\" /uninstall", null, bundle);
        // Run only this adder. Never run the MSI information or inventory providers.
        new MsiUninstallStringGenerator().AddMissingInformation(entry);
        // Redirect any generated system executable to inert text in our own temporary directory.
        if (entry.QuietUninstallString is { Length: > 0 } generated)
            entry.QuietUninstallString = generated.Replace(Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
                Sample("msiexec.exe"), StringComparison.OrdinalIgnoreCase);
        var standard = BuildPlan(entry, false, false);
        Assert.True(standard.Allowed, standard.Reason);
        Assert.Equal(vendor, standard.Executable, ignoreCase: true);
        var quiet = BuildPlan(entry, true, false);
        Assert.False(quiet.Allowed && !string.Equals(vendor, quiet.Executable, StringComparison.OrdinalIgnoreCase),
            $"Silent plan changed the vendor uninstaller: {quiet.Command}");
    }

    [Fact]
    public void QuietOnlyDriverRegistrationCannotBecomeAnInteractiveWizard()
    {
        var vendor = Sample("remove.exe");
        var entry = Registration("Example Driver", null, $"\"{vendor}\" --unattended", Guid.NewGuid());
        Assert.Equal("critical", ClassifyAppRisk(entry).Level);
        var standard = BuildPlan(entry, false, false);
        Assert.False(standard.Allowed, $"{standard.ModeLabel} {standard.Command}");
    }

    [Fact]
    public void CriticalChocolateyPackageCannotAutoConfirmInInteractiveMode()
    {
        Sample(@"bin\choco.exe");
        Sample(@"lib\example\example.nupkg");
        File.WriteAllText(Path.Combine(Root, @"lib\example\example.nuspec"),
            "<package><metadata><id>example</id><version>1.0</version><title>Example Driver</title></metadata></package>");
        var read = typeof(ChocolateyFactory).GetMethod("ReadInventory", BindingFlags.NonPublic | BindingFlags.Static)!;
        var entries = (IList<ApplicationUninstallerEntry>)read.Invoke(null, [Root])!;
        var entry = Assert.Single(entries);
        Assert.Equal("critical", ClassifyAppRisk(entry).Level);
        var standard = BuildPlan(entry, false, false);
        Assert.False(standard.Allowed && standard.Arguments.Split(' ').Contains("-y"),
            $"{standard.ModeLabel} {standard.Command}");
    }

    [Fact]
    public async Task CliDoesNotPrintFinalRemovalForPendingReboot()
    {
        using var output = new StringWriter();
        var cli = new CliApplication(output, output);
        var app = new AppItemDto
        {
            Id = "fixture", Name = "Example", UninstallerKind = "MSI",
            StandardPlan = new() { Allowed = true, Token = "test", Command = "test", ModeLabel = "test" }
        };
        var options = CliOptions.Parse(["uninstall", "--id", app.Id, "--interactive", "--apply", "--allow-real"]);
        var called = false;
        await cli.UninstallAsync(options, [app], (id, _) =>
        {
            called = true;
            return Task.FromResult(new UninstallBatchResultDto
            {
                Ok = true,
                Results = [new() { AppId = id, AppName = app.Name, Ok = true, ExitCode = 3010, Error = "需要重启" }]
            });
        });
        Assert.True(called);
        Assert.Contains("重启", output.ToString());
        Assert.DoesNotContain("已卸载", output.ToString());
    }

    // Exercise the very same immutable post-scan evidence used by the engine.
    private static bool StillPresent(ApplicationUninstallerEntry before, params ApplicationUninstallerEntry[] after) =>
        IsEntryStillInstalledAfterRefresh(before, after, new HashSet<Type>());

    [Fact]
    public void ChangedUninstallerAtTheSamePortableInstallationIsNotProofOfRemoval()
    {
        var old = Sample(@"portable\unins000.exe");
        var next = Sample(@"portable\unins001.exe");
        ApplicationUninstallerEntry App(string file) => new()
        {
            DisplayName = "Example Editor", IsOrphaned = true, InstallLocation = Path.GetDirectoryName(file),
            UninstallerKind = UninstallerType.InnoSetup, UninstallString = $"\"{file}\""
        };
        var before = App(old);
        var current = App(next);
        Assert.NotEqual(ComputeEntryId(before), ComputeEntryId(current));
        Assert.True(StillPresent(before, current));
        File.Delete(old);
        Assert.True(StillPresent(before, current));
        Assert.False(StillPresent(before));
    }

    [Theory]
    [InlineData(UninstallerType.Nsis)]
    [InlineData(UninstallerType.InnoSetup)]
    public void UninstallerSurvivingArpRemovalNeedsReview(UninstallerType kind)
    {
        var file = Sample(@"installed\Uninstall.exe");
        var before = new ApplicationUninstallerEntry
        {
            DisplayName = "Example", UninstallerKind = kind, InstallLocation = Path.GetDirectoryName(file),
            RegistryPath = _test.RegistryRoot + "\\" + Guid.NewGuid().ToString("B"), UninstallString = $"\"{file}\""
        };
        Assert.True(RegBackupService.TryKeyExists(before.RegistryPath, out var exists));
        Assert.False(exists);
        Assert.True(StillPresent(before));
        File.Delete(file);
        Assert.False(StillPresent(before));
    }

    [Theory]
    [InlineData(UninstallerType.Nsis, typeof(RegistryFactory))]
    [InlineData(UninstallerType.Steam, typeof(SteamFactory))]
    [InlineData(UninstallerType.StoreApp, typeof(StoreAppFactory))]
    [InlineData(UninstallerType.Chocolatey, typeof(ChocolateyFactory))]
    [InlineData(UninstallerType.Oculus, typeof(OculusFactory))]
    [InlineData(UninstallerType.PowerShell, typeof(ScoopFactory))]
    [InlineData(UninstallerType.SimpleDelete, typeof(DirectoryFactory))]
    public void IncompleteSourceCannotProveDisappearance(UninstallerType kind, Type source)
    {
        var before = new ApplicationUninstallerEntry
        {
            DisplayName = "Fixture", UninstallerKind = kind, IsOrphaned = kind == UninstallerType.SimpleDelete,
            RatingId = kind == UninstallerType.PowerShell ? "Scoop example" : "",
            UninstallString = kind == UninstallerType.PowerShell ?
                @"powershell.exe -NoProfile -ex unrestricted ""C:\OUExample\scoop\shims\scoop.ps1"" uninstall example" : ""
        };
        var unrelated = new ApplicationUninstallerEntry { DisplayName = "Another installed program" };
        var incomplete = new HashSet<Type> { source };
        Assert.False(CanVerifyOrigin(before, incomplete));
        Assert.True(IsEntryStillInstalledAfterRefresh(before, [unrelated], incomplete));
        Assert.False(IsEntryStillInstalledAfterRefresh(before, [unrelated], new HashSet<Type>()));
    }

    [Fact]
    public void NewRegistrationOfSameProductInSameDirectoryIsNotProofOfRemoval()
    {
        var vendor = Sample(@"suite\uninstall.exe");
        var current = Registration("Example Suite", $"\"{vendor}\"", null, Guid.NewGuid());
        current.InstallLocation = Path.GetDirectoryName(vendor);
        var before = new ApplicationUninstallerEntry
        {
            DisplayName = current.DisplayName, InstallLocation = current.InstallLocation, IsRegistered = true,
            UninstallerKind = current.UninstallerKind, UninstallString = current.UninstallString,
            RegistryPath = _test.RegistryRoot + "\\" + Guid.NewGuid().ToString("B")
        };
        Assert.True(RegBackupService.TryKeyExists(before.RegistryPath, out var exists));
        Assert.False(exists);
        Assert.True(StillPresent(before, current));
    }

    [Fact]
    public void SameProviderIdSurvivesAChangeOfDisplayName()
    {
        var before = new ApplicationUninstallerEntry
            { DisplayName = "Example", RatingId = "Choco example", UninstallerKind = UninstallerType.Chocolatey };
        var current = new ApplicationUninstallerEntry
            { DisplayName = "Example 2", RatingId = "Choco example", UninstallerKind = UninstallerType.Chocolatey };
        Assert.NotEqual(ComputeEntryId(before), ComputeEntryId(current));
        Assert.True(StillPresent(before, current));
    }

    [Fact]
    public void CleanupRechecksTheProviderIdentityEvenWhenItsTitleHasChanged()
    {
        var before = new ApplicationUninstallerEntry
            { DisplayName = "Example Studio", RatingId = "Choco example", UninstallerKind = UninstallerType.Chocolatey };
        var current = new ApplicationUninstallerEntry
            { DisplayName = "New Studio", RatingId = "Choco example", UninstallerKind = UninstallerType.Chocolatey };
        var raw = new RegistryKeyJunk(_test.RegistryRoot, before, null);
        var item = Observe(new JunkItemDto
        {
            Id = "review", AppId = ComputeEntryId(before), AppName = before.DisplayName, Path = _test.RegistryRoot,
            Kind = "regKey", KindLabel = "key", SafetyAllowed = true, Confidence = "questionable", ConfidenceLabel = "review"
        }, raw);
        Assert.True(item.SafetyAllowed, item.SafetyReason);
        Assert.NotEmpty(item.Observation);
        Assert.NotNull(new LiveOwnership([current]).Reject(item, raw, false));
    }

    [Fact]
    public void AnUnchangedRegistrationDoesNotAuthorizeNewFilesInATrashPlan()
    {
        var original = Sample(@"portable\app.bin");
        var entry = new ApplicationUninstallerEntry
        {
            DisplayName = "Example Portable", IsOrphaned = true,
            UninstallerKind = UninstallerType.SimpleDelete, InstallLocation = Path.GetDirectoryName(original)
        };
        var preview = BuildPlan(entry, false, false);
        Assert.True(preview.Allowed && preview.UseTrash, preview.Reason);
        Sample(@"portable\new-content.txt");
        Assert.False(MatchesConfirmedPlan(BuildPlan(entry, false, false), preview.Token));
    }
}

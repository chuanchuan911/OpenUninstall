using Microsoft.Win32;
using OpenUninstall.Core;
using UninstallTools;
using UninstallTools.Uninstaller;
using Xunit;
using static OpenUninstall.Core.BcuEngineService;

namespace OpenUninstall.Tests;

[Collection(nameof(RecoveryAuditTests))]
public sealed class EnginePlanAuditTests
{
    private static ApplicationUninstallerEntry Sample(UninstallerType kind, string command) => new()
    {
        DisplayName = "Example App", IsValid = true, DisplayVersion = "1.0",
        InstallLocation = @"C:\OUExample\App", UninstallerKind = kind, UninstallString = command
    };

    [Theory]
    [InlineData(UninstallerType.Msiexec, "msiexec.exe /I{11111111-2222-3333-4444-555555555555}", "/X{11111111-2222-3333-4444-555555555555} /qn /norestart")]
    [InlineData(UninstallerType.Msiexec, @"C:\OUExample\Burn.exe /uninstall", "/uninstall /quiet /norestart")]
    [InlineData(UninstallerType.Nsis, @"C:\OUExample\uninstaller.exe _?=C:\OUExample\App", @"/S _?=C:\OUExample\App")]
    [InlineData(UninstallerType.InnoSetup, @"C:\OUExample\unins000.exe", "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART")]
    [InlineData(UninstallerType.Unknown, @"C:\OUExample\Update.exe --uninstall", "--uninstall -s")]
    public void SilentPlanDisplaysTheExactArgumentsThatWillRun(UninstallerType kind, string raw, string args)
    {
        var entry = Sample(kind, raw);
        var plan = BuildPlan(entry, true, false);
        Assert.True(plan.Allowed, plan.Reason);
        Assert.True(plan.Silent);
        Assert.Equal(args, plan.Arguments);
        Assert.Equal($"\"{plan.Executable}\" {args}", plan.Command);
        Assert.True(MatchesConfirmedPlan(plan, plan.Token));
        Assert.False(MatchesConfirmedPlan(BuildPlan(entry, false, false), plan.Token));
    }

    [Theory]
    [InlineData("name")]
    [InlineData("version")]
    [InlineData("publisher")]
    [InlineData("location")]
    [InlineData("command")]
    [InlineData("quiet")]
    [InlineData("elevated")]
    [InlineData("risk")]
    public void AnyMaterialPlanChangeInvalidatesConfirmation(string change)
    {
        var entry = Sample(UninstallerType.Nsis, @"C:\OUExample\uninstall.exe");
        var token = BuildPlan(entry, false, false).Token;
        Assert.NotEmpty(token);
        switch (change)
        {
            case "name": entry.DisplayName = "Other"; break;
            case "version": entry.DisplayVersion = "2.0"; break;
            case "publisher": entry.Publisher = "Other"; break;
            case "location": entry.InstallLocation += "2"; break;
            case "command": entry.UninstallString += " /S"; break;
            case "quiet": entry.QuietUninstallString = @"C:\OUExample\quiet.exe"; break;
            case "risk": entry.SystemComponent = true; break;
        }
        Assert.False(MatchesConfirmedPlan(BuildPlan(entry, false, change == "elevated"), token));
    }

    [Theory]
    [InlineData(UninstallerType.Steam, @"C:\OUExample\SteamHelper.exe uninstall 42")]
    [InlineData(UninstallerType.StoreApp, @"C:\OUExample\StoreAppHelper.exe /uninstall Package")]
    [InlineData(UninstallerType.Chocolatey, @"C:\OUExample\choco.exe uninstall example -y -r")]
    [InlineData(UninstallerType.PowerShell, @"powershell.exe -NoProfile -File C:\scoop\shims\scoop.ps1 uninstall example")]
    [InlineData(UninstallerType.Oculus, @"C:\OUExample\OculusHelper.exe uninstall example")]
    public void UnverifiedProviderCommandsAreRejected(UninstallerType kind, string command)
    {
        var entry = Sample(kind, command);
        entry.RatingId = kind == UninstallerType.PowerShell ? "Scoop example" : "Steam App 123";
        var plan = BuildPlan(entry, false, false);
        Assert.False(plan.Allowed);
        Assert.Empty(plan.Token);
    }

    [Fact]
    public void ConfirmationCannotNarrowDriveCoverageOrIgnoreUnknownOwners()
    {
        var entry = Sample(UninstallerType.SimpleDelete, "");
        var full = BuildPlan(entry, false, false, scanDrives: true);
        var narrow = BuildPlan(entry, false, false);
        Assert.True(full.Allowed, full.Reason);
        Assert.True(narrow.Allowed, narrow.Reason);
        Assert.False(MatchesConfirmedPlan(narrow, full.Token));
        var incomplete = BuildPlan(entry, false, false, scanDrives: true, ownershipComplete: false);
        Assert.False(incomplete.Allowed);
        Assert.Empty(incomplete.Token);
        Assert.Contains("来源", incomplete.Reason);
        var shell = Sample(UninstallerType.Unknown, @"cmd.exe /c rd /s /q C:\OUExample\App");
        Assert.True(BuildPlan(shell, false, false).UseTrash);
        Assert.False(BuildPlan(shell, false, false, ownershipComplete: false).Allowed);
    }

    [Fact]
    public void SteamRequiresMatchingApplicationIdAndUsesOnlyPlainInteractiveDispatch()
    {
        var helper = Path.Combine(AppContext.BaseDirectory, "SteamHelper.exe");
        var entry = Sample(UninstallerType.Steam, $"\"{helper}\" uninstall 42");
        entry.RatingId = "Steam App 42";
        entry.QuietUninstallString = $"\"{helper}\" /silent uninstall 42";
        var plan = BuildPlan(entry, true, false);
        Assert.True(plan.Allowed, plan.Reason);
        Assert.False(plan.Silent);
        Assert.Equal("uninstall 42", plan.Arguments);
        entry.RatingId = "Steam App 421";
        Assert.False(BuildPlan(entry, true, false).Allowed);
    }

    [Theory]
    [InlineData("cmd.exe /c rd /s /q C:\\OUExample\\App")]
    [InlineData("powershell.exe -NoProfile -Command Remove-Item C:\\OUExample\\App -Recurse")]
    public void NoShellOrArgumentsArePassedThroughTheTrashPlan(string raw)
    {
        var plan = BuildPlan(Sample(UninstallerType.Unknown, raw), true, false);
        Assert.True(plan.Allowed);
        Assert.True(plan.UseTrash);
        Assert.False(plan.Silent);
        Assert.Empty(plan.Executable);
        Assert.Empty(plan.Arguments);
        Assert.Contains(@"C:\OUExample\App", plan.Command);
    }

    [Fact]
    public void CriticalTargetsCannotUseAnAlreadySilentStandardCommand()
    {
        var entry = Sample(UninstallerType.Nsis, @"C:\OUExample\uninstall.exe /S");
        entry.DisplayName = "Example Driver";
        Assert.False(BuildPlan(entry, false, false).Allowed);
        entry.UninstallString = @"C:\OUExample\uninstall.exe";
        var interactive = BuildPlan(entry, true, false);
        Assert.True(interactive.Allowed);
        Assert.False(interactive.Silent);
        Assert.Empty(interactive.Arguments);
        entry.IsProtected = true;
        Assert.False(BuildPlan(entry, false, false).Allowed);
    }

    [Fact]
    public void RegistrationChangedEvenIfCachedEntryStillLooksTheSame()
    {
        var key = @"Software\OpenUninstall\Plan_" + Guid.NewGuid().ToString("N");
        try
        {
            using var reg = Registry.CurrentUser.CreateSubKey(key);
            var entry = Sample(UninstallerType.Nsis, @"C:\OUExample\uninstall.exe");
            entry.RegistryPath = @"HKEY_CURRENT_USER\" + key;
            reg.SetValue("UninstallString", entry.UninstallString);
            var plan = BuildPlan(entry, false, false);
            Assert.True(plan.Allowed);
            reg.SetValue("UninstallString", @"C:\OUExample\other.exe");
            Assert.False(MatchesConfirmedPlan(BuildPlan(entry, false, false), plan.Token));
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(key, false); }
    }

    [Theory]
    [InlineData(@"Local\OpenUninstall.GlobalMutationLock")]
    [InlineData(@"Global\OpenUninstall.GlobalMutationLock")]
    public void BothGenerationsOfTheWriterMutexPreventConcurrentMutation(string name)
    {
        using var ready = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var owner = new Thread(() =>
        {
            using var held = CrossProcessMutationGuard.TryAcquire(5000, name);
            if (held == null) return;
            ready.Set();
            release.Wait(TimeSpan.FromSeconds(15));
        });
        owner.Start();
        try
        {
            Assert.True(ready.Wait(TimeSpan.FromSeconds(10)));
            using var blocked = TryAcquireCrossProcessMutationLock();
            Assert.Null(blocked);
        }
        finally { release.Set(); Assert.True(owner.Join(5000)); }
        using var after = TryAcquireCrossProcessMutationLock(1000);
        Assert.NotNull(after);
    }

    [Fact]
    public async Task MissingConsentStopsBeforeAnyInventoryReadOrLaunch()
    {
        var result = await new BcuEngineService().UninstallBatchAsync(["sample"], true, true, false);
        Assert.False(result.Ok);
        Assert.Equal(-1, Assert.Single(result.Results).ExitCode);
        Assert.Empty(result.DetectedJunk);
    }
}

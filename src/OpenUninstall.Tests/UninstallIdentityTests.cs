using OpenUninstall.Core;
using UninstallTools;
using UninstallTools.Factory.InfoAdders;
using UninstallTools.Uninstaller;
using Xunit;
using static OpenUninstall.Core.BcuEngineService;

namespace OpenUninstall.Tests;

public sealed class UninstallIdentityTests
{
    private const string A = "{FBCD066A-A9B2-4AE5-9F94-2C21CB2763C5}";
    private const string B = "{50FF253C-0D58-4102-818A-85B4500DD5A8}";

    [Theory]
    [InlineData(UninstallerType.Steam, 1460, false, true, true)]
    [InlineData(UninstallerType.StoreApp, 1460, false, true, true)]
    [InlineData(UninstallerType.Msiexec, 1641, false, false, true)]
    [InlineData(UninstallerType.Msiexec, 3010, true, false, false)]
    [InlineData(UninstallerType.Msiexec, 1602, false, false, false)]
    [InlineData(UninstallerType.Nsis, 3010, false, false, false)]
    [InlineData(UninstallerType.InnoSetup, 0, true, false, false)]
    public void CompletionSeparatesHelperExitFromConfirmedCompletion(UninstallerType kind, int code, bool ok, bool timedOut, bool uncertain)
    {
        var result = ClassifyCompletedExit(kind, code);
        Assert.Equal(ok, result.Ok);
        Assert.Equal(timedOut, result.TimedOut);
        Assert.Equal(uncertain, result.Uncertain);
        if (uncertain || (ok && code == 3010)) Assert.NotEmpty(result.Message);
    }
    private static ApplicationUninstallerEntry Msi(string raw) => new()
    {
        DisplayName = "Example Fixture", UninstallerKind = UninstallerType.Msiexec,
        RegistryKeyName = A, BundleProviderKey = Guid.Parse(A), UninstallString = raw
    };

    [Theory]
    [InlineData("msiexec.exe /X" + B)]
    [InlineData("msiexec.exe /X" + A + " /X" + B)]
    [InlineData("msiexec /i" + A + " /package example.msi")]
    [InlineData("msiexec /uninstall whatever.msi")]
    [InlineData("msiexec /X{bad}")]
    [InlineData("msiexec /X" + A + " /forcerestart")]
    [InlineData("msiexec /X" + A + " REBOOT=Force")]
    [InlineData(@"C:\OUExample\msiexec.exe /X" + A)]
    [InlineData(@"C:\OUExample\Burn.exe /install")]
    public void OnlyASingleRegisteredProductMayRun(string command)
    {
        var plan = BuildPlan(Msi(command), true, false);
        Assert.False(plan.Allowed, plan.Command);
        Assert.Empty(plan.Token);
    }

    [Theory]
    [InlineData("msiexec /I \"" + A + "\"")]
    [InlineData("MsiExec.exe /X" + A + " /qb")]
    [InlineData("msiexec.exe /quiet /uninstall " + A)]
    public void SystemMsiStillWorksAndDoesNotRequestAReboot(string raw)
    {
        var entry = Msi(raw);
        var plan = BuildPlan(entry, true, false);
        Assert.True(plan.Allowed, plan.Reason);
        Assert.Equal(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), plan.Executable, true);
        Assert.Contains(A, plan.Arguments, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("/norestart", plan.Arguments, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/I", plan.Arguments, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExplicitQuietCommandCannotSelectAnotherMsiEvenUsingTheRealSystemBinary()
    {
        var entry = Msi("msiexec /I" + A);
        entry.QuietUninstallString = "msiexec.exe /X" + B + " /qn";
        Assert.True(BuildPlan(entry, false, false).Allowed);
        Assert.False(BuildPlan(entry, true, false).Allowed);
        entry.QuietUninstallString = "msiexec.exe /X" + A + " /qn";
        Assert.True(BuildPlan(entry, true, false).Allowed);
    }

    [Fact]
    public void IdentifierInBundleOrPathIsInsufficientToManufactureAnUninstaller()
    {
        var entry = Msi("");
        new MsiUninstallStringGenerator().AddMissingInformation(entry);
        Assert.True(string.IsNullOrEmpty(entry.UninstallString));
        Assert.True(string.IsNullOrEmpty(entry.QuietUninstallString));
        Assert.False(BuildPlan(entry, true, false).Allowed);
    }

    [Theory]
    [InlineData(UninstallerType.Msiexec, "msiexec.exe", "/X" + A + " /qn")]
    [InlineData(UninstallerType.Msiexec, "setup.exe", "/uninstall /quiet")]
    [InlineData(UninstallerType.InnoSetup, "unins000.exe", "/VERYSILENT")]
    public void AlreadyQuietSilentModeSuppressesRestartOnlyOnce(UninstallerType kind, string exe, string args)
    {
        var actual = BuildUninstallArguments(exe, args, kind, true);
        Assert.Contains("/norestart", actual, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(actual, BuildUninstallArguments(exe, actual, kind, true));
    }

    [Theory]
    [InlineData("cmd.exe /c rd /s /q C:\\Other")]
    [InlineData("cmd.exe /c rd /s /q C:\\OUExample\\App2")]
    [InlineData("cmd.exe /c del /f C:\\OUExample\\App\\readme.txt")]
    [InlineData("cmd.exe /c rd /s C:\\OUExample\\App & rd /s C:\\Other")]
    [InlineData("powershell.exe -Command Remove-Item C:\\Other -Recurse")]
    [InlineData("powershell.exe -Command Remove-Item C:\\OUExample\\App\\*.txt")]
    public void ShellRemovalDoesNotGrantPermissionToMoveAnUnrelatedOrBroaderTree(string raw)
    {
        var entry = new ApplicationUninstallerEntry
        {
            DisplayName = "Example", InstallLocation = @"C:\OUExample\App", UninstallString = raw
        };
        Assert.False(BuildPlan(entry, true, false).Allowed);
    }
}

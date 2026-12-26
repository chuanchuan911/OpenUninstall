using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using OpenUninstall.Core;
using Xunit;

namespace OpenUninstall.Tests;

// TEMP、TMP 和 OU_* 只在本测试进程内临时重定向，不与其他集合并行。
[CollectionDefinition(nameof(SafetyGateAuditTests), DisableParallelization = true)]
public sealed class SafetyGateAuditCollection { }

[Collection(nameof(SafetyGateAuditTests))]
public sealed class SafetyGateAuditTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ou-gate-{Guid.NewGuid():N}");
    private readonly Dictionary<string, string?> _original = new();
    private string? _junction;

    public SafetyGateAuditTests()
    {
        var temp = CreateFolder("temp");
        SetVariable("TEMP", temp);
        SetVariable("TMP", temp);
        SetVariable("OU_DATA_ROOT", Path.Combine(_root, "data"));
        SetVariable("OU_TRASH_ROOT", Path.Combine(_root, "vault", "trash"));
        SetVariable("OU_LOGS_ROOT", Path.Combine(_root, "vault", "logs"));
        SetVariable("OU_BACKUP_ROOT", Path.Combine(_root, "vault", "backups"));
    }

    private string CreateFolder(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private void SetVariable(string name, string value)
    {
        _original.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    public void Dispose()
    {
        foreach (var (name, value) in _original)
            Environment.SetEnvironmentVariable(name, value);
        if (_junction != null)
            Directory.Delete(_junction, recursive: false);
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(1, 10000)]
    [InlineData(0, 10000)]
    [InlineData(100, 0)]
    [InlineData(100, -1)]
    public void IncompleteScanCannotClearNestedDriver(int entries, int milliseconds)
    {
        var app = CreateFolder("app");
        File.WriteAllText(Path.Combine(app, "readme.txt"), "");
        File.WriteAllText(Path.Combine(CreateFolder(@"app\drivers"), "bus.SYS"), "");
        Assert.True(SafetyGate.DirectoryContainsKernelDriver(app, entries, milliseconds));
    }

    [Fact]
    public void CountDirectoriesAsWellAsFilesButAcceptCompletedScan()
    {
        var app = CreateFolder("app");
        CreateFolder(@"app\a");
        CreateFolder(@"app\b");
        Assert.True(SafetyGate.DirectoryContainsKernelDriver(app, maxEntries: 1));
        Assert.False(SafetyGate.DirectoryContainsKernelDriver(app, maxEntries: 2));
        Assert.True(SafetyGate.CheckPath(app, true).Allowed);
    }

    [Fact]
    public void CheckPathDoesNotCreateTheDefaultSandbox()
    {
        var app = CreateFolder("app");
        Assert.False(SafetyGate.CheckPath(app, false).Allowed);
        Assert.True(SafetyGate.CheckPath(app, true).Allowed);
        Assert.False(Directory.Exists(Path.Combine(_root, "temp", SafetyGate.SandboxDirName)));
    }

    [Fact]
    public void MissingOrWrongTypeCannotCertifyATreeButMissingRestoreTargetIsValid()
    {
        var missing = Path.Combine(_root, "app", "absent");
        Assert.True(SafetyGate.CheckPath(missing, true).Allowed);
        Assert.True(SafetyGate.DirectoryContainsKernelDriver(missing));
        File.WriteAllText(Path.Combine(_root, "file"), "");
        Assert.True(SafetyGate.DirectoryContainsKernelDriver(Path.Combine(_root, "file")));
    }

    [Fact]
    public void HiddenSystemDriverIsIncludedInDirectoryScan()
    {
        var app = CreateFolder("app");
        var file = Path.Combine(CreateFolder(@"app\hidden"), "bus.SyS");
        File.WriteAllText(file, "");
        File.SetAttributes(file, FileAttributes.Hidden | FileAttributes.System);
        Assert.True(SafetyGate.DirectoryContainsKernelDriver(app));
        Assert.False(SafetyGate.CheckPath(app, true).Allowed);
        Assert.False(SafetyGate.CheckPath(file, true).Allowed);
    }

    [Fact]
    public void DeniedSubdirectoryListingBlocksItsParent()
    {
        var app = CreateFolder("app");
        var denied = new DirectoryInfo(CreateFolder(@"app\locked"));
        using var identity = WindowsIdentity.GetCurrent();
        var restricted = denied.GetAccessControl(AccessControlSections.Access);
        var rule = new FileSystemAccessRule(identity.User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        restricted.AddAccessRule(rule);
        try
        {
            denied.SetAccessControl(restricted);
            Assert.Throws<UnauthorizedAccessException>(() => denied.GetFileSystemInfos());
            Assert.True(SafetyGate.DirectoryContainsKernelDriver(app));
            Assert.False(SafetyGate.CheckPath(app, true).Allowed);
        }
        finally
        {
            restricted.RemoveAccessRuleSpecific(rule);
            denied.SetAccessControl(restricted);
        }
    }

    [Fact]
    public void OfflineFileBlocksItsOwnAndAncestorCleanup()
    {
        var app = CreateFolder("app");
        var file = Path.Combine(CreateFolder(@"app\cache"), "document.dat");
        File.WriteAllText(file, "");
        File.SetAttributes(file, FileAttributes.Offline);
        Assert.True(File.GetAttributes(file).HasFlag(FileAttributes.Offline));
        Assert.False(SafetyGate.CheckPath(app, true).Allowed);
        Assert.False(SafetyGate.CheckPath(file, true).Allowed);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [Fact]
    public void SharingViolationDuringEnumerationIsNotAnEmptyFolder()
    {
        var app = CreateFolder("app");
        var locked = CreateFolder(@"app\locked");
        // GENERIC_READ、独占、OPEN_EXISTING、FILE_FLAG_BACKUP_SEMANTICS。只持有本次创建的目录句柄。
        using var handle = CreateFileW(locked, 0x80000000, 0, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        Assert.False(handle.IsInvalid);
        var error = Assert.Throws<IOException>(() => Directory.GetFileSystemEntries(locked));
        Assert.Equal(32, error.HResult & 0xffff); // ERROR_SHARING_VIOLATION
        Assert.True(SafetyGate.DirectoryContainsKernelDriver(app));
        Assert.False(SafetyGate.CheckPath(app, true).Allowed);
    }

    private void MakeJunction(string relativeLink)
    {
        CreateFolder("target");
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J {relativeLink} target")
        {
            WorkingDirectory = _root,
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        Assert.True(process.WaitForExit(5000));
        Assert.Equal(0, process.ExitCode);
        _junction = Path.Combine(_root, relativeLink);
        Assert.True(SafetyGate.IsReparsePoint(_junction));
    }

    [Theory]
    [InlineData("app")]
    [InlineData(@"temp\openuninstall-sandbox\app")]
    public void NestedJunctionCannotBeSilentlySkipped(string folder)
    {
        var app = CreateFolder(folder);
        CreateFolder(folder + @"\cache");
        var link = folder + @"\cache\link";
        MakeJunction(link);
        Assert.False(SafetyGate.CheckPath(app, true).Allowed);
        Assert.False(SafetyGate.CheckPath(Path.Combine(_root, link), true).Allowed);
        Assert.True(SafetyGate.DirectoryContainsKernelDriver(Path.Combine(_root, link)));
    }

    [Fact]
    public void RedirectedSandboxRootDoesNotAuthorizeItsPhysicalTarget()
    {
        var link = Path.Combine("temp", SafetyGate.SandboxDirName);
        MakeJunction(link);
        Assert.False(SafetyGate.CheckPath(Path.Combine(_root, "target", "file.txt"), false).Allowed);
        Assert.False(SafetyGate.CheckPath(Path.Combine(_root, link, "file.txt"), false).Allowed);
    }

    [Fact]
    public void DirectoryCheckCannotEnterAJunctionAboveTheRoot()
    {
        CreateFolder(@"target\empty");
        MakeJunction("link");
        var viaLink = Path.Combine(_root, @"link\empty");
        Assert.False(SafetyGate.CheckPath(viaLink, true).Allowed);
        Assert.True(SafetyGate.DirectoryContainsKernelDriver(viaLink));
    }

    [Fact]
    public void DanglingJunctionCannotBeResolvedAsAMissingOrdinaryFolder()
    {
        MakeJunction("link");
        var link = Path.Combine(_root, "link");
        Assert.True(SafetyGate.TryResolveFinalPath(link, out var target));
        Assert.Equal(Path.Combine(_root, "target"), target, StringComparer.OrdinalIgnoreCase);
        Directory.Delete(Path.Combine(_root, "target"));
        Assert.False(SafetyGate.TryResolveFinalPath(link, out _));
        Assert.False(SafetyGate.CheckPath(Path.Combine(link, "file.txt"), true).Allowed);
    }

    [Fact]
    public void RedirectedCloudFolderIsProtectedWithoutBlockingAnEntireDrive()
    {
        var app = CreateFolder("app");
        var sync = CreateFolder(@"shared\sync");
        SetVariable("OneDriveCommercial", sync);
        Assert.False(SafetyGate.CheckPath(Path.Combine(sync, "album"), true).Allowed);
        Assert.False(SafetyGate.CheckPath(Path.Combine(_root, "shared"), true).Allowed);
        Assert.True(SafetyGate.CheckPath(app, true).Allowed);
        SetVariable("OneDriveCommercial", Path.GetPathRoot(_root)!);
        Assert.True(SafetyGate.CheckPath(app, true).Allowed);
    }

    [Fact]
    public void ProfileDesktopOnlyPermitsDirectShortcutFiles()
    {
        SetVariable("USERPROFILE", CreateFolder("profile"));
        var folder = CreateFolder(@"profile\Desktop\folder.lnk");
        var shortcut = Path.Combine(_root, @"profile\Desktop\Demo.lnk");
        File.WriteAllText(shortcut, "");
        Assert.True(SafetyGate.CheckPath(shortcut, true).Allowed);
        Assert.False(SafetyGate.CheckPath(folder, true).Allowed);
        Assert.False(SafetyGate.CheckPath(Path.Combine(folder, "Demo.lnk"), true).Allowed);
    }

    [Fact]
    public void SandboxAuthorizationStillRequiresACompleteSafeScan()
    {
        var folder = CreateFolder(@"temp\openuninstall-sandbox\app");
        Assert.True(SafetyGate.CheckPath(folder, false).Allowed);
        var driver = Path.Combine(folder, "storage.sys");
        File.WriteAllText(driver, "");
        Assert.False(SafetyGate.CheckPath(driver, false).Allowed);
        Assert.False(SafetyGate.CheckPath(folder, false).Allowed);
    }

    [Fact]
    public void OrdinaryLongAndExtendedPathsRemainEligible()
    {
        var app = CreateFolder(@"app\" + new string('x', 145) + "\\" + new string('y', 80));
        Assert.True(app.Length > 260);
        Assert.True(SafetyGate.CheckPath(@"\\?\" + app, true).Allowed);
        Assert.True(SafetyGate.CheckPath(app + "\\", true).Allowed);
        File.WriteAllText(Path.Combine(app, "demo.SYS"), "");
        Assert.False(SafetyGate.CheckPath(@"\\?\" + app, true).Allowed);
    }

    [Fact]
    public void ProtectConfiguredBackupAncestorsButNotTheirSiblings()
    {
        var vault = CreateFolder("vault");
        var sibling = CreateFolder(@"vault\backups-extra");
        Assert.False(SafetyGate.CheckPath(vault, true).Allowed);
        Assert.False(SafetyGate.CheckPath(Path.Combine(CorePaths.BackupRootDir, "x"), true).Allowed);
        Assert.True(SafetyGate.CheckPath(sibling, true).Allowed);
    }

    [Fact]
    public void ProtectConfiguredBackupWithExtendedPathPrefix()
    {
        var backup = CreateFolder(@"external\archive");
        SetVariable("OU_BACKUP_ROOT", @"\\?\" + backup);
        Assert.False(SafetyGate.CheckPath(Path.Combine(backup, "file.json"), true).Allowed);
        Assert.False(SafetyGate.CheckPath(Path.Combine(_root, "external"), true).Allowed);
        Assert.True(SafetyGate.CheckPath(Path.Combine(_root, "external", "other"), true).Allowed);
    }

    [Fact]
    public void RejectDifferentTargetsAfterRepeatedEnvironmentExpansion()
    {
        SetVariable("OU_GATE_FIRST", "%OU_GATE_SECOND%");
        SetVariable("OU_GATE_SECOND", "empty");
        var literal = CreateFolder("%OU_GATE_SECOND%");
        File.WriteAllText(Path.Combine(literal, "driver.sys"), "");
        var clean = CreateFolder("empty");
        var input = Path.Combine(_root, "%OU_GATE_FIRST%");
        Assert.False(SafetyGate.CheckPath(input, true).Allowed);
        Assert.True(SafetyGate.CheckPath(Path.Combine(_root, "%OU_GATE_SECOND%"), true).Allowed);
        Assert.True(SafetyGate.CheckPath(clean, true).Allowed);
    }

    [Theory]
    [InlineData(@"Documents\Family")]
    [InlineData(@"Desktop\work\report.txt")]
    [InlineData(@"Downloads\pictures.zip")]
    [InlineData(@"Pictures\album")]
    [InlineData(@"OneDrive - Contoso\Docs")]
    [InlineData(@"Saved Games\Game")]
    [InlineData(@"NTUSER.DAT")]
    [InlineData(@"AppData\Local\Microsoft\Windows\UsrClass.dat")]
    [InlineData(@"AppData\Roaming\Microsoft\Windows")]
    [InlineData(@"AppData\Local\Microsoft\WindowsApps")]
    public void ProtectOtherUsersDataAndSharedContainers(string subpath)
    {
        // 路径仅用于判定，不创建用户配置或写入 Users 目录。
        var candidate = Path.Combine(Path.GetPathRoot(_root)!, "Users", Path.GetFileName(_root), subpath);
        Assert.False(SafetyGate.CheckPath(candidate, true).Allowed);
    }

    [Theory]
    [InlineData(@"AppData\Local\Programs\Demo")]
    [InlineData(@"AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Demo\Demo.lnk")]
    [InlineData(@"Desktop\Demo.lnk")]
    [InlineData(@"DocumentsExtra\Demo")]
    public void KeepAppPathsAndShortcutsEligible(string subpath)
    {
        var candidate = Path.Combine(Path.GetPathRoot(_root)!, "Users", Path.GetFileName(_root), subpath);
        Assert.True(SafetyGate.CheckPath(candidate, true).Allowed);
    }

    [Theory]
    [InlineData(@"Program Files\Microsoft")]
    [InlineData(@"Program Files (x86)\Microsoft")]
    public void ProtectSharedSystemContainers(string subpath)
    {
        Assert.True(SafetyGate.IsProtectedContainerPath(Path.Combine(Path.GetPathRoot(_root)!, subpath)));
    }

    [Theory]
    [InlineData(@"Program Files (x86)\WindowsApps")]
    [InlineData(@"Program Files\WindowsApps")]
    [InlineData(@"WindowsApps")]
    [InlineData(@"WpSystem")]
    [InlineData(@"Config.Msi")]
    public void ProtectSharedInstallationStores(string store)
    {
        var path = Path.Combine(Path.GetPathRoot(_root)!, store, Path.GetFileName(_root));
        Assert.False(SafetyGate.CheckPath(path, true).Allowed);
    }

    [Theory]
    [InlineData(@"app\*.txt")]
    [InlineData(@"app\NUL.txt")]
    [InlineData(@"app\COM1")]
    [InlineData(@"app\CONOUT$")]
    [InlineData(@"app\..\x?y")]
    public void RejectNonFileTargets(string suffix) =>
        Assert.False(SafetyGate.CheckPath(Path.Combine(_root, suffix), true).Allowed);

    [Theory]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\App Paths")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders")]
    [InlineData(@"HKLM\Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders")]
    [InlineData(@"HKLM\Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Extensions\Approved")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Extensions\Blocked")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers\Demo")]
    [InlineData(@"HKLM\SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved")]
    [InlineData(@"HKCU\Software\Wow6432Node\Microsoft\Windows\CurrentVersion\Installer\Products\Demo")]
    [InlineData(@"HKU\S-1-5-18_Classes\Demo")]
    [InlineData(@"HKU\S-1-5-21-999_Classes\VirtualStore\MACHINE\SOFTWARE\Wow6432Node\Microsoft\Windows NT")]
    [InlineData(@"HKCR\VirtualStore\MACHINE\SOFTWARE")]
    [InlineData(@"HKLM\SOFTWARE\Clients\Mail")]
    [InlineData(@"HKLM\COMPONENTS\DerivedData")]
    [InlineData(@"HKLM\DRIVERS\DriverDatabase")]
    [InlineData(@"HKCR\.txt")]
    [InlineData(@"HKCR\comfile\shell\open")]
    [InlineData(@"HKCR\SystemFileAssociations\.txt\shell")]
    [InlineData(@"HKCR\Directory\shell\open\command")]
    [InlineData(@"HKLM\SOFTWARE\\WOW6432Node\Wow6432Node\Classes\.cmd\shell")]
    [InlineData(@"HKU\S-1-5-21-999\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders")]
    public void BlockRegistryTreeAndDefaultValue(string key)
    {
        Assert.False(SafetyGate.CheckRegistryKey(key, true).Allowed);
        Assert.False(SafetyGate.CheckRegistryValue(key, "", true).Allowed);
    }

    [Fact]
    public void ProtectNamedSystemValuesAndRejectEmbeddedNull()
    {
        const string version = @"HKCU\Software\Microsoft\Windows\CurrentVersion";
        Assert.False(SafetyGate.CheckRegistryValue(version + @"\Run", "\0Demo", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryValue(version + @"\Explorer\User Shell Folders", "Personal", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryValue(@"HKLM\Software\Microsoft\Windows\CurrentVersion", "ProgramFilesDir", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryValue(@"HKLM\Software\Intel", "", true).Allowed);
    }

    [Fact]
    public void SharedRegistrationKeysPermitSpecificApplicationValuesOnly()
    {
        Assert.True(SafetyGate.CheckRegistryValue(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", "Demo", true).Allowed);
        Assert.True(SafetyGate.CheckRegistryValue(@"HKLM\Software\RegisteredApplications", "Demo", true).Allowed);
        Assert.True(SafetyGate.CheckRegistryValue(@"HKCU\Software\Classes\.txt\OpenWithProgids", "Demo.Document", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryValue(@"HKCU\Software\Classes\.txt\OpenWithProgids", "", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKCU\Software\Classes\.txt\OpenWithProgids", true).Allowed);
        Assert.True(SafetyGate.CheckRegistryKey(@"HKCU\Software\OpenUninstall\Tests", false).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKCU\Software\OpenUninstallExtra\Tests", false).Allowed);
    }

    [Theory]
    [InlineData(@"HKLM\SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Demo")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\App Paths\Demo.exe")]
    [InlineData(@"HKCR\Directory\shell\Demo")]
    [InlineData(@"HKCR\Applications\Demo.exe")]
    [InlineData(@"HKLM\Software\Clients\Mail\Demo")]
    [InlineData(@"HKCU\Software\Classes\VirtualStore\MACHINE\SOFTWARE\Intel\Demo")]
    [InlineData(@"HKLM\Software\Wow6432NodeFoo\Demo")]
    public void ApplicationSpecificKeysAreStillEligible(string key)
    {
        Assert.True(SafetyGate.CheckRegistryKey(key, true).Allowed);
        Assert.True(SafetyGate.CheckRegistryValue(key, "", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(key, false).Allowed);
    }
}

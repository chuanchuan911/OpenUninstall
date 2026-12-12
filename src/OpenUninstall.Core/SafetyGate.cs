using System.Text.RegularExpressions;

namespace OpenUninstall.Core;

/// <summary>
/// 继承自 OpenUninstall v1 的三态安全红线闸门：
/// 1) 系统关键路径/键与受保护容器根目录永久拒绝（任何参数不可绕过）
/// 2) 沙箱内目标默认允许（供安全测试与演练）
/// 3) 沙箱外真实目标必须显式允许（allowReal = true）
/// </summary>
public static class SafetyGate
{
    public const string SandboxDirName = "openuninstall-sandbox";
    public const string SandboxRegRoot = @"HKEY_CURRENT_USER\Software\OpenUninstall";

    private static readonly string[] BlockedRelativePaths =
    {
        @"\windows",
        @"\$recycle.bin",
        @"\system volume information",
        @"\program files\windowsapps",
        @"\boot",
        @"\recovery",
        @"\perflogs"
    };

    private static readonly string[] ProtectedRelativeContainers =
    {
        @"\users",
        @"\program files",
        @"\program files (x86)",
        @"\programdata",
        @"\windows\system32\tasks"
    };

    private static readonly string[] BlockedRegPrefixes =
    {
        @"hkey_local_machine\sam",
        @"hkey_local_machine\security",
        @"hkey_local_machine\system",
        @"hkey_local_machine\hardware",
        @"hkey_local_machine\bcd00000000",
        @"hkey_users\.default"
    };

    private static readonly HashSet<string> ProtectedContainerRegKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        @"hkey_local_machine\software",
        @"hkey_local_machine\software\wow6432node",
        @"hkey_local_machine\software\microsoft",
        @"hkey_local_machine\software\microsoft\windows",
        @"hkey_local_machine\software\microsoft\windows\currentversion",
        @"hkey_local_machine\software\microsoft\windows\currentversion\uninstall",
        @"hkey_local_machine\software\microsoft\windows\currentversion\run",
        @"hkey_local_machine\software\wow6432node\microsoft",
        @"hkey_local_machine\software\wow6432node\microsoft\windows",
        @"hkey_local_machine\software\wow6432node\microsoft\windows\currentversion",
        @"hkey_local_machine\software\wow6432node\microsoft\windows\currentversion\uninstall",
        @"hkey_local_machine\software\wow6432node\microsoft\windows\currentversion\run",
        @"hkey_current_user\software",
        @"hkey_current_user\software\microsoft",
        @"hkey_current_user\software\microsoft\windows",
        @"hkey_current_user\software\microsoft\windows\currentversion",
        @"hkey_current_user\software\microsoft\windows\currentversion\uninstall",
        @"hkey_current_user\software\microsoft\windows\currentversion\run"
    };

    public static string SandboxDir
    {
        get
        {
            var dir = Path.Combine(Path.GetTempPath(), SandboxDirName);
            Directory.CreateDirectory(dir);
            return CanonicalizePath(dir);
        }
    }

    public static string CanonicalizePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return string.Empty;

        var s = Environment.ExpandEnvironmentVariables(rawPath.Trim()).Trim('"');
        s = s.Replace('/', '\\');
        if (s.StartsWith(@"\\?\", StringComparison.Ordinal) || s.StartsWith(@"\??\", StringComparison.Ordinal))
            s = s[4..];
        if (s.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase))
            s = @"\\" + s[4..];
        if (string.IsNullOrWhiteSpace(s))
            return string.Empty;

        try
        {
            var full = Path.GetFullPath(s);
            return full.Length > 3 ? full.TrimEnd('\\') : full;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static bool IsReparsePoint(string path)
    {
        try
        {
            if (!File.Exists(path) && !Directory.Exists(path))
                return false;
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool PathHasPrefix(string target, string prefix)
    {
        var t = target.TrimEnd('\\');
        var p = prefix.TrimEnd('\\');
        if (string.IsNullOrEmpty(t) || string.IsNullOrEmpty(p))
            return false;
        if (t.Equals(p, StringComparison.OrdinalIgnoreCase))
            return true;
        return t.Length > p.Length &&
               t.StartsWith(p, StringComparison.OrdinalIgnoreCase) &&
               t[p.Length] == '\\';
    }

    private static bool IsDriveRoot(string normPath)
    {
        return normPath == @"\" ||
               (normPath.Length == 2 && normPath[1] == ':') ||
               (normPath.Length == 3 && normPath[1] == ':' && normPath[2] == '\\');
    }

    private static string StripDrive(string normPath)
    {
        return normPath.Length >= 2 && normPath[1] == ':' ? normPath[2..] : normPath;
    }

    public static bool IsProtectedContainerPath(string? path)
    {
        var full = CanonicalizePath(path);
        if (string.IsNullOrEmpty(full) || IsDriveRoot(full))
            return true;

        var rel = StripDrive(full).ToLowerInvariant();
        if (ProtectedRelativeContainers.Contains(rel))
            return true;

        string[] envContainers =
        {
            "%USERPROFILE%",
            @"%USERPROFILE%\Desktop",
            @"%USERPROFILE%\Documents",
            @"%USERPROFILE%\Downloads",
            "%APPDATA%",
            "%LOCALAPPDATA%",
            @"%LOCALAPPDATA%\Programs",
            "%ProgramData%",
            "%PUBLIC%",
            @"%PUBLIC%\Desktop",
            "%TEMP%",
            @"%APPDATA%\Microsoft\Windows\Start Menu",
            @"%APPDATA%\Microsoft\Windows\Start Menu\Programs",
            @"%ProgramData%\Microsoft\Windows\Start Menu",
            @"%ProgramData%\Microsoft\Windows\Start Menu\Programs"
        };

        foreach (var c in envContainers)
        {
            var norm = CanonicalizePath(c);
            if (!string.IsNullOrEmpty(norm) && norm.Equals(full, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public static SafetyVerdict CheckPath(string? path, bool allowReal)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new SafetyVerdict(false, "空路径");

        var full = CanonicalizePath(path);
        if (string.IsNullOrEmpty(full))
            return new SafetyVerdict(false, "无效路径");

        if (IsDriveRoot(full))
            return new SafetyVerdict(false, "系统关键路径（磁盘根目录），永久拒绝");

        var winDir = CanonicalizePath(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        if (!string.IsNullOrEmpty(winDir) && PathHasPrefix(full, winDir))
            return new SafetyVerdict(false, "系统关键路径（Windows 目录），永久拒绝");

        var rel = StripDrive(full).ToLowerInvariant();
        foreach (var blocked in BlockedRelativePaths)
        {
            if (PathHasPrefix(rel, blocked))
                return new SafetyVerdict(false, "系统关键路径，永久拒绝");
        }

        if (IsProtectedContainerPath(full))
            return new SafetyVerdict(false, "受保护的系统或用户容器根目录，永久拒绝");

        if (PathHasPrefix(full, SandboxDir))
            return new SafetyVerdict(true, "sandbox");

        if (!allowReal)
            return new SafetyVerdict(false, "不在沙箱内，且未启用真实模式（--allow-real）");

        return new SafetyVerdict(true, "allow-real");
    }

    public static string NormalizeRegKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return string.Empty;

        var s = key.Trim().TrimEnd('\\');
        var idx = s.IndexOf('\\');
        var head = (idx < 0 ? s : s[..idx]).ToUpperInvariant();
        var rest = idx < 0 ? string.Empty : s[idx..];

        head = head switch
        {
            "HKLM" => "HKEY_LOCAL_MACHINE",
            "HKCU" => "HKEY_CURRENT_USER",
            "HKCR" => "HKEY_CLASSES_ROOT",
            "HKU" => "HKEY_USERS",
            "HKCC" => "HKEY_CURRENT_CONFIG",
            _ => head
        };

        return head + rest;
    }

    public static SafetyVerdict CheckRegistryKey(string? key, bool allowReal)
    {
        if (string.IsNullOrWhiteSpace(key))
            return new SafetyVerdict(false, "空注册表键名");

        var norm = NormalizeRegKey(key);
        if (!norm.Contains('\\'))
            return new SafetyVerdict(false, "注册表根键，永久拒绝");

        foreach (var blocked in BlockedRegPrefixes)
        {
            if (PathHasPrefix(norm, blocked))
                return new SafetyVerdict(false, "系统关键注册表键，永久拒绝");
        }

        if (ProtectedContainerRegKeys.Contains(norm))
            return new SafetyVerdict(false, "受保护的注册表容器根键，永久拒绝");

        if (PathHasPrefix(norm, SandboxRegRoot))
            return new SafetyVerdict(true, "sandbox");

        if (!allowReal)
            return new SafetyVerdict(false, "不在沙箱内，且未启用真实模式（--allow-real）");

        return new SafetyVerdict(true, "allow-real");
    }

    public static SafetyVerdict CheckRegistryValue(string? key, string? valueName, bool allowReal)
    {
        if (string.IsNullOrWhiteSpace(key))
            return new SafetyVerdict(false, "空注册表键名");

        var norm = NormalizeRegKey(key);
        if (!norm.Contains('\\'))
            return new SafetyVerdict(false, "注册表根键，永久拒绝");

        foreach (var blocked in BlockedRegPrefixes)
        {
            if (PathHasPrefix(norm, blocked))
                return new SafetyVerdict(false, "系统关键注册表键，永久拒绝");
        }

        // 在受保护容器键（如 ...\Run）下禁止删空值名
        if (ProtectedContainerRegKeys.Contains(norm) && string.IsNullOrWhiteSpace(valueName))
            return new SafetyVerdict(false, "禁止删除受保护注册表容器键的默认值");

        if (PathHasPrefix(norm, SandboxRegRoot))
            return new SafetyVerdict(true, "sandbox");

        if (!allowReal)
            return new SafetyVerdict(false, "不在沙箱内，且未启用真实模式（--allow-real）");

        return new SafetyVerdict(true, "allow-real");
    }
}

namespace OpenUninstall.Core;

/// <summary>
/// 纵深防御三态安全红线闸门（防系统损坏、防注册表破坏、防蓝屏）：
/// 1) 系统核心目录、引导/EFI、Windows 安全组件、内核驱动文件 (.sys)、受保护用户容器（含重定向 SpecialFolder）、
///    自身回收站/备份目录、父目录 NTFS 符号链接/联接点逃逸、核心系统/MSI/COM 接口注册表枝永久拒绝（任何参数不可绕过）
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
        @"\efi",
        @"\boot",
        @"\recovery",
        @"\perflogs",
        @"\program files\windowsapps",
        @"\program files\windows defender",
        @"\program files\windows security",
        @"\program files\windowspowershell",
        @"\program files (x86)\windows defender",
        @"\program files (x86)\microsoft\edgewebview",
        @"\programdata\microsoft",
        @"\programdata\package cache"
    };

    private static readonly HashSet<string> BlockedBootRootFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "bootmgr", "bootnxt", "bootmgr.efi", "ntldr", "pagefile.sys", "hiberfil.sys", "swapfile.sys"
    };

    private static readonly string[] ProtectedRelativeContainers =
    {
        @"\users",
        @"\program files",
        @"\program files (x86)",
        @"\program files\common files",
        @"\program files (x86)\common files",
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
        @"hkey_local_machine\software\microsoft\windows nt",
        @"hkey_local_machine\software\wow6432node\microsoft\windows nt",
        @"hkey_local_machine\software\microsoft\windows\currentversion\installer",
        @"hkey_local_machine\software\wow6432node\microsoft\windows\currentversion\installer",
        @"hkey_local_machine\software\microsoft\windows\currentversion\shareddlls",
        @"hkey_local_machine\software\classes\installer",
        @"hkey_local_machine\software\classes\interface",
        @"hkey_local_machine\software\classes\wow6432node\interface",
        @"hkey_local_machine\software\policies",
        @"hkey_local_machine\software\wow6432node\policies",
        @"hkey_local_machine\software\microsoft\cryptography",
        @"hkey_local_machine\software\microsoft\windows defender",
        @"hkey_local_machine\software\microsoft\ole",
        @"hkey_local_machine\software\microsoft\rpc",
        @"hkey_local_machine\software\microsoft\com3",
        @"hkey_local_machine\software\microsoft\wbem",
        @"hkey_local_machine\software\microsoft\net framework setup",
        @"hkey_local_machine\software\microsoft\windowsupdate",
        @"hkey_local_machine\software\microsoft\directx",
        @"hkey_local_machine\software\microsoft\drivers",
        @"hkey_local_machine\software\microsoft\systemcertificates",
        @"hkey_current_user\software\microsoft\windows nt",
        @"hkey_current_user\software\policies",
        @"hkey_current_user\software\classes\interface",
        @"hkey_current_user\control panel",
        @"hkey_current_user\environment",
        @"hkey_classes_root\installer",
        @"hkey_classes_root\interface",
        @"hkey_users\.default"
    };

    private static readonly HashSet<string> ProtectedContainerRegKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        @"hkey_local_machine\software",
        @"hkey_local_machine\software\classes",
        @"hkey_local_machine\software\classes\clsid",
        @"hkey_local_machine\software\classes\typelib",
        @"hkey_local_machine\software\classes\appid",
        @"hkey_local_machine\software\classes\wow6432node",
        @"hkey_local_machine\software\classes\wow6432node\clsid",
        @"hkey_local_machine\software\classes\wow6432node\typelib",
        @"hkey_local_machine\software\wow6432node",
        @"hkey_local_machine\software\wow6432node\classes",
        @"hkey_local_machine\software\microsoft",
        @"hkey_local_machine\software\microsoft\windows",
        @"hkey_local_machine\software\microsoft\windows\currentversion",
        @"hkey_local_machine\software\microsoft\windows\currentversion\uninstall",
        @"hkey_local_machine\software\microsoft\windows\currentversion\run",
        @"hkey_local_machine\software\microsoft\windows\currentversion\runonce",
        @"hkey_local_machine\software\microsoft\windows\currentversion\explorer",
        @"hkey_local_machine\software\microsoft\windows\currentversion\app paths",
        @"hkey_local_machine\software\wow6432node\microsoft",
        @"hkey_local_machine\software\wow6432node\microsoft\windows",
        @"hkey_local_machine\software\wow6432node\microsoft\windows\currentversion",
        @"hkey_local_machine\software\wow6432node\microsoft\windows\currentversion\uninstall",
        @"hkey_local_machine\software\wow6432node\microsoft\windows\currentversion\run",
        @"hkey_local_machine\software\wow6432node\microsoft\windows\currentversion\runonce",
        @"hkey_local_machine\software\wow6432node\microsoft\windows\currentversion\explorer",
        @"hkey_local_machine\software\wow6432node\microsoft\windows\currentversion\app paths",
        @"hkey_current_user\software",
        @"hkey_current_user\software\classes",
        @"hkey_current_user\software\classes\clsid",
        @"hkey_current_user\software\classes\typelib",
        @"hkey_current_user\software\microsoft",
        @"hkey_current_user\software\microsoft\windows",
        @"hkey_current_user\software\microsoft\windows\currentversion",
        @"hkey_current_user\software\microsoft\windows\currentversion\uninstall",
        @"hkey_current_user\software\microsoft\windows\currentversion\run",
        @"hkey_current_user\software\microsoft\windows\currentversion\runonce",
        @"hkey_current_user\software\microsoft\windows\currentversion\explorer",
        @"hkey_classes_root\clsid",
        @"hkey_classes_root\typelib",
        @"hkey_classes_root\appid",
        @"hkey_classes_root\*",
        @"hkey_classes_root\directory",
        @"hkey_classes_root\folder",
        @"hkey_classes_root\drive",
        @"hkey_classes_root\exefile",
        @"hkey_classes_root\lnkfile"
    };

    /// <summary>
    /// 严禁整树删除的一级系统/硬件厂商注册表根键（SOFTWARE\&lt;Vendor&gt; 或 SOFTWARE\Wow6432Node\&lt;Vendor&gt;）
    /// </summary>
    public static readonly HashSet<string> ProtectedVendorRootNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Windows", "Intel", "NVIDIA Corporation", "AMD", "ATI", "ATI Technologies",
        "Realtek", "Realtek Semiconductor Corp.", "ASUS", "ASUSTeK Computer Inc.",
        "Qualcomm", "Broadcom", "Synaptics", "Logitech", "Dell", "HP", "Lenovo",
        "ODBC", "Policies", "Classes", "Clients", "RegisteredApplications",
        "Khronos", "Vulkan", "OpenCL", "DirectX", "Wow6432Node", "Partners"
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

    /// <summary>
    /// 沿路径的已存在祖先逐层解析 NTFS 符号链接 / 联接点，防止通过父目录软链逃逸到系统或受保护目录。
    /// </summary>
    public static string ResolveRealAncestorPath(string canonicalPath)
    {
        if (string.IsNullOrEmpty(canonicalPath))
            return string.Empty;

        try
        {
            var current = canonicalPath;
            var tailParts = new Stack<string>();
            var isFirst = true;

            while (!string.IsNullOrEmpty(current) && !IsDriveRoot(current))
            {
                if (!isFirst && Directory.Exists(current))
                {
                    if (IsReparsePoint(current))
                    {
                        var resolved = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true);
                        if (resolved != null)
                        {
                            var baseReal = CanonicalizePath(resolved.FullName);
                            while (tailParts.Count > 0)
                                baseReal = Path.Combine(baseReal, tailParts.Pop());
                            return CanonicalizePath(baseReal);
                        }
                    }
                }

                isFirst = false;
                var leaf = Path.GetFileName(current);
                if (!string.IsNullOrEmpty(leaf))
                    tailParts.Push(leaf);
                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || parent.Equals(current, StringComparison.OrdinalIgnoreCase))
                    break;
                current = parent;
            }
        }
        catch
        {
            // 回退至规范路径
        }

        return canonicalPath;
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
            @"%USERPROFILE%\Pictures",
            @"%USERPROFILE%\Videos",
            @"%USERPROFILE%\Music",
            @"%USERPROFILE%\OneDrive",
            @"%USERPROFILE%\Favorites",
            @"%USERPROFILE%\Contacts",
            @"%USERPROFILE%\Saved Games",
            @"%USERPROFILE%\Links",
            @"%USERPROFILE%\Searches",
            @"%USERPROFILE%\AppData",
            @"%USERPROFILE%\AppData\LocalLow",
            "%APPDATA%",
            @"%APPDATA%\Microsoft",
            "%LOCALAPPDATA%",
            @"%LOCALAPPDATA%\Microsoft",
            @"%LOCALAPPDATA%\Packages",
            @"%LOCALAPPDATA%\Programs",
            "%ProgramData%",
            @"%ProgramData%\Microsoft",
            "%PUBLIC%",
            @"%PUBLIC%\Desktop",
            @"%PUBLIC%\Documents",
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

        // 动态保护 Windows 重定向后的已知文件夹（例如迁移到 D:\ 或 OneDrive 的图片/文档/桌面）
        Environment.SpecialFolder[] specialFolders =
        {
            Environment.SpecialFolder.UserProfile,
            Environment.SpecialFolder.Desktop,
            Environment.SpecialFolder.DesktopDirectory,
            Environment.SpecialFolder.MyDocuments,
            Environment.SpecialFolder.MyPictures,
            Environment.SpecialFolder.MyVideos,
            Environment.SpecialFolder.MyMusic,
            Environment.SpecialFolder.Favorites,
            Environment.SpecialFolder.ApplicationData,
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.CommonApplicationData,
            Environment.SpecialFolder.CommonDesktopDirectory,
            Environment.SpecialFolder.CommonDocuments,
            Environment.SpecialFolder.CommonPictures,
            Environment.SpecialFolder.CommonVideos,
            Environment.SpecialFolder.CommonMusic,
            Environment.SpecialFolder.StartMenu,
            Environment.SpecialFolder.CommonStartMenu,
            Environment.SpecialFolder.Programs,
            Environment.SpecialFolder.CommonPrograms,
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.CommonProgramFiles,
            Environment.SpecialFolder.CommonProgramFilesX86
        };
        foreach (var sf in specialFolders)
        {
            var sfPath = CanonicalizePath(Environment.GetFolderPath(sf));
            if (!string.IsNullOrEmpty(sfPath) && sfPath.Equals(full, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        // 保护 OpenUninstall 自身的回收站与备份目录
        var trashRoot = CanonicalizePath(CorePaths.TrashRootDir);
        var backupRoot = CanonicalizePath(CorePaths.BackupRootDir);
        var baseData = CanonicalizePath(CorePaths.BaseDataDir);
        if ((!string.IsNullOrEmpty(trashRoot) && PathHasPrefix(full, trashRoot)) ||
            (!string.IsNullOrEmpty(backupRoot) && PathHasPrefix(full, backupRoot)) ||
            (!string.IsNullOrEmpty(baseData) && full.Equals(baseData, StringComparison.OrdinalIgnoreCase)))
            return true;

        return false;
    }

    private static SafetyVerdict CheckSingleCanonicalPathPermanentRules(string full, bool inSandbox)
    {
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

        // 拦截磁盘根目录引导/分页系统文件（bootmgr / pagefile.sys / hiberfil.sys 等）
        var parentDir = Path.GetDirectoryName(full);
        var leafName = Path.GetFileName(full);
        if (!string.IsNullOrEmpty(parentDir) && IsDriveRoot(parentDir) && BlockedBootRootFiles.Contains(leafName))
            return new SafetyVerdict(false, "系统引导或内核分页文件，永久拒绝");

        // 防蓝屏红线：严禁清理/删除任意内核驱动 (.sys) 文件（沙箱测试路径除外）
        if (!inSandbox && leafName.EndsWith(".sys", StringComparison.OrdinalIgnoreCase))
            return new SafetyVerdict(false, "内核驱动文件 (.sys)，禁止删除以防系统蓝屏");

        if (IsProtectedContainerPath(full))
            return new SafetyVerdict(false, "受保护的系统、用户容器或备份根目录，永久拒绝");

        return new SafetyVerdict(true, "permanent-ok");
    }

    public static SafetyVerdict CheckPath(string? path, bool allowReal)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new SafetyVerdict(false, "空路径");

        var full = CanonicalizePath(path);
        var realResolved = ResolveRealAncestorPath(full);
        var inSandbox = PathHasPrefix(full, SandboxDir) && PathHasPrefix(realResolved, SandboxDir);

        var perm = CheckSingleCanonicalPathPermanentRules(full, inSandbox);
        if (!perm.Allowed)
            return perm;

        if (!realResolved.Equals(full, StringComparison.OrdinalIgnoreCase))
        {
            var realPerm = CheckSingleCanonicalPathPermanentRules(realResolved, inSandbox);
            if (!realPerm.Allowed)
                return new SafetyVerdict(false, $"父路径包含符号链接指向受保护区域（{realPerm.Reason}），永久拒绝");
        }

        if (inSandbox)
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

    /// <summary>
    /// 判断是否为 SOFTWARE\&lt;Vendor&gt; 或 SOFTWARE\Wow6432Node\&lt;Vendor&gt; 一级厂商根键，并返回厂商名。
    /// </summary>
    public static bool TryGetTopLevelSoftwareVendor(string normKey, out string vendorName)
    {
        vendorName = string.Empty;
        string[] prefixes =
        {
            @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432NODE\",
            @"HKEY_CURRENT_USER\SOFTWARE\WOW6432NODE\",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\",
            @"HKEY_CURRENT_USER\SOFTWARE\"
        };
        foreach (var p in prefixes)
        {
            if (normKey.StartsWith(p, StringComparison.OrdinalIgnoreCase))
            {
                var rest = normKey[p.Length..];
                if (!string.IsNullOrEmpty(rest) && !rest.Contains('\\'))
                {
                    vendorName = rest;
                    return true;
                }
                return false;
            }
        }
        return false;
    }

    public static bool IsClassesShellOrPersistentHandler(string normKey)
    {
        if (!normKey.StartsWith(@"HKEY_LOCAL_MACHINE\SOFTWARE\CLASSES\", StringComparison.OrdinalIgnoreCase) &&
            !normKey.StartsWith(@"HKEY_CURRENT_USER\SOFTWARE\CLASSES\", StringComparison.OrdinalIgnoreCase) &&
            !normKey.StartsWith(@"HKEY_CLASSES_ROOT\", StringComparison.OrdinalIgnoreCase))
            return false;

        return normKey.Contains(@"\ShellEx", StringComparison.OrdinalIgnoreCase) ||
               normKey.EndsWith(@"\PersistentHandler", StringComparison.OrdinalIgnoreCase);
    }

    public static SafetyVerdict CheckRegistryKey(string? key, bool allowReal)
    {
        if (string.IsNullOrWhiteSpace(key))
            return new SafetyVerdict(false, "空注册表键名");

        var norm = NormalizeRegKey(key);
        if (!norm.Contains('\\'))
            return new SafetyVerdict(false, "注册表根键，永久拒绝");

        if (norm.Contains("..", StringComparison.Ordinal))
            return new SafetyVerdict(false, "注册表键名包含非法相对段，永久拒绝");

        foreach (var blocked in BlockedRegPrefixes)
        {
            if (PathHasPrefix(norm, blocked))
                return new SafetyVerdict(false, "系统/MSI/COM 核心注册表键，永久拒绝");
        }

        if (ProtectedContainerRegKeys.Contains(norm))
            return new SafetyVerdict(false, "受保护的注册表容器根键，永久拒绝");

        if (IsClassesShellOrPersistentHandler(norm))
            return new SafetyVerdict(false, "系统资源管理器 ShellEx / PersistentHandler 扩展键，禁止删除以防 Explorer 异常");

        if (TryGetTopLevelSoftwareVendor(norm, out var vendor) && ProtectedVendorRootNames.Contains(vendor))
            return new SafetyVerdict(false, $"受保护的硬件/系统厂商根键（{vendor}），禁止整树删除");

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
                return new SafetyVerdict(false, "系统核心注册表键，永久拒绝");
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

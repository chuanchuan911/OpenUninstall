using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace OpenUninstall.Core;

/// <summary>
/// 纵深防御三态安全红线闸门（防系统损坏、防注册表破坏、防蓝屏）：
/// 1) 系统核心目录、引导/EFI、Windows 安全组件、内核驱动文件 (.sys) 及含 .sys 的目录、
///    受保护用户容器（含重定向 SpecialFolder/Downloads）、自身回收站/备份目录、
///    设备命名空间 (\\.\ / \??\ / Volume{GUID} / GLOBALROOT) / UNC / ADS / 8.3 短路径绕过、
///    多跳父目录 NTFS 符号链接/联接点/subst 逃逸、卷挂载点、核心系统/MSI/COM/Classes/Wow6432Node/HKU 注册表枝永久拒绝（任何参数不可绕过）
/// 2) 沙箱内目标默认允许（供安全测试与演练）
/// 3) 沙箱外真实目标必须显式允许（allowReal = true）
/// </summary>
public static class SafetyGate
{
    public const string SandboxDirName = "openuninstall-sandbox";
    public const string SandboxRegRoot = @"HKEY_CURRENT_USER\Software\OpenUninstall";

    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint FILE_SHARE_DELETE = 0x00000004;
    private const uint OPEN_EXISTING = 3;
    private const uint VOLUME_NAME_DOS = 0x0;
    private const uint INVALID_FILE_ATTRIBUTES = 0xFFFFFFFF;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
    private const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400;
    internal const uint IO_REPARSE_TAG_MOUNT_POINT = 0xA0000003;
    internal const uint IO_REPARSE_TAG_SYMLINK = 0xA000000C;
    internal const uint IO_REPARSE_TAG_APPEXECLINK = 0x8000001B;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);
    private static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");

    public enum ReparseKind
    {
        None,
        SymlinkOrJunction,
        CloudPlaceholder,
        AppExecLink,
        Other
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
    private struct WIN32_FIND_DATAW
    {
        public uint dwFileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint dwReserved0; // Reparse tag when FILE_ATTRIBUTE_REPARSE_POINT is set
        public uint dwReserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string cFileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
        public string cAlternateFileName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFileW(string lpFileName, out WIN32_FIND_DATAW lpFindFileData);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FindClose(IntPtr hFindFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileAttributesW(string lpFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetDriveTypeW(string lpRootPathName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(string lpszShortPath, StringBuilder lpszLongPath, uint cchBuffer);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        IntPtr hFile,
        StringBuilder lpszFilePath,
        uint cchFilePath,
        uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPointW(
        string lpszVolumeMountPoint,
        StringBuilder lpszVolumeName,
        uint cchBufferLength);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(
        [MarshalAs(UnmanagedType.LPStruct)] Guid rfid,
        uint dwFlags,
        IntPtr hToken,
        out IntPtr ppszPath);

    private static readonly string[] BlockedRelativePaths =
    {
        @"\windows",
        @"\$recycle.bin",
        @"\system volume information",
        @"\efi",
        @"\boot",
        @"\recovery",
        @"\perflogs",
        @"\windowsapps",
        @"\wpsystem",
        @"\config.msi",
        @"\program files\windowsapps",
        @"\program files\windows defender",
        @"\program files\windows security",
        @"\program files\windowspowershell",
        @"\program files\windows nt",
        @"\program files\windows mail",
        @"\program files\windows media player",
        @"\program files\windows photo viewer",
        @"\program files\microsoft\edge",
        @"\program files\microsoft\edgewebview",
        @"\program files\common files\installshield",
        @"\program files (x86)\windowsapps",
        @"\program files (x86)\windows defender",
        @"\program files (x86)\windows security",
        @"\program files (x86)\windowspowershell",
        @"\program files (x86)\windows nt",
        @"\program files (x86)\microsoft\edge",
        @"\program files (x86)\microsoft\edgewebview",
        @"\program files (x86)\common files\installshield",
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
        @"\users\public",
        @"\users\public\desktop",
        @"\users\public\documents",
        @"\program files",
        @"\program files (x86)",
        @"\program files\microsoft",
        @"\program files (x86)\microsoft",
        @"\program files\common files",
        @"\program files\common files\microsoft shared",
        @"\program files\installshield installation information",
        @"\program files (x86)\common files",
        @"\program files (x86)\common files\microsoft shared",
        @"\program files (x86)\installshield installation information",
        @"\programdata",
        @"\programdata\microsoft\windows\start menu\programs\startup",
        @"\windows\system32\tasks"
    };

    private static readonly string[] BlockedRegPrefixes =
    {
        @"hkey_local_machine\sam",
        @"hkey_local_machine\security",
        @"hkey_local_machine\system",
        @"hkey_local_machine\hardware",
        @"hkey_local_machine\components",
        @"hkey_local_machine\drivers",
        @"hkey_local_machine\schema",
        @"hkey_local_machine\bcd00000000",
        @"hkey_local_machine\software\microsoft\windows nt",
        @"hkey_local_machine\software\microsoft\windows\currentversion\installer",
        @"hkey_local_machine\software\microsoft\windows\currentversion\shareddlls",
        @"hkey_local_machine\software\microsoft\windows\currentversion\sidebyside",
        @"hkey_local_machine\software\microsoft\windows\currentversion\component based servicing",
        @"hkey_local_machine\software\microsoft\windows\currentversion\explorer\shelliconoverlayidentifiers",
        @"hkey_local_machine\software\microsoft\windows\currentversion\explorer\shellextensions",
        @"hkey_local_machine\software\microsoft\windows\currentversion\explorer\shell extensions",
        @"hkey_local_machine\software\microsoft\windows\currentversion\shell extensions",
        @"hkey_local_machine\software\microsoft\windows\currentversion\explorer\shell folders",
        @"hkey_local_machine\software\microsoft\windows\currentversion\explorer\user shell folders",
        @"hkey_local_machine\software\microsoft\windows\currentversion\policies",
        @"hkey_local_machine\software\microsoft\windows\currentversion\wdf",
        @"hkey_local_machine\software\classes\installer",
        @"hkey_local_machine\software\classes\interface",
        @"hkey_local_machine\software\policies",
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
        @"hkey_current_user\software\microsoft\windows\currentversion\installer",
        @"hkey_current_user\software\microsoft\windows\currentversion\policies",
        @"hkey_current_user\software\microsoft\windows\currentversion\shell extensions",
        @"hkey_current_user\software\microsoft\windows\currentversion\explorer\shelliconoverlayidentifiers",
        @"hkey_current_user\software\microsoft\windows\currentversion\explorer\shellextensions",
        @"hkey_current_user\software\microsoft\windows\currentversion\explorer\shell extensions",
        @"hkey_current_user\software\microsoft\windows\currentversion\explorer\shell folders",
        @"hkey_current_user\software\microsoft\windows\currentversion\explorer\user shell folders",
        @"hkey_current_user\software\microsoft\windows\currentversion\explorer\fileexts",
        @"hkey_current_user\software\microsoft\windows\shell",
        @"hkey_current_user\software\microsoft\windows\shellnoroam",
        @"hkey_current_user\software\microsoft\systemcertificates",
        @"hkey_current_user\software\policies",
        @"hkey_current_user\software\classes\interface",
        @"hkey_current_user\software\classes\installer",
        @"hkey_current_user\control panel",
        @"hkey_current_user\environment",
        @"hkey_current_user\volatile environment",
        @"hkey_current_user\system",
        @"hkey_classes_root\installer",
        @"hkey_classes_root\interface",
        @"hkey_users\.default",
        @"hkey_users\s-1-5-18",
        @"hkey_users\s-1-5-19",
        @"hkey_users\s-1-5-20",
        @"hkey_users\.default_classes",
        @"hkey_users\s-1-5-18_classes",
        @"hkey_users\s-1-5-19_classes",
        @"hkey_users\s-1-5-20_classes",
        @"hkey_current_config"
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
        @"hkey_local_machine\software\classes\wow6432node\appid",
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
        @"hkey_local_machine\software\registeredapplications",
        @"hkey_current_user\software",
        @"hkey_current_user\software\registeredapplications",
        @"hkey_current_user\software\classes",
        @"hkey_current_user\software\classes\clsid",
        @"hkey_current_user\software\classes\typelib",
        @"hkey_current_user\software\classes\appid",
        @"hkey_current_user\software\classes\wow6432node",
        @"hkey_current_user\software\microsoft",
        @"hkey_current_user\software\microsoft\windows",
        @"hkey_current_user\software\microsoft\windows\currentversion",
        @"hkey_current_user\software\microsoft\windows\currentversion\uninstall",
        @"hkey_current_user\software\microsoft\windows\currentversion\run",
        @"hkey_current_user\software\microsoft\windows\currentversion\runonce",
        @"hkey_current_user\software\microsoft\windows\currentversion\explorer",
        @"hkey_current_user\software\microsoft\windows\currentversion\app paths",
        @"hkey_classes_root\clsid",
        @"hkey_classes_root\typelib",
        @"hkey_classes_root\appid"
    };

    private static readonly string[] ClassesRootPrefixes =
    {
        @"HKEY_LOCAL_MACHINE\SOFTWARE\CLASSES\WOW6432NODE\",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432NODE\CLASSES\",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\CLASSES\",
        @"HKEY_CURRENT_USER\SOFTWARE\CLASSES\WOW6432NODE\",
        @"HKEY_CURRENT_USER\SOFTWARE\WOW6432NODE\CLASSES\",
        @"HKEY_CURRENT_USER\SOFTWARE\CLASSES\",
        @"HKEY_CLASSES_ROOT\WOW6432NODE\",
        @"HKEY_CLASSES_ROOT\"
    };

    /// <summary>
    /// 严禁删除或修改其自身及任意子键/值的系统可执行与核心文件关联子树（如 exefile\shell\open\command、.exe 等），
    /// 破坏后将立即导致 Windows 无法启动任意 .exe/.msi/.bat/.lnk 程序。
    /// </summary>
    private static readonly string[] BlockedClassesSubTrees =
    {
        "exefile", "lnkfile", "batfile", "cmdfile", "msifile", "msi.package", "regfile", "dllfile", "sysfile",
        "comfile", "scrfile", "piffile", "mscfile", "mspfile", "microsoft.powershellscript.1", "internetshortcut",
        ".exe", ".dll", ".sys", ".msi", ".lnk", ".bat", ".cmd", ".reg", ".com", ".scr", ".ps1",
        ".msc", ".msp", ".pif", ".url", ".cpl"
    };

    /// <summary>
    /// 严禁整树删除或修改值的 Classes 一级/壳菜单容器键（其下特定应用的合法子键如 CLSID\{app}、Directory\shell\SomeApp 仍由其他规则把关）。
    /// </summary>
    private static readonly HashSet<string> ProtectedClassesContainers = new(StringComparer.OrdinalIgnoreCase)
    {
        "clsid", "typelib", "appid", "wow6432node",
        "*", "directory", "folder", "drive", "allfilesystemobjects", "unknown",
        "systemfileassociations", "applications",
        "virtualstore", @"virtualstore\machine", @"virtualstore\machine\software",
        "protocols", @"protocols\handler", @"protocols\filter", "mime", @"mime\database", @"mime\database\content type",
        @"*\shell",
        @"directory\shell",
        @"directory\background",
        @"directory\background\shell",
        @"folder\shell",
        @"drive\shell",
        @"allfilesystemobjects\shell",
        @"desktopbackground",
        @"desktopbackground\shell",
        @"unknown\shell",
        @"libraryfolder",
        @"libraryfolder\shell",
        @"libraryfolder\background",
        @"libraryfolder\background\shell"
    };

    private static readonly HashSet<string> ValidRegHives = new(StringComparer.OrdinalIgnoreCase)
    {
        "HKEY_LOCAL_MACHINE",
        "HKEY_CURRENT_USER",
        "HKEY_CLASSES_ROOT",
        "HKEY_USERS",
        "HKEY_CURRENT_CONFIG"
    };

    /// <summary>
    /// 保护一级系统/硬件厂商注册表根键（SOFTWARE\&lt;Vendor&gt; 或 SOFTWARE\Wow6432Node\&lt;Vendor&gt;）及其直接值。
    /// </summary>
    public static readonly HashSet<string> ProtectedVendorRootNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Microsoft Corporation", "Windows", "Intel", "NVIDIA Corporation", "AMD", "ATI", "ATI Technologies",
        "Realtek", "Realtek Semiconductor Corp.", "ASUS", "ASUSTeK Computer Inc.",
        "Qualcomm", "Atheros", "Broadcom", "MediaTek", "Killer", "Rivet Networks",
        "Synaptics", "Elan", "ELANTECH", "ALPS", "Goodix", "DisplayLink",
        "Logitech", "Dell", "HP", "Lenovo", "Dolby", "Nahimic", "A-Volute", "Creative Tech",
        "VMware, Inc.", "Oracle",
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

    private static string? GetDownloadsFolderPath()
    {
        try
        {
            const uint KF_FLAG_DONT_VERIFY = 0x4000;
            if (SHGetKnownFolderPath(FolderIdDownloads, KF_FLAG_DONT_VERIFY, IntPtr.Zero, out var ptr) == 0 && ptr != IntPtr.Zero)
            {
                try { return Marshal.PtrToStringUni(ptr); }
                finally { Marshal.FreeCoTaskMem(ptr); }
            }
        }
        catch
        {
            // ignore
        }
        return null;
    }

    private static bool ContainsControlChars(string s)
    {
        foreach (var ch in s)
        {
            if (ch < 0x20) return true;
        }
        return false;
    }

    /// <summary>
    /// 去除每个路径段尾部会被 Win32 API 静默忽略的点号和空格（防 C:\Windows. / D:\drv.sys. 绕过）。
    /// </summary>
    private static string NormalizeWin32SegmentTrails(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath) || fullPath.Length <= 3)
            return fullPath;

        var prefix = fullPath[..3]; // e.g., C:\
        var rest = fullPath[3..];
        var parts = rest.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            var trimmed = parts[i].TrimEnd('.', ' ');
            if (!string.IsNullOrEmpty(trimmed))
                parts[i] = trimmed;
        }
        return parts.Length == 0 ? prefix : prefix + string.Join('\\', parts);
    }

    /// <summary>
    /// 为 Win32 P/Invoke 补全长路径前缀（>=240 字符时加 \\?\），避免 >260 字符路径上
    /// CreateFileW / GetLongPathNameW / GetVolumeNameForVolumeMountPointW 失败导致符号链接检查退化为 Fail-Open。
    /// </summary>
    private static string ToWin32ExtendedPath(string path)
    {
        if (string.IsNullOrEmpty(path) ||
            path.Length < 240 ||
            path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return path;

        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\')
            return @"\\?\" + path;

        return path;
    }

    /// <summary>
    /// 将 8.3 短文件名（如 C:\PROGRA~1）展开为完整长路径（沿已存在祖先逐级展开）。
    /// </summary>
    private static string ExpandLongPath(string canonicalPath)
    {
        if (string.IsNullOrEmpty(canonicalPath) || IsDriveRoot(canonicalPath))
            return canonicalPath;

        try
        {
            var current = canonicalPath;
            var tailParts = new Stack<string>();
            while (!string.IsNullOrEmpty(current) && !IsDriveRoot(current))
            {
                if (File.Exists(current) || Directory.Exists(current))
                {
                    var winPath = ToWin32ExtendedPath(current);
                    var sb = new StringBuilder(Math.Max(1024, winPath.Length + 256));
                    var len = GetLongPathNameW(winPath, sb, (uint)sb.Capacity);
                    if (len > sb.Capacity)
                    {
                        sb = new StringBuilder((int)len + 1);
                        len = GetLongPathNameW(winPath, sb, (uint)sb.Capacity);
                    }
                    if (len > 0 && len < sb.Capacity)
                    {
                        var expanded = sb.ToString();
                        if (expanded.StartsWith(@"\\?\", StringComparison.Ordinal))
                            expanded = expanded[4..];
                        while (tailParts.Count > 0)
                            expanded = Path.Combine(expanded, tailParts.Pop());
                        return expanded.Length > 3 ? expanded.TrimEnd('\\') : expanded;
                    }
                    break;
                }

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
            // ignore
        }

        return canonicalPath;
    }

    private static string? TryGetFinalPathByHandle(string existingPath)
    {
        var winPath = ToWin32ExtendedPath(existingPath);
        var handle = CreateFileW(
            winPath,
            0, // metadata query only — succeeds even without read/write permission
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS,
            IntPtr.Zero);

        if (handle == INVALID_HANDLE_VALUE || handle == IntPtr.Zero)
            return null;

        try
        {
            var sb = new StringBuilder(Math.Max(1024, winPath.Length + 256));
            var len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, VOLUME_NAME_DOS);
            if (len > sb.Capacity)
            {
                sb = new StringBuilder((int)len + 1);
                len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, VOLUME_NAME_DOS);
            }
            if (len == 0 || len >= sb.Capacity)
                return null;

            var raw = sb.ToString();
            if (raw.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                raw = @"\\" + raw[8..];
            else if (raw.StartsWith(@"\\?\", StringComparison.Ordinal))
                raw = raw[4..];
            return raw.Length > 3 ? raw.TrimEnd('\\') : raw;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    // 调用方可能先规范化再交给闸门，也可能检查后再规范化。禁止二次展开改变目标。
    private static string ExpandPathArgument(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath) || ContainsControlChars(rawPath))
            return string.Empty;

        var s = Environment.ExpandEnvironmentVariables(rawPath.Trim()).Trim('"').Trim();
        if (string.IsNullOrWhiteSpace(s) || ContainsControlChars(s) ||
            (s.Contains('%') && Environment.ExpandEnvironmentVariables(s) != s))
            return string.Empty;
        return s.Replace('/', '\\');
    }

    // Scanner output, trash payloads and recovery manifests contain actual
    // filesystem names, not command arguments. Never expand a literal %VAR%.
    internal static bool IsLiteralAbsolutePath(string? path) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) &&
        !ContainsControlChars(path) && path.Trim() == path && !path.Contains('"') &&
        (!path.Contains('%') || Environment.ExpandEnvironmentVariables(path) == path) &&
        string.Concat(path.EnumerateRunes().Select(rune => rune.ToString())) == path;

    public static string CanonicalizePath(string? rawPath)
    {
        var s = ExpandPathArgument(rawPath);
        if (s.StartsWith(@"\\?\", StringComparison.Ordinal) || s.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            var tail = s[4..];
            if (tail.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase))
                s = @"\\" + tail[4..];
            else
                s = tail;
        }
        if (string.IsNullOrWhiteSpace(s))
            return string.Empty;

        try
        {
            var full = Path.GetFullPath(s);
            full = full.Length > 3 ? full.TrimEnd('\\') : full;
            if (full.Length >= 3 && char.IsAsciiLetter(full[0]) && full[1] == ':' && full[2] == '\\')
            {
                full = NormalizeWin32SegmentTrails(full);
                full = ExpandLongPath(full);
                full = NormalizeWin32SegmentTrails(full);
            }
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
            if (string.IsNullOrWhiteSpace(path))
                return false;
            var attrs = GetFileAttributesW(ToWin32ExtendedPath(path));
            return attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
        }
        catch
        {
            return false;
        }
    }

    internal static ReparseKind ClassifyReparseTag(uint tag)
    {
        if (tag is IO_REPARSE_TAG_SYMLINK or IO_REPARSE_TAG_MOUNT_POINT)
            return ReparseKind.SymlinkOrJunction;
        if (tag == IO_REPARSE_TAG_APPEXECLINK)
            return ReparseKind.AppExecLink;
        // Windows Cloud Files / OneDrive Files On-Demand (IO_REPARSE_TAG_CLOUD = 0x9000001A .. 0x9000F01A)
        if ((tag & 0xFFFF0FFF) == 0x9000001A)
            return ReparseKind.CloudPlaceholder;
        return ReparseKind.Other;
    }

    public static bool TryGetReparseTag(string path, out uint tag)
    {
        tag = 0;
        if (string.IsNullOrWhiteSpace(path) || IsDriveRoot(path))
            return false;
        try
        {
            var trimmed = path.Length > 3 ? path.TrimEnd('\\') : path;
            var hFind = FindFirstFileW(ToWin32ExtendedPath(trimmed), out var data);
            if (hFind == INVALID_HANDLE_VALUE || hFind == IntPtr.Zero)
                return false;
            try
            {
                if ((data.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) == 0)
                    return false;
                tag = data.dwReserved0;
                return true;
            }
            finally
            {
                FindClose(hFind);
            }
        }
        catch
        {
            return false;
        }
    }

    public static ReparseKind GetReparseKind(string path)
    {
        if (!IsReparsePoint(path))
            return ReparseKind.None;
        return TryGetReparseTag(path, out var tag) ? ClassifyReparseTag(tag) : ReparseKind.Other;
    }

    // 仅缺失的路径段允许向上解析，便于检查尚不存在的还原目标。
    private static bool IsMissingPathError(int error) => error is 2 or 3; // FILE_NOT_FOUND / PATH_NOT_FOUND

    internal static bool IsUnsafeOrNonDosLinkTarget(string? rawLinkTarget)
    {
        if (string.IsNullOrWhiteSpace(rawLinkTarget) || ContainsControlChars(rawLinkTarget))
            return true;

        var t = rawLinkTarget.Trim();
        if (t.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            var tail = t[4..];
            return tail.Length < 3 || !char.IsAsciiLetter(tail[0]) || tail[1] != ':' || tail[2] != '\\';
        }

        // 拒绝任何 NT/设备/UNC/驱动器相对根路径，以及 .NET GetLinkTarget 剥离 \??\ 后残留的 Volume{GUID}\ / GLOBALROOT\ / Device\ 命名空间
        // （否则 DirectoryInfo.ResolveLinkTarget 会将 Volume{...}\... 或 GLOBALROOT\... 按当前工作目录拼接成虚假安全路径，导致 Fail-Open！）
        if (t.StartsWith('\\') || t.StartsWith('/'))
            return true;

        if (t.StartsWith("Volume{", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("GLOBALROOT", StringComparison.OrdinalIgnoreCase) ||
            t.StartsWith(@"GLOBALROOT\", StringComparison.OrdinalIgnoreCase) ||
            t.StartsWith("GLOBALROOT/", StringComparison.OrdinalIgnoreCase) ||
            t.StartsWith(@"Device\", StringComparison.OrdinalIgnoreCase) ||
            t.StartsWith("Device/", StringComparison.OrdinalIgnoreCase))
            return true;

        // 拒绝盘符相对路径如 C:foo
        if (t.Length >= 2 && char.IsAsciiLetter(t[0]) && t[1] == ':' && (t.Length < 3 || (t[2] != '\\' && t[2] != '/')))
            return true;

        return false;
    }

    private static bool IsStandardDrivePath(string path)
    {
        return path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\';
    }

    /// <summary>
    /// 检测目录是否为卷挂载点（挂载了其他磁盘分区的文件夹），避免误卸载卷挂载点。
    /// </summary>
    public static bool IsVolumeMountPoint(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || IsDriveRoot(path))
            return false;
        if (!Directory.Exists(path) || !IsReparsePoint(path))
            return false;

        try
        {
            var mountSpec = path.EndsWith('\\') ? path : path + "\\";
            var winMountSpec = ToWin32ExtendedPath(mountSpec);
            var sb = new StringBuilder(128);
            return GetVolumeNameForVolumeMountPointW(winMountSpec, sb, (uint)sb.Capacity);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 沿路径的已存在祖先通过 Win32 GetFinalPathNameByHandleW 一次性彻底解析多跳符号链接 / 联接点 / subst 盘 / 8.3 短路径，
    /// 防止通过任意层父目录软链逃逸到系统或受保护目录；遇无法解析的重解析点返回空字符串（Fail-Closed）。
    /// </summary>
    public static string ResolveRealAncestorPath(string canonicalPath)
    {
        var resolved = ResolveRealPathInternal(canonicalPath, resolveLeaf: false, out var unresolvable);
        return unresolvable ? string.Empty : resolved;
    }

    /// <summary>
    /// 尝试解析包含叶节点在内的最终真实物理路径；若路径无效或任意段包含无法解析的重解析点/循环符号链接，返回 false（Fail-Closed）。
    /// </summary>
    public static bool TryResolveFinalPath(string? path, out string finalPath)
    {
        finalPath = string.Empty;
        var canonical = CanonicalizePath(path);
        if (string.IsNullOrEmpty(canonical))
            return false;

        var resolved = ResolveRealPathInternal(canonical, resolveLeaf: true, out var unresolvable);
        if (unresolvable || string.IsNullOrEmpty(resolved))
            return false;

        finalPath = resolved;
        return true;
    }

    /// <summary>
    /// 解析包含叶节点在内的最终真实物理路径（用于写回/还原目标时防叶节点软链覆写逃逸）；
    /// 若遇无法解析的重解析点/循环符号链接返回空字符串（Fail-Closed）。
    /// </summary>
    public static string ResolveFinalPath(string canonicalPath)
    {
        var resolved = ResolveRealPathInternal(canonicalPath, resolveLeaf: true, out var unresolvable);
        return unresolvable ? string.Empty : resolved;
    }

    private static string ResolveRealPathInternal(string canonicalPath, bool resolveLeaf, out bool unresolvableReparsePoint)
    {
        unresolvableReparsePoint = false;
        if (string.IsNullOrEmpty(canonicalPath))
            return string.Empty;

        const int maxReparseHops = 16;
        try
        {
            var current = canonicalPath;
            var tailParts = new Stack<string>();
            var visitedLinks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var checkCurrent = resolveLeaf;
            var reparseHops = 0;

            while (!string.IsNullOrEmpty(current))
            {
                if (checkCurrent)
                {
                    var attrs = GetFileAttributesW(ToWin32ExtendedPath(current));
                    if (attrs == INVALID_FILE_ATTRIBUTES)
                    {
                        // 可缺失的是普通路径的尾段。已读取到的链接必须能解析到实际存在的目标。
                        if (reparseHops > 0 || !IsMissingPathError(Marshal.GetLastWin32Error()))
                        {
                            unresolvableReparsePoint = true;
                            return string.Empty;
                        }
                    }
                    else
                    {
                        var finalBase = TryGetFinalPathByHandle(current);
                        if (!string.IsNullOrEmpty(finalBase))
                        {
                            // 不允许把 Volume{...} 等无盘符物理路径交给 GetFullPath 拼到工作目录。
                            if (!IsStandardDrivePath(finalBase))
                            {
                                unresolvableReparsePoint = true;
                                return string.Empty;
                            }
                            var combined = finalBase;
                            while (tailParts.Count > 0)
                                combined = Path.Combine(combined, tailParts.Pop());
                            var canonCombined = CanonicalizePath(combined);
                            if (string.IsNullOrEmpty(canonCombined))
                            {
                                unresolvableReparsePoint = true;
                                return string.Empty;
                            }
                            return canonCombined;
                        }

                        // 回退至 .NET 逐跳 ResolveLinkTarget（处理悬空/损坏/句柄受限的重解析点；任何异常、循环或非标准 DOS 目标均强制 Fail-Closed）
                        if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                        {
                            if (!visitedLinks.Add(current) || ++reparseHops > maxReparseHops)
                            {
                                unresolvableReparsePoint = true;
                                return string.Empty;
                            }

                            string? resolvedBase = null;
                            try
                            {
                                FileSystemInfo fsi = (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0
                                    ? new DirectoryInfo(current)
                                    : new FileInfo(current);

                                // 必须在 ResolveLinkTarget 之前校验原始 LinkTarget，防止 .NET 将剥离 \??\ 后的 Volume{GUID}\ / GLOBALROOT\ 按 CWD 解析为伪安全路径
                                if (IsUnsafeOrNonDosLinkTarget(fsi.LinkTarget))
                                {
                                    unresolvableReparsePoint = true;
                                    return string.Empty;
                                }

                                FileSystemInfo? resolved = fsi.ResolveLinkTarget(returnFinalTarget: false);
                                var rawResolved = resolved?.FullName;
                                if (!IsUnsafeOrNonDosLinkTarget(rawResolved))
                                {
                                    var canonResolved = CanonicalizePath(rawResolved);
                                    if (!string.IsNullOrEmpty(canonResolved) && IsStandardDrivePath(canonResolved))
                                        resolvedBase = canonResolved;
                                }
                            }
                            catch
                            {
                                // 循环符号链接、损坏重解析点、无权限重解析点或未识别重解析标签：强制 Fail-Closed
                                unresolvableReparsePoint = true;
                                return string.Empty;
                            }

                            if (string.IsNullOrEmpty(resolvedBase) ||
                                resolvedBase.Equals(current, StringComparison.OrdinalIgnoreCase) ||
                                visitedLinks.Contains(resolvedBase))
                            {
                                unresolvableReparsePoint = true;
                                return string.Empty;
                            }

                            // 跳转目标必须实际存在，原先缺失的普通尾段保留到句柄核实后再拼接。
                            current = resolvedBase;
                            checkCurrent = true;
                            continue;
                        }
                        // 已存在的对象无法通过句柄确认，不能用上级路径推测其身份。
                        unresolvableReparsePoint = true;
                        return string.Empty;
                    }
                }

                if (IsDriveRoot(current))
                    break;

                checkCurrent = true;
                var leaf = Path.GetFileName(current);
                if (!string.IsNullOrEmpty(leaf))
                    tailParts.Push(leaf);
                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || parent.Equals(current, StringComparison.OrdinalIgnoreCase))
                    break;
                current = parent;
            }

            return canonicalPath;
        }
        catch
        {
            // 任何未预期的路径解析异常均严格 Fail-Closed，绝不退化回退至未解析的 canonicalPath
            unresolvableReparsePoint = true;
            return string.Empty;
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

    private const uint CloudAttributes = (uint)FileAttributes.Offline
                                       | 0x00040000 // FILE_ATTRIBUTE_RECALL_ON_OPEN
                                       | 0x00400000; // FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS

    private static SafetyVerdict? CheckEntryAttributes(uint attributes)
    {
        if (attributes == INVALID_FILE_ATTRIBUTES)
            return new(false, "无法读取文件或目录属性，拒绝自动清理");
        if ((attributes & CloudAttributes) != 0)
            return new(false, "包含离线文件或云端占位项，拒绝自动清理");
        if ((attributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
            return new(false, "包含重解析点（链接、卷挂载点或云端占位项），拒绝自动清理");
        return null;
    }

    private const int DirectoryEntryLimit = 100000;
    private const int DirectoryTimeLimitMs = 1500;

    /// <summary>
    /// 仅当完整枚举普通目录且未发现驱动或其他风险时返回 false。
    /// 包括预算耗尽、枚举失败、重解析点在内的未知状态均须阻止整目录操作。
    /// </summary>
    public static bool DirectoryContainsKernelDriver(string dirPath, int maxEntries = DirectoryEntryLimit, int maxMs = DirectoryTimeLimitMs)
        => InspectDirectory(dirPath, maxEntries, maxMs) != null;

    private static SafetyVerdict? InspectDirectory(string path, int maxEntries = DirectoryEntryLimit, int maxMs = DirectoryTimeLimitMs)
    {
        if (string.IsNullOrWhiteSpace(path) || maxEntries <= 0 || maxMs <= 0)
            return new(false, "无效目录或扫描预算不足，拒绝整目录清理");

        var timer = Stopwatch.StartNew();
        var pending = new Stack<string>();
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        var visited = 0;
        try
        {
            // 此入口也供调用方直接检查备份源目录，不能假设调用方已经校验过父目录。
            if (ValidateRawPathSyntax(path, out var normalized) is { } invalid)
                return invalid;
            var root = Path.TrimEndingDirectorySeparator(normalized);
            if (CheckPathComponents(root, out var isDirectory) is { } unsafeRoot)
                return unsafeRoot;
            if (!isDirectory)
                return new(false, "待检查目录不存在或类型不符，拒绝整目录清理");
            pending.Push(root);
            while (pending.TryPop(out var current))
            {
                if (timer.ElapsedMilliseconds >= maxMs)
                    return new(false, "目录安全扫描超时，拒绝整目录清理");

                // 子目录入栈后可能被替换，在打开前重新读取属性。只读取目录项元数据。
                var attributes = GetFileAttributesW(ToWin32ExtendedPath(current));
                if (CheckEntryAttributes(attributes) is { } blocked)
                    return blocked;
                if ((attributes & FILE_ATTRIBUTE_DIRECTORY) == 0)
                    return new(false, "待检查目录已被替换或不可用，拒绝整目录清理");

                foreach (var entry in new DirectoryInfo(current).EnumerateFileSystemInfos("*", options))
                {
                    if (visited++ >= maxEntries || timer.ElapsedMilliseconds >= maxMs)
                        return new(false, "目录安全扫描超过条目或时间上限，拒绝整目录清理");

                    var entryAttributes = (uint)entry.Attributes;
                    if (CheckEntryAttributes(entryAttributes) is { } unsafeEntry)
                        return unsafeEntry;
                    if ((entryAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0)
                        pending.Push(entry.FullName);
                    else if (entry.Name.TrimEnd('.', ' ').EndsWith(".sys", StringComparison.OrdinalIgnoreCase))
                        return new(false, "目录内包含内核驱动文件 (.sys)，禁止整目录删除以防系统蓝屏");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
                                      or ArgumentException or NotSupportedException)
        {
            return new(false, "权限不足或目录读取失败，未能完成安全扫描，拒绝整目录清理");
        }

        // 空目录也可能在最后一次 MoveNext 时超时。
        return timer.ElapsedMilliseconds >= maxMs
            ? new(false, "目录安全扫描超时，拒绝整目录清理")
            : null;
    }

    private static readonly HashSet<string> ProtectedUserProfileSubDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "appdata", @"appdata\local", @"appdata\roaming", @"appdata\locallow",
        @"appdata\local\microsoft", @"appdata\local\packages", @"appdata\local\programs", @"appdata\local\temp",
        @"appdata\roaming\microsoft", @"appdata\roaming\microsoft\windows",
        @"appdata\roaming\microsoft\windows\start menu",
        @"appdata\roaming\microsoft\windows\start menu\programs",
        @"appdata\roaming\microsoft\windows\start menu\programs\startup",
        @"appdata\roaming\microsoft\windows\start menu\programs\system tools",
        @"appdata\roaming\microsoft\windows\start menu\programs\accessories"
    };

    private static readonly string[] PersonalSubTrees =
    {
        "Documents", "Downloads", "Pictures", "Videos", "Music", "OneDrive", "Favorites", "Contacts",
        "Saved Games", "Links", "Searches", "3D Objects", ".ssh", ".gnupg", ".aws",
        @"AppData\Local\Microsoft\Windows", @"AppData\Local\Microsoft\WindowsApps",
        @"AppData\Roaming\Microsoft\Protect", @"AppData\Roaming\Microsoft\Credentials",
        @"AppData\Local\Microsoft\Credentials"
    };

    private static bool IsDirectDesktopShortcut(string full, string relative)
        => !relative.Contains('\\') && relative.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
           && !Directory.Exists(full);

    private static bool IsProtectedProfileEntry(string full, string subPath)
    {
        if (ProtectedUserProfileSubDirs.Contains(subPath) ||
            subPath.StartsWith("NTUSER.DAT", StringComparison.OrdinalIgnoreCase) ||
            subPath.StartsWith("OneDrive - ", StringComparison.OrdinalIgnoreCase))
            return true;

        if (PathHasPrefix(subPath, "Desktop"))
            return subPath.Length <= "Desktop".Length ||
                   !IsDirectDesktopShortcut(full, subPath[("Desktop".Length + 1)..]);

        return PersonalSubTrees.Any(root => PathHasPrefix(subPath, root));
    }

    private static bool IsAnyUserProfileProtectedContainer(string full, string relLower)
    {
        const string usersPrefix = @"\users\";
        if (!relLower.StartsWith(usersPrefix, StringComparison.Ordinal))
            return false;

        var slash = relLower.IndexOf('\\', usersPrefix.Length);
        return slash < 0 || IsProtectedProfileEntry(full, relLower[(slash + 1)..]);
    }

    private enum FolderScope { Container, Profile, Subtree, Desktop }

    private static bool ProtectKnownFolder(string full, string? path, FolderScope scope)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            path = path[4..];
        if (!IsStandardDrivePath(path) || GetDriveTypeW(path[..3]) == 4)
            return false; // 自动清理不接受 UNC 或网络映射盘，避免查询远程目录。

        bool Matches(string root)
        {
            if (string.IsNullOrEmpty(root) || IsDriveRoot(root))
                return false; // 如 Downloads 被设为 D:\，不能据此封锁整盘。
            if (PathHasPrefix(root, full))
                return true; // 容器本身及其祖先均不可整目录移走。
            if (scope == FolderScope.Container || !PathHasPrefix(full, root))
                return false;

            var relative = full[(root.Length + 1)..];
            return scope switch
            {
                FolderScope.Desktop => !IsDirectDesktopShortcut(full, relative),
                FolderScope.Profile => IsProtectedProfileEntry(full, relative),
                _ => true
            };
        }

        var canonical = CanonicalizePath(path);
        return Matches(canonical) || Matches(ResolveFinalPath(canonical));
    }

    public static bool IsProtectedContainerPath(string? path)
    {
        var full = CanonicalizePath(path);
        if (string.IsNullOrEmpty(full) || IsDriveRoot(full))
            return true;

        var rel = StripDrive(full).ToLowerInvariant();
        if (ProtectedRelativeContainers.Contains(rel) || IsAnyUserProfileProtectedContainer(full, rel))
            return true;

        // 动态读取自定义回收站、备份与日志，不能缓存授权结论。应用数据根下的其他子目录仍可单独判断。
        if (ProtectKnownFolder(full, CorePaths.TrashRootDir, FolderScope.Subtree) ||
            ProtectKnownFolder(full, CorePaths.BackupRootDir, FolderScope.Subtree) ||
            ProtectKnownFolder(full, CorePaths.LogsDir, FolderScope.Subtree) ||
            ProtectKnownFolder(full, CorePaths.BaseDataDir, FolderScope.Container))
            return true;

        foreach (var variable in new[] { "USERPROFILE", "PUBLIC", "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
        {
            var scope = variable is "USERPROFILE" or "PUBLIC" ? FolderScope.Profile : FolderScope.Subtree;
            if (ProtectKnownFolder(full, Environment.GetEnvironmentVariable(variable), scope))
                return true;
        }

        string[] envContainers =
        {
            @"%USERPROFILE%\AppData", @"%USERPROFILE%\AppData\LocalLow",
            "%APPDATA%", @"%APPDATA%\Microsoft", @"%APPDATA%\Microsoft\Windows",
            "%LOCALAPPDATA%", @"%LOCALAPPDATA%\Microsoft", @"%LOCALAPPDATA%\Packages", @"%LOCALAPPDATA%\Programs",
            "%ProgramData%", @"%ProgramData%\Microsoft", "%TEMP%", "%TMP%",
            @"%APPDATA%\Microsoft\Windows\Start Menu", @"%APPDATA%\Microsoft\Windows\Start Menu\Programs",
            @"%ProgramData%\Microsoft\Windows\Start Menu", @"%ProgramData%\Microsoft\Windows\Start Menu\Programs"
        };
        foreach (var c in envContainers)
        {
            if (ProtectKnownFolder(full, Environment.ExpandEnvironmentVariables(c), FolderScope.Container))
                return true;
        }

        if (ProtectKnownFolder(full, GetDownloadsFolderPath(), FolderScope.Subtree))
            return true;

        Environment.SpecialFolder[] specialFolders =
        {
            Environment.SpecialFolder.UserProfile,
            Environment.SpecialFolder.Desktop, Environment.SpecialFolder.DesktopDirectory,
            Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.MyPictures,
            Environment.SpecialFolder.MyVideos, Environment.SpecialFolder.MyMusic, Environment.SpecialFolder.Favorites,
            Environment.SpecialFolder.CommonDesktopDirectory, Environment.SpecialFolder.CommonDocuments,
            Environment.SpecialFolder.CommonPictures, Environment.SpecialFolder.CommonVideos, Environment.SpecialFolder.CommonMusic,
            Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.CommonApplicationData,
            Environment.SpecialFolder.StartMenu, Environment.SpecialFolder.CommonStartMenu,
            Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms,
            Environment.SpecialFolder.Startup, Environment.SpecialFolder.CommonStartup,
            Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.CommonProgramFiles, Environment.SpecialFolder.CommonProgramFilesX86
        };
        foreach (var sf in specialFolders)
        {
            var scope = sf switch
            {
                Environment.SpecialFolder.UserProfile => FolderScope.Profile,
                Environment.SpecialFolder.Desktop or Environment.SpecialFolder.DesktopDirectory or
                    Environment.SpecialFolder.CommonDesktopDirectory => FolderScope.Desktop,
                Environment.SpecialFolder.MyDocuments or Environment.SpecialFolder.MyPictures or
                    Environment.SpecialFolder.MyVideos or Environment.SpecialFolder.MyMusic or Environment.SpecialFolder.Favorites or
                    Environment.SpecialFolder.CommonDocuments or Environment.SpecialFolder.CommonPictures or
                    Environment.SpecialFolder.CommonVideos or Environment.SpecialFolder.CommonMusic => FolderScope.Subtree,
                _ => FolderScope.Container
            };
            var pathValue = Environment.GetFolderPath(sf, Environment.SpecialFolderOption.DoNotVerify);
            if (ProtectKnownFolder(full, pathValue, scope))
                return true;
        }
        return false;
    }

    private static SafetyVerdict CheckSingleCanonicalPathPermanentRules(string full)
    {
        if (string.IsNullOrEmpty(full))
            return new SafetyVerdict(false, "无效路径");

        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            return new SafetyVerdict(false, "网络共享/设备命名空间路径，永久拒绝");

        if (!IsStandardDrivePath(full))
            return new SafetyVerdict(false, "非标准本地盘符路径，永久拒绝");

        if (full.IndexOf(':', 2) >= 0)
            return new SafetyVerdict(false, "包含 NTFS 备用数据流 (ADS) 语法，永久拒绝");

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
        var leafName = Path.GetFileName(full).TrimEnd('.', ' ');
        if (!string.IsNullOrEmpty(parentDir) && IsDriveRoot(parentDir) && BlockedBootRootFiles.Contains(leafName))
            return new SafetyVerdict(false, "系统引导或内核分页文件，永久拒绝");

        if (leafName.EndsWith(".sys", StringComparison.OrdinalIgnoreCase))
            return new SafetyVerdict(false, "内核驱动文件 (.sys)，禁止删除以防系统蓝屏");

        if (IsProtectedContainerPath(full))
            return new SafetyVerdict(false, "受保护的系统、用户容器或备份根目录，永久拒绝");

        return new SafetyVerdict(true, "permanent-ok");
    }

    private static SafetyVerdict? ValidateRawPathSyntax(string rawPath, out string normalized)
    {
        normalized = string.Empty;
        var normSep = ExpandPathArgument(rawPath);
        if (string.IsNullOrEmpty(normSep))
            return new(false, "路径为空、包含控制字符或环境变量展开不明确");

        // 永久拒绝 Win32 设备命名空间、NT 命名空间、GLOBALROOT、Volume GUID 与 UNC 共享路径
        if (normSep.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            normSep.StartsWith(@"\??\", StringComparison.Ordinal))
            return new SafetyVerdict(false, "Win32/NT 设备命名空间路径，永久拒绝");

        if (normSep.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            var tail = normSep[4..];
            if (tail.Length < 3 || !char.IsAsciiLetter(tail[0]) || tail[1] != ':' || tail[2] != '\\')
                return new SafetyVerdict(false, "非标准盘符的扩展路径（Volume/UNC/GLOBALROOT），永久拒绝");
            normSep = tail;
        }

        if (normSep.StartsWith(@"\\", StringComparison.Ordinal))
            return new SafetyVerdict(false, "UNC 网络共享路径，永久拒绝");

        // 必须为绝对盘符路径（拒绝相对路径与盘符相对路径 C:foo）
        if (normSep.Length < 2 || !char.IsAsciiLetter(normSep[0]) || normSep[1] != ':')
            return new SafetyVerdict(false, "拒绝相对路径或无盘符路径");

        if (normSep.Length == 2 || (normSep.Length == 3 && normSep[2] == '\\'))
            return new SafetyVerdict(false, "系统关键路径（磁盘根目录），永久拒绝");

        if (normSep[2] != '\\')
            return new SafetyVerdict(false, "拒绝盘符相对路径");

        if (normSep.IndexOf(':', 2) >= 0)
            return new SafetyVerdict(false, "包含 NTFS 备用数据流 (ADS) 语法，永久拒绝");

        if (normSep.AsSpan(3).IndexOfAny("*?<>|\"") >= 0)
            return new(false, "路径包含通配符或非法字符，永久拒绝");

        foreach (var segment in normSep[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment is "." or "..") continue;
            if (segment.EndsWith('.') || segment.EndsWith(' ') || IsReservedDeviceName(segment))
                return new(false, "路径包含不明确的文件名或保留设备名，永久拒绝");
        }

        if (GetDriveTypeW(normSep[..3]) == 4) // DRIVE_REMOTE
            return new(false, "网络映射盘路径，永久拒绝");

        normalized = Path.GetFullPath(normSep);
        return null;
    }

    private static bool IsReservedDeviceName(string segment)
    {
        var stem = segment.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
               (stem.Length == 4 && stem[..3] is "COM" or "LPT" && "123456789¹²³".Contains(stem[3]));
    }

    // 按顺序检查，避免主动进入云同步目录、联接点或其他不明目标。普通的缺失路径仍可用于还原。
    internal static bool IsLocalExecutablePath(string path) =>
        IsLiteralAbsolutePath(path) &&
        Path.GetExtension(path).ToLowerInvariant() is ".exe" or ".com" &&
        ValidateRawPathSyntax(path, out var normalized) == null &&
        string.Equals(path.Replace('/', '\\'), normalized, StringComparison.OrdinalIgnoreCase) &&
        CheckPathComponents(normalized, out var directory) == null && !directory;

    private static SafetyVerdict? CheckPathComponents(string full, out bool isDirectory)
    {
        isDirectory = false;
        if (!IsStandardDrivePath(full) || IsDriveRoot(full))
            return new(false, "非本地路径或磁盘根目录，永久拒绝");

        for (int start = 3; start < full.Length;)
        {
            var separator = full.IndexOf('\\', start);
            var part = separator < 0 ? full : full[..separator];
            var attributes = GetFileAttributesW(ToWin32ExtendedPath(part));
            if (attributes == INVALID_FILE_ATTRIBUTES && IsMissingPathError(Marshal.GetLastWin32Error()))
                return null;
            if (CheckEntryAttributes(attributes) is { } blocked)
                return blocked;
            if (separator < 0)
            {
                isDirectory = (attributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
                return null;
            }
            if ((attributes & FILE_ATTRIBUTE_DIRECTORY) == 0)
                return new(false, "路径中存在非目录的父节点，拒绝自动清理");
            start = separator + 1;
        }
        return null;
    }

    public static SafetyVerdict CheckPath(string? path, bool allowReal)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new(false, "空路径");

        try
        {
            if (ValidateRawPathSyntax(path, out var normalized) is { } syntaxFail)
                return syntaxFail;
            if (CheckPathComponents(Path.TrimEndingDirectorySeparator(normalized), out var isDirectory) is { } blocked)
                return blocked;

            var full = CanonicalizePath(normalized);
            var real = ResolveRealAncestorPath(full);
            if (string.IsNullOrEmpty(real))
                return new(false, "无法确认父路径的实际位置，拒绝自动清理");

            // 鉴权不创建沙箱，且绝不将重定向后的沙箱目标当作可信前缀。
            var sandbox = CanonicalizePath(Path.Combine(Path.GetTempPath(), SandboxDirName));
            var inSandbox = PathHasPrefix(full, sandbox) && PathHasPrefix(real, sandbox);
            if (!inSandbox && !allowReal)
                return new(false, "不在沙箱内，且未启用真实模式（--allow-real）");

            var perm = CheckSingleCanonicalPathPermanentRules(full);
            if (!perm.Allowed)
                return perm;

            if (!real.Equals(full, StringComparison.OrdinalIgnoreCase))
            {
                if (CheckPathComponents(real, out var realDirectory) is { } realBlocked)
                    return realBlocked;
                if (isDirectory != realDirectory)
                    return new(false, "路径与实际目标类型不一致，拒绝自动清理");
                var realPerm = CheckSingleCanonicalPathPermanentRules(real);
                if (!realPerm.Allowed)
                    return new(false, $"盘符映射指向受保护区域（{realPerm.Reason}），永久拒绝");
            }

            // 系统与共享容器先行拒绝。只对授权的候选目录枚举一次，沙箱也不允许跳过危险项。
            if (isDirectory && InspectDirectory(full) is { } unsafeTree)
                return unsafeTree;

            return new(true, inSandbox ? "sandbox" : "allow-real");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
                                      or ArgumentException or NotSupportedException)
        {
            return new(false, "路径或保护目录配置无法验证，拒绝自动清理");
        }
    }

    public static string NormalizeRegKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || ContainsControlChars(key))
            return string.Empty;

        var s = key.Trim();
        // 折叠连续反斜杠（.NET RegistryKey.FixupName 会折叠 \\，必须在此先归一化防绕过 SafetyGate）
        var sb = new StringBuilder(s.Length);
        var prevSlash = false;
        foreach (var ch in s)
        {
            if (ch == '\\')
            {
                if (!prevSlash) sb.Append(ch);
                prevSlash = true;
            }
            else
            {
                sb.Append(ch);
                prevSlash = false;
            }
        }

        s = sb.ToString().Trim('\\');
        if (string.IsNullOrEmpty(s))
            return string.Empty;

        var idx = s.IndexOf('\\');
        var head = (idx < 0 ? s : s[..idx]).ToUpperInvariant();
        var rest = idx < 0 ? string.Empty : s[idx..];

        head = head switch
        {
            "HKLM" => "HKEY_LOCAL_MACHINE",
            "HKCU" => "HKEY_CURRENT_USER",
            "HKCR" => "HKEY_CLASSES_ROOT",
            "HKU" or "HKUS" => "HKEY_USERS",
            "HKCC" => "HKEY_CURRENT_CONFIG",
            _ => head
        };

        return head + rest;
    }

    private static IEnumerable<string> ExpandRegistryAliasesForCheck(string normKey)
    {
        yield return normKey;

        // 将任意 HKEY_USERS\<SID>\... 与 HKEY_USERS\<SID>_Classes\... 统一映射为 HKEY_CURRENT_USER 视角进行永久安全红线检查
        // （防提权或跨账户环境下通过其他用户 SID 绕过 HKCU\Software / Environment / Control Panel / Classes\exefile 保护）
        const string hkuPrefix = @"HKEY_USERS\";
        if (normKey.StartsWith(hkuPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var rest = normKey[hkuPrefix.Length..];
            var slash = rest.IndexOf('\\');
            var sidHead = slash < 0 ? rest : rest[..slash];
            var tail = slash < 0 ? string.Empty : rest[slash..];
            if (sidHead.EndsWith("_Classes", StringComparison.OrdinalIgnoreCase) && sidHead.Length > 8)
            {
                yield return @"HKEY_CURRENT_USER\SOFTWARE\Classes" + tail;
            }
            else if (!string.IsNullOrEmpty(sidHead))
            {
                yield return @"HKEY_CURRENT_USER" + tail;
            }
        }
    }

    private static string StripWow6432Node(string normKey)
    {
        if (!normKey.Contains("WOW6432NODE", StringComparison.OrdinalIgnoreCase))
            return normKey;

        var parts = normKey.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (part.Equals("WOW6432NODE", StringComparison.OrdinalIgnoreCase))
                continue;
            kept.Add(part);
        }
        return string.Join('\\', kept);
    }

    private static bool TryExtractClassesSubPath(string normKey, out string classesSubPath)
    {
        foreach (var p in ClassesRootPrefixes)
        {
            if (normKey.StartsWith(p, StringComparison.OrdinalIgnoreCase))
            {
                classesSubPath = normKey[p.Length..];
                return true;
            }
        }
        classesSubPath = string.Empty;
        return false;
    }

    /// <summary>
    /// 判断是否为 SOFTWARE\&lt;Vendor&gt;、SOFTWARE\Wow6432Node\&lt;Vendor&gt; 或 VirtualStore\MACHINE\SOFTWARE\&lt;Vendor&gt; 一级厂商根键。
    /// </summary>
    public static bool TryGetTopLevelSoftwareVendor(string normKey, out string vendorName)
    {
        vendorName = string.Empty;
        string[] prefixes =
        {
            @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432NODE\",
            @"HKEY_CURRENT_USER\SOFTWARE\WOW6432NODE\",
            @"HKEY_CURRENT_USER\SOFTWARE\CLASSES\VIRTUALSTORE\MACHINE\SOFTWARE\WOW6432NODE\",
            @"HKEY_CURRENT_USER\SOFTWARE\CLASSES\VIRTUALSTORE\MACHINE\SOFTWARE\",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\CLASSES\VIRTUALSTORE\MACHINE\SOFTWARE\WOW6432NODE\",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\CLASSES\VIRTUALSTORE\MACHINE\SOFTWARE\",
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
        if (!TryExtractClassesSubPath(normKey, out var sub) || string.IsNullOrEmpty(sub))
            return false;

        var segments = sub.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (seg.Equals("ShellEx", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("PersistentHandler", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static IEnumerable<string> RegistryViewsForCheck(string key)
    {
        yield return key;
        var stripped = StripWow6432Node(key);
        if (stripped != key)
            yield return stripped;

        const string virtualMachine = @"VirtualStore\MACHINE\";
        if (TryExtractClassesSubPath(stripped, out var sub) &&
            sub.StartsWith(virtualMachine, StringComparison.OrdinalIgnoreCase))
            yield return @"HKEY_LOCAL_MACHINE\" + sub[virtualMachine.Length..];
    }

    private static bool IsSharedClientsContainer(string key)
    {
        const string machine = @"HKEY_LOCAL_MACHINE\Software\Clients\";
        const string user = @"HKEY_CURRENT_USER\Software\Clients\";
        if (key.StartsWith(machine, StringComparison.OrdinalIgnoreCase))
            return !key.AsSpan(machine.Length).Contains('\\');
        if (key.StartsWith(user, StringComparison.OrdinalIgnoreCase))
            return !key.AsSpan(user.Length).Contains('\\');
        return false;
    }

    private static bool IsSharedClassesContainer(string sub, bool isNamedValue)
    {
        if (string.IsNullOrEmpty(sub) || ProtectedClassesContainers.Contains(sub))
            return true;

        // 文件扩展名及其公共菜单与默认关联是共享配置；保留具体应用的自定义命令。
        var parts = sub.Split('\\');
        var ownerLength = parts[0].Equals("SystemFileAssociations", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
        if (ownerLength == 2 || parts[0].StartsWith('.'))
        {
            if (parts.Length <= ownerLength)
                return true;
            if (parts.Length == ownerLength + 1)
            {
                var branch = parts[ownerLength];
                if (branch.Equals("OpenWithProgids", StringComparison.OrdinalIgnoreCase))
                    return !isNamedValue;
                return branch.Equals("shell", StringComparison.OrdinalIgnoreCase) ||
                       branch.Equals("OpenWithList", StringComparison.OrdinalIgnoreCase);
            }
        }
        else if (!ProtectedClassesContainers.Contains(parts[0]))
            return false;

        if (parts.Length > 2 && parts[1].Equals("background", StringComparison.OrdinalIgnoreCase))
            ownerLength = 2;
        return parts.Length > ownerLength + 1 &&
               parts[ownerLength].Equals("shell", StringComparison.OrdinalIgnoreCase) &&
               parts[ownerLength + 1].ToLowerInvariant() is "open" or "explore" or "runas" or "find" or "properties";
    }

    private static SafetyVerdict? CheckRegistryPermanentCommon(string norm, bool isNamedValue)
    {
        var idx = norm.IndexOf('\\');
        if (idx <= 0)
            return new SafetyVerdict(false, "注册表根键，永久拒绝");

        var hive = norm[..idx];
        if (!ValidRegHives.Contains(hive))
            return new SafetyVerdict(false, "无效注册表根键，永久拒绝");

        if (norm.Contains("..", StringComparison.Ordinal))
            return new SafetyVerdict(false, "注册表键名包含非法相对段，永久拒绝");

        // 拦截 HKEY_USERS\<SID> / HKEY_USERS\<SID>_Classes 一级用户配置根键本身
        if (hive.Equals("HKEY_USERS", StringComparison.OrdinalIgnoreCase))
        {
            var rest = norm[(idx + 1)..];
            if (!rest.Contains('\\'))
                return new SafetyVerdict(false, "用户注册表配置根键，永久拒绝");
        }

        foreach (var candidate in ExpandRegistryAliasesForCheck(norm))
        {
            foreach (var variant in RegistryViewsForCheck(candidate))
            {
                foreach (var blocked in BlockedRegPrefixes)
                {
                    if (PathHasPrefix(variant, blocked))
                        return new SafetyVerdict(false, "系统/MSI/COM 核心注册表键，永久拒绝");
                }

                if (IsClassesShellOrPersistentHandler(variant))
                    return new SafetyVerdict(false, "系统资源管理器 ShellEx / PersistentHandler 扩展键，禁止修改以防 Explorer 异常");

                if (TryExtractClassesSubPath(variant, out var clsSub))
                {
                    // 关键可执行/脚本/快捷方式文件关联子树（如 exefile\shell\open\command、.exe 等）：对键与值均永久前缀拒绝！
                    foreach (var blockedTree in BlockedClassesSubTrees)
                    {
                        if (PathHasPrefix(clsSub, blockedTree))
                            return new SafetyVerdict(false, $"受保护的 Classes 核心可执行关联子树（{blockedTree}），永久拒绝");
                    }

                    if (IsSharedClassesContainer(clsSub, isNamedValue))
                        return new SafetyVerdict(false, $"受保护的 Classes 容器根键（{clsSub}），永久拒绝");
                }

                // 保留独立应用的启动项及 RegisteredApplications 具名值；不允许清空容器默认值。
                if (isNamedValue && (variant.EndsWith(@"\Microsoft\Windows\CurrentVersion\Run", StringComparison.OrdinalIgnoreCase) ||
                                     variant.EndsWith(@"\Microsoft\Windows\CurrentVersion\RunOnce", StringComparison.OrdinalIgnoreCase) ||
                                     variant.EndsWith(@"\Software\RegisteredApplications", StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (ProtectedContainerRegKeys.Contains(variant) || IsSharedClientsContainer(variant))
                    return new SafetyVerdict(false, "受保护的注册表容器根键或值，永久拒绝");

                if (TryGetTopLevelSoftwareVendor(variant, out var vendor) && ProtectedVendorRootNames.Contains(vendor))
                    return new SafetyVerdict(false, $"受保护的硬件/系统厂商根键（{vendor}），禁止修改");
            }
        }

        return null;
    }

    public static SafetyVerdict CheckRegistryKey(string? key, bool allowReal)
    {
        if (string.IsNullOrWhiteSpace(key))
            return new SafetyVerdict(false, "空注册表键名");

        var norm = NormalizeRegKey(key);
        if (string.IsNullOrEmpty(norm))
            return new SafetyVerdict(false, "无效注册表键名");

        var permFail = CheckRegistryPermanentCommon(norm, isNamedValue: false);
        if (permFail != null)
            return permFail;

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
        if (string.IsNullOrEmpty(norm))
            return new SafetyVerdict(false, "无效注册表键名");

        if (valueName?.Contains('\0') == true)
            return new(false, "注册表值名包含空字符，拒绝截断为其他值名");

        var permFail = CheckRegistryPermanentCommon(norm, isNamedValue: !string.IsNullOrWhiteSpace(valueName));
        if (permFail != null)
            return permFail;

        if (PathHasPrefix(norm, SandboxRegRoot))
            return new SafetyVerdict(true, "sandbox");

        if (!allowReal)
            return new SafetyVerdict(false, "不在沙箱内，且未启用真实模式（--allow-real）");

        return new SafetyVerdict(true, "allow-real");
    }
}

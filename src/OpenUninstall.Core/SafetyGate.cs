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
        @"\program files (x86)\windows defender",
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
        @"hkey_local_machine\bcd00000000",
        @"hkey_local_machine\software\microsoft\windows nt",
        @"hkey_local_machine\software\microsoft\windows\currentversion\installer",
        @"hkey_local_machine\software\microsoft\windows\currentversion\shareddlls",
        @"hkey_local_machine\software\microsoft\windows\currentversion\sidebyside",
        @"hkey_local_machine\software\microsoft\windows\currentversion\component based servicing",
        @"hkey_local_machine\software\microsoft\windows\currentversion\explorer\shelliconoverlayidentifiers",
        @"hkey_local_machine\software\microsoft\windows\currentversion\explorer\shellextensions",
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
        @"hkey_current_user\software\policies",
        @"hkey_current_user\software\classes\interface",
        @"hkey_current_user\software\classes\installer",
        @"hkey_current_user\control panel",
        @"hkey_current_user\environment",
        @"hkey_classes_root\installer",
        @"hkey_classes_root\interface",
        @"hkey_users\.default",
        @"hkey_users\s-1-5-18",
        @"hkey_users\s-1-5-19",
        @"hkey_users\s-1-5-20",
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
        ".exe", ".dll", ".sys", ".msi", ".lnk", ".bat", ".cmd", ".reg", ".com", ".scr", ".ps1"
    };

    /// <summary>
    /// 严禁整树删除或清空默认值的 Classes 一级/壳菜单容器键（其下特定应用的合法子键如 CLSID\{app}、Directory\shell\SomeApp 仍由其他规则把关）。
    /// </summary>
    private static readonly HashSet<string> ProtectedClassesContainers = new(StringComparer.OrdinalIgnoreCase)
    {
        "clsid", "typelib", "appid", "wow6432node",
        "*", "directory", "folder", "drive", "allfilesystemobjects", "unknown",
        "systemfileassociations", "applications",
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
    /// 严禁整树删除的一级系统/硬件厂商注册表根键（SOFTWARE\&lt;Vendor&gt; 或 SOFTWARE\Wow6432Node\&lt;Vendor&gt;）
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
            if (SHGetKnownFolderPath(FolderIdDownloads, 0, IntPtr.Zero, out var ptr) == 0 && ptr != IntPtr.Zero)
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

    public static string CanonicalizePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath) || ContainsControlChars(rawPath))
            return string.Empty;

        var s = Environment.ExpandEnvironmentVariables(rawPath.Trim()).Trim('"').Trim();
        if (string.IsNullOrWhiteSpace(s) || ContainsControlChars(s))
            return string.Empty;

        s = s.Replace('/', '\\');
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

    private static bool IsReparseWin32Error(int win32Error)
    {
        // ERROR_CANT_ACCESS_FILE (1920), ERROR_CANT_RESOLVE_FILENAME (1921),
        // ERROR_REPARSE_ATTRIBUTE_CONFLICT (4391), ERROR_INVALID_REPARSE_DATA (4392),
        // ERROR_REPARSE_TAG_INVALID (4393), ERROR_REPARSE_TAG_MISMATCH (4394)
        return win32Error is 1920 or 1921 or 4391 or 4392 or 4393 or 4394;
    }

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
            var fallbackPath = canonicalPath;
            var tailParts = new Stack<string>();
            var visitedLinks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var isFirst = true;
            var checkLeaf = resolveLeaf;
            var reparseHops = 0;

            while (!string.IsNullOrEmpty(current))
            {
                var canCheckThis = checkLeaf || !isFirst;
                if (canCheckThis)
                {
                    var attrs = GetFileAttributesW(ToWin32ExtendedPath(current));
                    if (attrs == INVALID_FILE_ATTRIBUTES)
                    {
                        if (IsReparseWin32Error(Marshal.GetLastWin32Error()))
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

                            // 继续解析跳转目标的祖先链（防止 dangling target 或中间跳仍包含软链/循环/Volume GUID）
                            var nextFallback = resolvedBase;
                            foreach (var part in tailParts)
                                nextFallback = Path.Combine(nextFallback, part);
                            fallbackPath = CanonicalizePath(nextFallback);
                            if (string.IsNullOrEmpty(fallbackPath))
                            {
                                unresolvableReparsePoint = true;
                                return string.Empty;
                            }
                            current = resolvedBase;
                            isFirst = true;
                            checkLeaf = true;
                            continue;
                        }
                        // 若当前节点句柄查询失败但并非重解析点，继续向上回溯祖先，绝不提前 break 退化为 Fail-Open！
                    }
                }

                if (IsDriveRoot(current))
                    break;

                isFirst = false;
                var leaf = Path.GetFileName(current);
                if (!string.IsNullOrEmpty(leaf))
                    tailParts.Push(leaf);
                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || parent.Equals(current, StringComparison.OrdinalIgnoreCase))
                    break;
                current = parent;
            }

            return fallbackPath;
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

    /// <summary>
    /// 不跟随符号链接的有界检查：若目录内部包含 .sys 内核驱动文件，或存在无权限读取的子目录无法证实不含 .sys，
    /// 拒绝整目录删除以防系统蓝屏（Fail-Closed）。
    /// </summary>
    public static bool DirectoryContainsKernelDriver(string dirPath, int maxEntries = 100000, int maxMs = 1500)
    {
        if (string.IsNullOrEmpty(dirPath) || !Directory.Exists(dirPath) || IsReparsePoint(dirPath))
            return false;

        var sw = Stopwatch.StartNew();
        var visited = 0;
        var stack = new Stack<string>();
        stack.Push(dirPath);

        while (stack.Count > 0 && visited < maxEntries && sw.ElapsedMilliseconds < maxMs)
        {
            var cur = stack.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(cur))
                {
                    visited++;
                    if (file.EndsWith(".sys", StringComparison.OrdinalIgnoreCase))
                        return true;
                    if (visited >= maxEntries || ((visited & 255) == 0 && sw.ElapsedMilliseconds >= maxMs))
                        return false;
                }

                foreach (var sub in Directory.EnumerateDirectories(cur))
                {
                    if (!IsReparsePoint(sub))
                        stack.Push(sub);
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
            {
                // 无权限枚举子目录时无法证实内部不含 .sys 驱动（NTFS 允许移动父目录即使子目录无读权），保守拦截
                return true;
            }
            catch
            {
                // 跳过并发消失的临时目录
            }
        }

        return false;
    }

    private static readonly HashSet<string> ProtectedUserProfileSubDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "desktop", "documents", "downloads", "pictures", "videos", "music", "onedrive",
        "favorites", "contacts", "saved games", "links", "searches",
        "appdata", @"appdata\local", @"appdata\roaming", @"appdata\locallow",
        @"appdata\local\microsoft", @"appdata\local\packages", @"appdata\local\programs", @"appdata\local\temp",
        @"appdata\roaming\microsoft",
        @"appdata\roaming\microsoft\windows\start menu",
        @"appdata\roaming\microsoft\windows\start menu\programs",
        @"appdata\roaming\microsoft\windows\start menu\programs\startup",
        @"appdata\roaming\microsoft\windows\start menu\programs\system tools",
        @"appdata\roaming\microsoft\windows\start menu\programs\accessories"
    };

    private static bool IsAnyUserProfileProtectedContainer(string relLower)
    {
        const string usersPrefix = @"\users\";
        if (!relLower.StartsWith(usersPrefix, StringComparison.Ordinal))
            return false;

        var rest = relLower[usersPrefix.Length..];
        if (string.IsNullOrEmpty(rest))
            return true;

        var firstSlash = rest.IndexOf('\\');
        if (firstSlash < 0)
            return true; // 保护任意用户配置根目录，如 C:\Users\Default / C:\Users\<OtherUser>

        var subPath = rest[(firstSlash + 1)..];
        return ProtectedUserProfileSubDirs.Contains(subPath);
    }

    public static bool IsProtectedContainerPath(string? path)
    {
        var full = CanonicalizePath(path);
        if (string.IsNullOrEmpty(full) || IsDriveRoot(full))
            return true;

        var rel = StripDrive(full).ToLowerInvariant();
        if (ProtectedRelativeContainers.Contains(rel) || IsAnyUserProfileProtectedContainer(rel))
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

        // 动态保护 Windows 重定向后的已知文件夹（含联接点物理目标，防迁至 D:\ 或 OneDrive 后被误删）
        var downloads = CanonicalizePath(GetDownloadsFolderPath());
        var downloadsReal = string.IsNullOrEmpty(downloads) ? "" : ResolveFinalPath(downloads);
        if ((!string.IsNullOrEmpty(downloads) && downloads.Equals(full, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(downloadsReal) && downloadsReal.Equals(full, StringComparison.OrdinalIgnoreCase)))
            return true;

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
            if (string.IsNullOrEmpty(sfPath)) continue;
            if (sfPath.Equals(full, StringComparison.OrdinalIgnoreCase))
                return true;
            var sfReal = ResolveFinalPath(sfPath);
            if (!string.IsNullOrEmpty(sfReal) && sfReal.Equals(full, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        // 保护 OpenUninstall 自身的回收站、备份与审计日志目录（含符号链接物理目标）
        var trashRoot = CanonicalizePath(CorePaths.TrashRootDir);
        var trashReal = string.IsNullOrEmpty(trashRoot) ? "" : ResolveFinalPath(trashRoot);
        var backupRoot = CanonicalizePath(CorePaths.BackupRootDir);
        var backupReal = string.IsNullOrEmpty(backupRoot) ? "" : ResolveFinalPath(backupRoot);
        var logsRoot = CanonicalizePath(CorePaths.LogsDir);
        var logsReal = string.IsNullOrEmpty(logsRoot) ? "" : ResolveFinalPath(logsRoot);
        var baseData = CanonicalizePath(CorePaths.BaseDataDir);
        var baseDataReal = string.IsNullOrEmpty(baseData) ? "" : ResolveFinalPath(baseData);
        if ((!string.IsNullOrEmpty(trashRoot) && PathHasPrefix(full, trashRoot)) ||
            (!string.IsNullOrEmpty(trashReal) && PathHasPrefix(full, trashReal)) ||
            (!string.IsNullOrEmpty(backupRoot) && PathHasPrefix(full, backupRoot)) ||
            (!string.IsNullOrEmpty(backupReal) && PathHasPrefix(full, backupReal)) ||
            (!string.IsNullOrEmpty(logsRoot) && PathHasPrefix(full, logsRoot)) ||
            (!string.IsNullOrEmpty(logsReal) && PathHasPrefix(full, logsReal)) ||
            (!string.IsNullOrEmpty(baseData) && full.Equals(baseData, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(baseDataReal) && full.Equals(baseDataReal, StringComparison.OrdinalIgnoreCase)))
            return true;

        return false;
    }

    private static SafetyVerdict CheckSingleCanonicalPathPermanentRules(string full, bool inSandbox)
    {
        if (string.IsNullOrEmpty(full))
            return new SafetyVerdict(false, "无效路径");

        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            return new SafetyVerdict(false, "网络共享/设备命名空间路径，永久拒绝");

        if (full.Length < 2 || !char.IsAsciiLetter(full[0]) || full[1] != ':')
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

        // 拦截磁盘卷挂载点，防止误卸载挂载分区
        if (IsVolumeMountPoint(full))
            return new SafetyVerdict(false, "磁盘卷挂载点，禁止删除");

        // 拦截 OneDrive / 云端占位重解析点，防止自动清理触发云同步误删用户多端文件
        if (!inSandbox && GetReparseKind(full) == ReparseKind.CloudPlaceholder)
            return new SafetyVerdict(false, "OneDrive / 云端占位文件，禁止自动清理以防触发云端同步删除");

        // 防蓝屏红线：严禁清理/删除任意内核驱动 (.sys) 文件或包含 .sys 的真实目录（沙箱测试路径除外）
        if (!inSandbox && leafName.EndsWith(".sys", StringComparison.OrdinalIgnoreCase))
            return new SafetyVerdict(false, "内核驱动文件 (.sys)，禁止删除以防系统蓝屏");

        if (!inSandbox && Directory.Exists(full) && !IsReparsePoint(full) && DirectoryContainsKernelDriver(full))
            return new SafetyVerdict(false, "目录内包含内核驱动文件 (.sys)，禁止整目录删除以防系统蓝屏");

        if (IsProtectedContainerPath(full))
            return new SafetyVerdict(false, "受保护的系统、用户容器或备份根目录，永久拒绝");

        return new SafetyVerdict(true, "permanent-ok");
    }

    private static SafetyVerdict? ValidateRawPathSyntax(string rawPath)
    {
        if (ContainsControlChars(rawPath))
            return new SafetyVerdict(false, "路径包含非法控制字符，永久拒绝");

        var s = Environment.ExpandEnvironmentVariables(rawPath.Trim()).Trim('"').Trim();
        if (string.IsNullOrWhiteSpace(s) || ContainsControlChars(s))
            return new SafetyVerdict(false, "空路径或包含控制字符");

        var normSep = s.Replace('/', '\\');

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

        return null;
    }

    public static SafetyVerdict CheckPath(string? path, bool allowReal)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new SafetyVerdict(false, "空路径");

        var syntaxFail = ValidateRawPathSyntax(path);
        if (syntaxFail != null)
            return syntaxFail;

        var full = CanonicalizePath(path);
        var realResolved = ResolveRealPathInternal(full, resolveLeaf: false, out var unresolvableReparse);
        if (unresolvableReparse || string.IsNullOrEmpty(realResolved))
            return new SafetyVerdict(false, "父路径包含无法解析的重解析点/符号链接，基于 Fail-Closed 永久拒绝");

        var sandboxReal = ResolveFinalPath(SandboxDir);
        var inSandbox = (PathHasPrefix(full, SandboxDir) || PathHasPrefix(full, sandboxReal)) &&
                        (PathHasPrefix(realResolved, SandboxDir) || PathHasPrefix(realResolved, sandboxReal));

        var perm = CheckSingleCanonicalPathPermanentRules(full, inSandbox);
        if (!perm.Allowed)
            return perm;

        if (!realResolved.Equals(full, StringComparison.OrdinalIgnoreCase))
        {
            var realPerm = CheckSingleCanonicalPathPermanentRules(realResolved, inSandbox);
            if (!realPerm.Allowed)
                return new SafetyVerdict(false, $"父路径包含符号链接或盘符映射指向受保护区域（{realPerm.Reason}），永久拒绝");
        }

        if (inSandbox)
            return new SafetyVerdict(true, "sandbox");

        if (!allowReal)
            return new SafetyVerdict(false, "不在沙箱内，且未启用真实模式（--allow-real）");

        return new SafetyVerdict(true, "allow-real");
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

    private static SafetyVerdict? CheckRegistryPermanentCommon(string norm, bool isValueCheck)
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
            var wowStripped = StripWow6432Node(candidate);
            foreach (var variant in new[] { candidate, wowStripped })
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

                    if (!isValueCheck && (string.IsNullOrEmpty(clsSub) || ProtectedClassesContainers.Contains(clsSub)))
                        return new SafetyVerdict(false, $"受保护的 Classes 容器根键（{clsSub}），永久拒绝");
                }

                if (!isValueCheck)
                {
                    if (ProtectedContainerRegKeys.Contains(variant))
                        return new SafetyVerdict(false, "受保护的注册表容器根键，永久拒绝");

                    if (TryGetTopLevelSoftwareVendor(variant, out var vendor) && ProtectedVendorRootNames.Contains(vendor))
                        return new SafetyVerdict(false, $"受保护的硬件/系统厂商根键（{vendor}），禁止整树删除");
                }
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

        var permFail = CheckRegistryPermanentCommon(norm, isValueCheck: false);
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

        var permFail = CheckRegistryPermanentCommon(norm, isValueCheck: true);
        if (permFail != null)
            return permFail;

        // 在受保护容器键（如 ...\Run 或 Classes\Directory）下禁止删空值名
        foreach (var candidate in ExpandRegistryAliasesForCheck(norm))
        {
            var wowStripped = StripWow6432Node(candidate);
            foreach (var variant in new[] { candidate, wowStripped })
            {
                if (string.IsNullOrWhiteSpace(valueName))
                {
                    if (ProtectedContainerRegKeys.Contains(variant))
                        return new SafetyVerdict(false, "禁止删除受保护注册表容器键的默认值");
                    if (TryExtractClassesSubPath(variant, out var clsSub) &&
                        (string.IsNullOrEmpty(clsSub) || ProtectedClassesContainers.Contains(clsSub)))
                        return new SafetyVerdict(false, "禁止删除受保护 Classes 容器键的默认值");
                }
            }
        }

        if (PathHasPrefix(norm, SandboxRegRoot))
            return new SafetyVerdict(true, "sandbox");

        if (!allowReal)
            return new SafetyVerdict(false, "不在沙箱内，且未启用真实模式（--allow-real）");

        return new SafetyVerdict(true, "allow-real");
    }
}

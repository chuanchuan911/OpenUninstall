using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace OpenUninstall.Core;

/// <summary>
/// 基于 Win32 Job Object 与 Toolhelp 进程树快照的卸载进程启动与等待器：
/// 1) 解决 NSIS (Au_.exe) / Inno Setup (_isetup) 等自复制卸载器父进程提前退出导致的竞态问题
/// 2) 使用 CreateToolhelp32Snapshot 跨提权边界查询子进程（非提权态也能感知提权子进程，绝不因 Access Denied 误判提前退出）
/// 3) 自动忽略卸载器弹出的浏览器反馈页（Chrome/Edge/Firefox 等），避免卡死 30 分钟；超时严格返回 TimedOut=true
/// 4) 支持 CancellationToken（用户随时可跳过等待，绝不强杀卸载进程）
/// 5) 遇到 ERROR_ELEVATION_REQUIRED (740) 回退 UAC 提权执行后，继续通过 Toolhelp 追踪其全部后代进程树
/// </summary>
public static class JobProcessRunner
{
    private const uint CREATE_SUSPENDED = 0x00000004;
    private const uint WAIT_OBJECT_0 = 0x00000000;
    private const uint WAIT_TIMEOUT = 0x00000102;
    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int ERROR_ELEVATION_REQUIRED = 740;
    private const int ERROR_CANCELLED = 1223;
    private const int ERROR_MORE_DATA = 234;
    private const int JobObjectBasicAccountingInformation = 1;
    private const int JobObjectBasicProcessIdList = 3;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    private static readonly HashSet<string> IgnoredTrailingProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "zen", "brave", "opera", "vivaldi", "iexplore",
        "explorer", "werfault", "conhost", "runtimebroker", "backgroundtaskhost"
    };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_ACCOUNTING_INFORMATION
    {
        public long TotalUserTime;
        public long TotalKernelTime;
        public long ThisPeriodTotalUserTime;
        public long ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount;
        public uint TotalProcesses;
        public uint ActiveProcesses;
        public uint TotalTerminatedProcesses;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(
        IntPtr hJob, int infoClass, out JOBOBJECT_BASIC_ACCOUNTING_INFORMATION info,
        int infoLength, out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(
        IntPtr hJob, int infoClass, IntPtr lpJobObjectInformation,
        int infoLength, out int returnLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(
        IntPtr hProcess,
        out long lpCreationTime,
        out long lpExitTime,
        out long lpKernelTime,
        out long lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    public sealed record RunResult(bool Launched, bool Completed, bool TimedOut, int ExitCode, int LastWin32Error, bool Cancelled = false);

    private static Dictionary<int, (int ParentPid, string ExeName)>? SnapshotProcesses()
    {
        var snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == INVALID_HANDLE_VALUE || snap == IntPtr.Zero)
            return null;

        try
        {
            var map = new Dictionary<int, (int ParentPid, string ExeName)>(256);
            var pe = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (Process32FirstW(snap, ref pe))
            {
                do
                {
                    map[(int)pe.th32ProcessID] = ((int)pe.th32ParentProcessID, pe.szExeFile ?? "");
                }
                while (Process32NextW(snap, ref pe));
            }
            return map;
        }
        finally
        {
            CloseHandle(snap);
        }
    }

    private static bool IsIgnoredExe(string exeName)
    {
        if (string.IsNullOrWhiteSpace(exeName))
            return false;
        var baseName = Path.GetFileNameWithoutExtension(exeName);
        return IgnoredTrailingProcesses.Contains(baseName);
    }

    private static bool HasNonBrowserActiveJobProcess(IntPtr hJob)
    {
        var capacity = 128;
        while (capacity <= 2048)
        {
            var bufSize = 8 + capacity * IntPtr.Size;
            var buf = Marshal.AllocHGlobal(bufSize);
            try
            {
                if (!QueryInformationJobObject(hJob, JobObjectBasicProcessIdList, buf, bufSize, out _))
                {
                    var err = Marshal.GetLastWin32Error();
                    if (err == ERROR_MORE_DATA && capacity < 2048)
                    {
                        capacity *= 2;
                        continue;
                    }
                    // 回退至基本计数
                    return QueryInformationJobObject(hJob, JobObjectBasicAccountingInformation,
                        out var acct, Marshal.SizeOf<JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>(), out _) && acct.ActiveProcesses > 0;
                }

                var count = Marshal.ReadInt32(buf, 4);
                if (count <= 0) return false;

                var snap = SnapshotProcesses();
                var pidOffset = 8;
                var limit = Math.Min(count, capacity);
                for (var i = 0; i < limit; i++)
                {
                    var pid = (int)Marshal.ReadIntPtr(buf, pidOffset + i * IntPtr.Size).ToInt64();
                    if (pid <= 0) continue;

                    if (snap != null)
                    {
                        if (!snap.TryGetValue(pid, out var info))
                            continue; // 已退出
                        if (!IsIgnoredExe(info.ExeName))
                            return true;
                        continue;
                    }

                    // Toolhelp 失败时的保守回退
                    try
                    {
                        using var p = Process.GetProcessById(pid);
                        if (p.HasExited) continue;
                        if (!IgnoredTrailingProcesses.Contains(p.ProcessName))
                            return true;
                    }
                    catch (ArgumentException)
                    {
                        // PID 已不存在
                    }
                    catch (Win32Exception)
                    {
                        // 提权/受保护子进程拒绝访问：明确仍在运行，保守视为活动进程！
                        return true;
                    }
                    catch
                    {
                        return true;
                    }
                }
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        return false;
    }

    private static long TryGetProcessCreationFileTime(int pid)
    {
        if (pid <= 0) return 0;
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (h == IntPtr.Zero || h == INVALID_HANDLE_VALUE)
            return 0;
        try
        {
            return GetProcessTimes(h, out var creation, out _, out _, out _) ? creation : 0;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    private static void UpdateTrackedDescendants(
        Dictionary<int, (int ParentPid, string ExeName)> snap,
        Dictionary<int, (long CreationFt, string ExeName)> tracked,
        int rootPid,
        bool rootAlive,
        bool allowRootAsParent,
        long launchFloorFt)
    {
        // 1. 清除已退出或 PID 已被新进程复用的过期追踪项（防 Windows PID 复用导致死等无关进程 30 分钟）
        var stale = new List<int>();
        foreach (var kv in tracked)
        {
            var pid = kv.Key;
            if (pid == rootPid && allowRootAsParent)
                continue;

            if (!snap.TryGetValue(pid, out var curInfo))
            {
                stale.Add(pid);
                continue;
            }

            if (!string.IsNullOrEmpty(kv.Value.ExeName) &&
                !curInfo.ExeName.Equals(kv.Value.ExeName, StringComparison.OrdinalIgnoreCase))
            {
                stale.Add(pid);
                continue;
            }

            if (kv.Value.CreationFt > 0)
            {
                var curFt = TryGetProcessCreationFileTime(pid);
                if (curFt > 0 && curFt != kv.Value.CreationFt)
                    stale.Add(pid);
            }
        }
        foreach (var pid in stale)
            tracked.Remove(pid);

        if (!rootAlive && !allowRootAsParent)
            tracked.Remove(rootPid);

        // 2. 递归吸收当前活动被追踪进程的新派生子孙（验证创建时间不早于启动窗口）
        bool added;
        do
        {
            added = false;
            foreach (var kv in snap)
            {
                var pid = kv.Key;
                if (pid <= 0 || tracked.ContainsKey(pid))
                    continue;
                if (!tracked.ContainsKey(kv.Value.ParentPid))
                    continue;

                var creationFt = TryGetProcessCreationFileTime(pid);
                if (creationFt > 0 && launchFloorFt > 0 && creationFt < launchFloorFt)
                    continue; // 明显早于卸载器启动时间的进程不可能是其后代（父 PID 被复用）

                tracked[pid] = (creationFt, kv.Value.ExeName);
                added = true;
            }
        }
        while (added);
    }

    private static bool HasActiveTrackedNonBrowserDescendant(
        int rootPid,
        Dictionary<int, (long CreationFt, string ExeName)> tracked,
        bool allowRootAsParent,
        long launchFloorFt)
    {
        var snap = SnapshotProcesses();
        if (snap == null)
            return false;

        UpdateTrackedDescendants(snap, tracked, rootPid, rootAlive: false, allowRootAsParent, launchFloorFt);
        foreach (var kv in tracked)
        {
            if (kv.Key == rootPid) continue;
            if (snap.TryGetValue(kv.Key, out var info) && !IsIgnoredExe(info.ExeName))
                return true;
        }
        return false;
    }

    public static RunResult RunAndWaitTree(
        string exe,
        string arguments,
        TimeSpan timeout,
        bool allowElevation = true,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return new RunResult(false, false, false, -1, 0, Cancelled: true);

        var exeExp = Environment.ExpandEnvironmentVariables((exe ?? "").Trim()).Trim('"').Trim();
        if (string.IsNullOrWhiteSpace(exeExp) ||
            exeExp.Contains('"') ||
            exeExp.Contains('\0') ||
            exeExp.Contains('\r') ||
            exeExp.Contains('\n'))
            return new RunResult(false, false, false, -1, 87); // ERROR_INVALID_PARAMETER

        if (exeExp.Equals("msiexec", StringComparison.OrdinalIgnoreCase) ||
            exeExp.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase))
        {
            var sysMsi = Path.Combine(Environment.SystemDirectory, "msiexec.exe");
            if (File.Exists(sysMsi))
                exeExp = sysMsi;
        }

        var argsClean = (arguments ?? "").Trim();
        var cmdLine = string.IsNullOrWhiteSpace(argsClean)
            ? $"\"{exeExp}\""
            : $"\"{exeExp}\" {argsClean}";

        var appName = Path.IsPathRooted(exeExp) && File.Exists(exeExp) ? exeExp : null;

        var workDir = Path.GetDirectoryName(exeExp);
        if (string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir))
            workDir = null;

        var deadline = DateTime.UtcNow + timeout;

        var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
        var hJob = CreateJobObjectW(IntPtr.Zero, null);
        try
        {
            // CreateProcessW 可能原地改写 lpCommandLine，必须传入可写 StringBuilder 缓冲而非不可变 string
            var cmdBuf = new StringBuilder(cmdLine, cmdLine.Length + 16);
            if (CreateProcessW(appName, cmdBuf, IntPtr.Zero, IntPtr.Zero, false, CREATE_SUSPENDED,
                IntPtr.Zero, workDir, ref si, out var pi))
            {
                try
                {
                    var attached = hJob != IntPtr.Zero && AssignProcessToJobObject(hJob, pi.hProcess);
                    var resumeRc = ResumeThread(pi.hThread);
                    if (resumeRc == unchecked((uint)-1))
                    {
                        var resumeErr = Marshal.GetLastWin32Error();
                        TerminateProcess(pi.hProcess, 1);
                        return new RunResult(false, false, false, -1, resumeErr);
                    }

                    uint rc = WAIT_TIMEOUT;
                    while (DateTime.UtcNow < deadline)
                    {
                        if (cancellationToken.IsCancellationRequested)
                            return new RunResult(true, false, false, -1, 0, Cancelled: true);

                        rc = WaitForSingleObject(pi.hProcess, 150);
                        if (rc != WAIT_TIMEOUT)
                            break;
                    }

                    if (rc == WAIT_OBJECT_0)
                    {
                        GetExitCodeProcess(pi.hProcess, out var code);
                        if (attached)
                        {
                            // 仅等待真正的卸载子进程（如 NSIS Au_.exe / Inno _isetup），忽略浏览器卸载问卷页
                            var childrenDone = false;
                            while (DateTime.UtcNow < deadline)
                            {
                                if (cancellationToken.IsCancellationRequested)
                                    return new RunResult(true, false, false, unchecked((int)code), 0, Cancelled: true);
                                if (!HasNonBrowserActiveJobProcess(hJob))
                                {
                                    childrenDone = true;
                                    break;
                                }
                                Thread.Sleep(80);
                            }

                            if (!childrenDone)
                                return new RunResult(true, false, true, unchecked((int)code), 0);
                        }
                        return new RunResult(true, true, false, unchecked((int)code), 0);
                    }

                    if (rc == WAIT_TIMEOUT)
                        return new RunResult(true, false, true, -1, 0);

                    return new RunResult(true, false, false, -1, Marshal.GetLastWin32Error());
                }
                finally
                {
                    CloseHandle(pi.hThread);
                    CloseHandle(pi.hProcess);
                }
            }

            var err = Marshal.GetLastWin32Error();
            if (allowElevation && err == ERROR_ELEVATION_REQUIRED)
            {
                try
                {
                    var launchFloorFt = DateTime.UtcNow.AddSeconds(-5).ToFileTimeUtc();
                    using var proc = Process.Start(new ProcessStartInfo
                    {
                        FileName = exeExp,
                        Arguments = argsClean,
                        WorkingDirectory = workDir ?? "",
                        UseShellExecute = true,
                        Verb = "runas"
                    });
                    if (proc == null)
                        return new RunResult(false, false, false, -1, err);

                    var rootPid = proc.Id;
                    var rootExe = Path.GetFileName(exeExp);
                    var rootCreationFt = TryGetProcessCreationFileTime(rootPid);
                    var tracked = new Dictionary<int, (long CreationFt, string ExeName)>
                    {
                        [rootPid] = (rootCreationFt, rootExe)
                    };

                    while (DateTime.UtcNow < deadline)
                    {
                        if (cancellationToken.IsCancellationRequested)
                            return new RunResult(true, false, false, -1, 0, Cancelled: true);

                        var snap = SnapshotProcesses();
                        if (snap != null)
                            UpdateTrackedDescendants(snap, tracked, rootPid, rootAlive: true, allowRootAsParent: true, launchFloorFt);

                        if (proc.WaitForExit(50))
                        {
                            var exitCode = -1;
                            try { exitCode = proc.ExitCode; } catch { }

                            // 提权进程无法加入当前非提权 Job Object，因此通过 Toolhelp 继续追踪其 NSIS/Inno 子进程树直至全部退出
                            // 仅在父进程刚退出后的首轮允许通过 rootPid 吸收临终派生子进程，随后立即摘除 rootPid 防 PID 复用挂死
                            Thread.Sleep(250);
                            var firstSweep = true;
                            var childrenDone = false;
                            while (DateTime.UtcNow < deadline)
                            {
                                if (cancellationToken.IsCancellationRequested)
                                    return new RunResult(true, false, false, exitCode, 0, Cancelled: true);
                                var hasActive = HasActiveTrackedNonBrowserDescendant(rootPid, tracked, allowRootAsParent: firstSweep, launchFloorFt);
                                firstSweep = false;
                                if (!hasActive)
                                {
                                    childrenDone = true;
                                    break;
                                }
                                Thread.Sleep(100);
                            }

                            if (!childrenDone)
                                return new RunResult(true, false, true, exitCode, 0);

                            return new RunResult(true, true, false, exitCode, 0);
                        }
                    }

                    return new RunResult(true, false, true, -1, 0);
                }
                catch (Win32Exception wex)
                {
                    return new RunResult(false, false, false, -1, wex.NativeErrorCode, Cancelled: wex.NativeErrorCode == ERROR_CANCELLED);
                }
            }

            return new RunResult(false, false, false, -1, err);
        }
        finally
        {
            if (hJob != IntPtr.Zero)
                CloseHandle(hJob);
        }
    }
}

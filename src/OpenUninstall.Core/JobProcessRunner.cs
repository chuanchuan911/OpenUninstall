using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace OpenUninstall.Core;

/// <summary>
/// 基于 Win32 Job Object 与 Toolhelp 进程树快照的卸载进程启动与等待器：
/// 1) 解决 NSIS (Au_.exe) / Inno Setup (_isetup) 等自复制卸载器父进程提前退出导致的竞态问题
/// 2) 使用 CreateToolhelp32Snapshot 跨提权边界查询子进程。无法确认已结束时返回未完成。
/// 3) 自动忽略卸载器弹出的浏览器反馈页（Chrome/Edge/Firefox 等），避免卡死 30 分钟；超时严格返回 TimedOut=true
/// 4) 支持 CancellationToken（用户随时可跳过等待，绝不强杀卸载进程）
/// 5) 遇到 ERROR_ELEVATION_REQUIRED (740) 回退 UAC 提权执行后，通过 Toolhelp 追踪可观测的后代进程
/// </summary>
public static class JobProcessRunner
{
    private const uint CREATE_SUSPENDED = 0x00000004;
    private const uint CREATE_NEW_PROCESS_GROUP = 0x00000200;
    private const uint WAIT_OBJECT_0 = 0x00000000;
    private const uint WAIT_TIMEOUT = 0x00000102;
    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int ERROR_ELEVATION_REQUIRED = 740;
    private const int ERROR_CANCELLED = 1223;
    private const int ERROR_NO_MORE_FILES = 18;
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
            if (!Process32FirstW(snap, ref pe))
                return null;
            do
            {
                map[(int)pe.th32ProcessID] = ((int)pe.th32ParentProcessID, pe.szExeFile ?? "");
            }
            while (Process32NextW(snap, ref pe));
            return Marshal.GetLastWin32Error() == ERROR_NO_MORE_FILES ? map : null;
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

    private static bool? HasNonBrowserActiveJobProcess(IntPtr hJob)
    {
        var capacity = 128;
        while (true)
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
                        out var acct, Marshal.SizeOf<JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>(), out _) ? acct.ActiveProcesses > 0 : null;
                }

                var count = Marshal.ReadInt32(buf, 4);
                if (Marshal.ReadInt32(buf) > count || count > capacity) return true;
                if (count <= 0) return false;

                var snap = SnapshotProcesses();
                if (snap == null) return true; // 已知 Job 非空，无法证明只剩浏览器。
                for (var i = 0; i < count; i++)
                {
                    var pid = (int)Marshal.ReadIntPtr(buf, 8 + i * IntPtr.Size).ToInt64();
                    // 两次快照间进程退出后必须重查 Job，避免漏掉刚派生的子进程。
                    if (!snap.TryGetValue(pid, out var info) || !IsIgnoredExe(info.ExeName))
                        return true;
                }
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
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
        bool allowRootAsParent,
        long launchFloorFt)
    {
        // 1. 清除已退出或 PID 已被新进程复用的过期追踪项（防 Windows PID 复用导致死等无关进程 30 分钟）
        var stale = new List<int>();
        var justExited = new List<int>();
        foreach (var kv in tracked)
        {
            var pid = kv.Key;
            if (pid == rootPid && allowRootAsParent)
                continue;

            if (!snap.TryGetValue(pid, out var curInfo))
            {
                justExited.Add(pid);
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

        if (!allowRootAsParent)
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

        // 两次快照间退出的已知子进程仍可能有刚派生的孙进程，吸收完毕再摘除。
        foreach (var pid in justExited)
            tracked.Remove(pid);
    }

    private static RunResult? Interruption(Stopwatch clock, TimeSpan timeout, CancellationToken token, bool launched)
    {
        if (token.IsCancellationRequested)
            return new RunResult(launched, false, false, -1, 0, Cancelled: true);
        if (clock.Elapsed >= timeout)
            return new RunResult(launched, false, true, -1, 0);
        return null;
    }

    // 没有 Job（例如 UAC 或 AssignProcessToJobObject 失败）时，父进程存活期间也必须持续采集后代。
    internal static RunResult WaitForTree(IntPtr process, int rootPid, IntPtr job, long launchFloorFt,
        Stopwatch clock, TimeSpan timeout, CancellationToken token)
    {
        int Slice(int maxMs) => (int)Math.Clamp(Math.Ceiling((timeout - clock.Elapsed).TotalMilliseconds), 0, maxMs);
        if (job == IntPtr.Zero && GetProcessTimes(process, out var creation, out _, out _, out _) && creation > 0)
            launchFloorFt = creation;
        var tracked = job == IntPtr.Zero
            ? new Dictionary<int, (long CreationFt, string ExeName)> { [rootPid] = (launchFloorFt, "") }
            : null;

        bool exited = false;
        bool firstSweep = true;
        uint exitCode = 0;
        while (true)
        {
            if (Interruption(clock, timeout, token, launched: true) is { } stopped)
                return stopped;

            bool? active = null;
            if (tracked != null)
            {
                var snap = SnapshotProcesses();
                if (snap == null)
                    return new RunResult(true, false, false, -1, Marshal.GetLastWin32Error());

                UpdateTrackedDescendants(snap, tracked, rootPid, !exited || firstSweep, launchFloorFt);
                if (exited)
                {
                    firstSweep = false;
                    active = tracked.Any(kv => kv.Key != rootPid && !IsIgnoredExe(kv.Value.ExeName));
                }
            }

            if (!exited)
            {
                var rc = WaitForSingleObject(process, (uint)Slice(tracked == null ? 100 : 50));
                if (rc == WAIT_TIMEOUT) continue;
                if (rc != WAIT_OBJECT_0 || !GetExitCodeProcess(process, out exitCode))
                    return new RunResult(true, false, false, -1, Marshal.GetLastWin32Error());
                exited = true;
                continue;
            }

            active ??= HasNonBrowserActiveJobProcess(job);
            if (active == null)
                return new RunResult(true, false, false, -1, Marshal.GetLastWin32Error());
            if (!active.Value)
                return Interruption(clock, timeout, token, launched: true)
                    ?? new RunResult(true, true, false, unchecked((int)exitCode), 0);
            token.WaitHandle.WaitOne(Slice(80));
        }
    }

    public static RunResult RunAndWaitTree(
        string exe,
        string arguments,
        TimeSpan timeout,
        bool allowElevation = true,
        CancellationToken cancellationToken = default,
        string? expectedExecutable = null)
    {
        var clock = Stopwatch.StartNew();
        if (Interruption(clock, timeout, cancellationToken, launched: false) is { } stopped)
            return stopped;

        // 已确认的卸载计划包含解析后的绝对路径，不得在启动时再次展开其中的 %...%。
        var exeExp = exe ?? "";
        if (exeExp.IndexOfAny(['\0', '\r', '\n']) >= 0 || (arguments ?? "").IndexOfAny(['\0', '\r', '\n']) >= 0)
            return new RunResult(false, false, false, -1, 87);
        exeExp = exeExp.Trim();
        if (exeExp.Length >= 2 && exeExp[0] == '"' && exeExp[^1] == '"')
            exeExp = exeExp[1..^1];
        if (string.IsNullOrWhiteSpace(exeExp) || exeExp.Contains('"'))
            return new RunResult(false, false, false, -1, 87);

        if (!Path.IsPathFullyQualified(exeExp))
        {
            var name = exeExp.ToLowerInvariant();
            if (name is "msiexec" or "msiexec.exe" or "cmd" or "cmd.exe")
                exeExp = Path.Combine(Environment.SystemDirectory, Path.GetFileNameWithoutExtension(name) + ".exe");
            else
                return new RunResult(false, false, false, -1, 87);
        }

        var argsClean = (arguments ?? "").Trim();
        var cmdLine = string.IsNullOrEmpty(argsClean) ? $"\"{exeExp}\"" : $"\"{exeExp}\" {argsClean}";
        var workDir = Path.GetDirectoryName(exeExp);
        if (string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir))
            workDir = null;

        var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
        using var image = expectedExecutable == null ? null : ExecutableObservation.Acquire(exeExp, expectedExecutable);
        var hJob = CreateJobObjectW(IntPtr.Zero, null);
        try
        {
            // CreateProcessW 可能原地改写 lpCommandLine，需要可写缓冲。
            var cmdBuf = new StringBuilder(cmdLine, cmdLine.Length + 16);
            if (Interruption(clock, timeout, cancellationToken, launched: false) is { } beforeStart)
                return beforeStart;
            var launchFloorFt = DateTime.UtcNow.ToFileTimeUtc();
            // 独立控制台进程组，避免 oucli 收到 Ctrl+C 时系统同时终止正在工作的卸载器。
            if (CreateProcessW(exeExp, cmdBuf, IntPtr.Zero, IntPtr.Zero, false, CREATE_SUSPENDED | CREATE_NEW_PROCESS_GROUP,
                IntPtr.Zero, workDir, ref si, out var pi))
            {
                try
                {
                    image?.Dispose();
                    var attached = hJob != IntPtr.Zero && AssignProcessToJobObject(hJob, pi.hProcess);
                    if (ResumeThread(pi.hThread) == uint.MaxValue)
                    {
                        var resumeErr = Marshal.GetLastWin32Error();
                        TerminateProcess(pi.hProcess, 1);
                        return new RunResult(false, false, false, -1, resumeErr);
                    }
                    return WaitForTree(pi.hProcess, pi.dwProcessId, attached ? hJob : IntPtr.Zero,
                        launchFloorFt, clock, timeout, cancellationToken);
                }
                finally
                {
                    CloseHandle(pi.hThread);
                    CloseHandle(pi.hProcess);
                }
            }

            var err = Marshal.GetLastWin32Error();
            if (!allowElevation || err != ERROR_ELEVATION_REQUIRED)
                return new RunResult(false, false, false, -1, err);
            if (Interruption(clock, timeout, cancellationToken, launched: false) is { } beforeElevation)
                return beforeElevation;

            bool launched = false;
            try
            {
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

                launched = true;
                image?.Dispose();
                return WaitForTree(proc.Handle, proc.Id, IntPtr.Zero, launchFloorFt, clock, timeout, cancellationToken);
            }
            catch (Win32Exception wex)
            {
                return new RunResult(launched, false, false, -1, wex.NativeErrorCode,
                    Cancelled: wex.NativeErrorCode == ERROR_CANCELLED);
            }
        }
        finally
        {
            if (hJob != IntPtr.Zero)
                CloseHandle(hJob);
        }
    }
}

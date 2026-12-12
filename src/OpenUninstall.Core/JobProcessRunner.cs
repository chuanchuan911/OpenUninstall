using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OpenUninstall.Core;

/// <summary>
/// 基于 Win32 Job Object 的进程树启动与等待器：
/// 1) 解决 NSIS (Au_.exe) / Inno Setup (_isetup) 等自复制卸载器父进程提前退出导致的竞态问题
/// 2) 主进程退出后检查残留子进程，自动忽略卸载器弹出的浏览器反馈页（Chrome/Edge/Firefox 等），避免卡死 30 分钟
/// 3) 支持 CancellationToken（用户随时可跳过等待，绝不强杀卸载进程）
/// 4) 遇到 ERROR_ELEVATION_REQUIRED (740) 时自动回退到 UAC 提权执行
/// </summary>
public static class JobProcessRunner
{
    private const uint CREATE_SUSPENDED = 0x00000004;
    private const uint WAIT_OBJECT_0 = 0x00000000;
    private const uint WAIT_TIMEOUT = 0x00000102;
    private const int ERROR_ELEVATION_REQUIRED = 740;
    private const int JobObjectBasicAccountingInformation = 1;
    private const int JobObjectBasicProcessIdList = 3;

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
        string lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    public sealed record RunResult(bool Launched, bool Completed, bool TimedOut, int ExitCode, int LastWin32Error, bool Cancelled = false);

    private static bool HasNonBrowserActiveJobProcess(IntPtr hJob)
    {
        const int maxPids = 64;
        var bufSize = 8 + maxPids * IntPtr.Size;
        var buf = Marshal.AllocHGlobal(bufSize);
        try
        {
            if (!QueryInformationJobObject(hJob, JobObjectBasicProcessIdList, buf, bufSize, out _))
            {
                // 回退至基本计数
                return QueryInformationJobObject(hJob, JobObjectBasicAccountingInformation,
                    out var acct, Marshal.SizeOf<JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>(), out _) && acct.ActiveProcesses > 0;
            }

            var count = Marshal.ReadInt32(buf, 4);
            if (count <= 0) return false;

            var pidOffset = 8;
            for (var i = 0; i < Math.Min(count, maxPids); i++)
            {
                var pid = (int)Marshal.ReadIntPtr(buf, pidOffset + i * IntPtr.Size).ToInt64();
                try
                {
                    using var p = Process.GetProcessById(pid);
                    if (p.HasExited) continue;
                    if (!IgnoredTrailingProcesses.Contains(p.ProcessName))
                        return true;
                }
                catch
                {
                    // 进程已退出或不可查询
                }
            }
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    public static RunResult RunAndWaitTree(
        string exe,
        string arguments,
        TimeSpan timeout,
        bool allowElevation = true,
        CancellationToken cancellationToken = default)
    {
        var exeExp = Environment.ExpandEnvironmentVariables(exe.Trim()).Trim('"');
        if (string.IsNullOrWhiteSpace(exeExp))
            return new RunResult(false, false, false, -1, 2);

        var cmdLine = string.IsNullOrWhiteSpace(arguments)
            ? $"\"{exeExp}\""
            : $"\"{exeExp}\" {arguments.Trim()}";

        var workDir = Path.GetDirectoryName(exeExp);
        if (string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir))
            workDir = null;

        var deadline = DateTime.UtcNow + timeout;

        var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
        var hJob = CreateJobObjectW(IntPtr.Zero, null);
        try
        {
            if (CreateProcessW(null, cmdLine, IntPtr.Zero, IntPtr.Zero, false, CREATE_SUSPENDED,
                IntPtr.Zero, workDir, ref si, out var pi))
            {
                try
                {
                    var attached = hJob != IntPtr.Zero && AssignProcessToJobObject(hJob, pi.hProcess);
                    ResumeThread(pi.hThread);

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
                            while (DateTime.UtcNow < deadline)
                            {
                                if (cancellationToken.IsCancellationRequested)
                                    return new RunResult(true, true, false, unchecked((int)code), 0, Cancelled: true);
                                if (!HasNonBrowserActiveJobProcess(hJob))
                                    break;
                                Thread.Sleep(80);
                            }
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
                    using var proc = Process.Start(new ProcessStartInfo
                    {
                        FileName = exeExp,
                        Arguments = arguments ?? "",
                        WorkingDirectory = workDir ?? "",
                        UseShellExecute = true,
                        Verb = "runas"
                    });
                    if (proc == null)
                        return new RunResult(false, false, false, -1, err);

                    while (DateTime.UtcNow < deadline)
                    {
                        if (cancellationToken.IsCancellationRequested)
                            return new RunResult(true, false, false, -1, 0, Cancelled: true);
                        if (proc.WaitForExit(150))
                        {
                            Thread.Sleep(350);
                            return new RunResult(true, true, false, proc.ExitCode, 0);
                        }
                    }

                    return new RunResult(true, false, true, -1, 0);
                }
                catch (Win32Exception wex)
                {
                    return new RunResult(false, false, false, -1, wex.NativeErrorCode);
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

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OpenUninstall.Core;

/// <summary>
/// 基于 Win32 Job Object 的进程树启动与等待器：
/// 解决 NSIS (Au_.exe) / Inno Setup (_isetup) 等自复制卸载器父进程提前退出导致的竞态问题，
/// 并在遇到 ERROR_ELEVATION_REQUIRED (740) 时自动回退到 UAC 提权执行。
/// </summary>
public static class JobProcessRunner
{
    private const uint CREATE_SUSPENDED = 0x00000004;
    private const uint INFINITE = 0xFFFFFFFF;
    private const uint WAIT_OBJECT_0 = 0x00000000;
    private const uint WAIT_TIMEOUT = 0x00000102;
    private const int ERROR_ELEVATION_REQUIRED = 740;
    private const int JobObjectBasicAccountingInformation = 1;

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

    public sealed record RunResult(bool Launched, bool Completed, bool TimedOut, int ExitCode, int LastWin32Error);

    public static RunResult RunAndWaitTree(string exe, string arguments, TimeSpan timeout, bool allowElevation = true)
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

        var timeoutMs = timeout.TotalMilliseconds >= int.MaxValue ? INFINITE : (uint)Math.Max(1000, timeout.TotalMilliseconds);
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

                    var rc = WaitForSingleObject(pi.hProcess, timeoutMs);
                    if (rc == WAIT_OBJECT_0)
                    {
                        GetExitCodeProcess(pi.hProcess, out var code);
                        if (attached)
                        {
                            while (DateTime.UtcNow < deadline)
                            {
                                if (!QueryInformationJobObject(hJob, JobObjectBasicAccountingInformation,
                                    out var acct, Marshal.SizeOf<JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>(), out _) ||
                                    acct.ActiveProcesses == 0)
                                    break;
                                Thread.Sleep(50);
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

                    var exited = proc.WaitForExit((int)Math.Min(int.MaxValue, timeout.TotalMilliseconds));
                    if (!exited)
                        return new RunResult(true, false, true, -1, 0);

                    // 提权进程无法挂入非提权 Job，短暂留 350ms 给 NSIS/Inno 子进程收尾
                    Thread.Sleep(350);
                    return new RunResult(true, true, false, proc.ExitCode, 0);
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

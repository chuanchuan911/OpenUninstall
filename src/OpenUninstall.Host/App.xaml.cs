using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using OpenUninstall.Core;

namespace OpenUninstall.Host;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = @"Local\OpenUninstall.SingleInstance";
    private const int SW_RESTORE = 9;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstance;
    private bool _isOffscreen;

    protected override void OnStartup(StartupEventArgs e)
    {
        _isOffscreen = e.Args.Any(a => a.Equals("--offscreen", StringComparison.OrdinalIgnoreCase));

        // 全局未捕获异常兜底：写入 %LOCALAPPDATA%\OpenUninstall\logs\crash.log，避免静默闪退
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        // 桌面交互模式启用单实例检测：若已有窗口在运行则唤醒前置，避免双开竞争（离屏截图自动化除外）
        if (!_isOffscreen)
        {
            try
            {
                _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out var createdNew);
                _ownsSingleInstance = createdNew;
                if (!createdNew)
                {
                    BringExistingWindowToFront();
                    Shutdown(0);
                    return;
                }
            }
            catch (Exception ex)
            {
                AuditLogService.WriteCrash("SingleInstanceMutex", ex);
            }
        }

        base.OnStartup(e);
        var win = new MainWindow(e.Args);
        MainWindow = win;
        win.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsSingleInstance && _singleInstanceMutex != null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { }
        }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
        base.OnExit(e);
    }

    private static void BringExistingWindowToFront()
    {
        try
        {
            var hwnd = FindWindowW(null, "OpenUninstall");
            if (hwnd != IntPtr.Zero)
            {
                ShowWindow(hwnd, SW_RESTORE);
                SetForegroundWindow(hwnd);
            }
        }
        catch
        {
            // ignore
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AuditLogService.WriteCrash("DispatcherUnhandledException", e.Exception);
        if (!_isOffscreen)
        {
            try
            {
                System.Windows.MessageBox.Show(
                    $"程序发生未预期异常，错误详情已写入本地崩溃日志：\n{AuditLogService.CrashFilePath}\n\n{e.Exception.Message}",
                    "OpenUninstall 异常保护",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            catch { }
        }
        e.Handled = true;
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        AuditLogService.WriteCrash("AppDomainUnhandledException", e.ExceptionObject as Exception);
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        AuditLogService.WriteCrash("UnobservedTaskException", e.Exception);
        e.SetObserved();
    }
}

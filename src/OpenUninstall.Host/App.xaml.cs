using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using OpenUninstall.Core;

namespace OpenUninstall.Host;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = @"Local\OpenUninstall.SingleInstance";
    private const int SW_RESTORE = 9;

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstance;
    private bool _isOffscreen;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 全局未捕获异常兜底：写入 %LOCALAPPDATA%\OpenUninstall\logs\crash.log，避免静默闪退
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        // 解析失败时也不能在无人值守任务中弹出模态对话框。
        _isOffscreen = e.Args.Any(a => a.Equals("--offscreen", StringComparison.OrdinalIgnoreCase) ||
                                         a.Equals("--screenshot", StringComparison.OrdinalIgnoreCase));
        try
        {
            var options = StartupOptions.Parse(e.Args);
            _isOffscreen = options.Automation;
            if (!options.Offscreen)
            {
                if (options.Handoff.HasValue && !BcuEngineService.IsElevated())
                    throw new InvalidOperationException("管理员重启未取得管理员权限");
                _singleInstanceMutex = new Mutex(false, SingleInstanceMutexName);
                _ownsSingleInstance = InstanceLock.Acquire(_singleInstanceMutex, options.Handoff);
                if (!_ownsSingleInstance)
                {
                    if (options.Handoff.HasValue)
                        throw new TimeoutException("等待旧实例退出超时");
                    BringExistingWindowToFront();
                    Shutdown(options.Automation ? 1 : 0);
                    return;
                }
            }
            base.OnStartup(e);
            var win = new MainWindow(options);
            MainWindow = win;
            SessionEnding += (_, args) => { if (win.IsBusy) args.Cancel = true; };
            win.Show();
        }
        catch (Exception ex)
        {
            AuditLogService.WriteCrash("Startup", ex);
            if (!_isOffscreen)
                System.Windows.MessageBox.Show($"无法启动 OpenUninstall：{ex.Message}", "OpenUninstall",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsSingleInstance && _singleInstanceMutex != null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); }
            catch (ApplicationException ex) { AuditLogService.WriteCrash("ReleaseInstance", ex); }
        }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
        base.OnExit(e);
    }

    private static void BringExistingWindowToFront()
    {
        try
        {
            using var current = Process.GetCurrentProcess();
            foreach (var candidate in Process.GetProcessesByName(current.ProcessName))
            {
                using (candidate)
                {
                    if (candidate.Id == current.Id || candidate.SessionId != current.SessionId ||
                        candidate.MainWindowTitle != "OpenUninstall") continue;
                    var hwnd = candidate.MainWindowHandle;
                    if (hwnd == IntPtr.Zero) continue;
                    if (IsIconic(hwnd)) ShowWindowAsync(hwnd, SW_RESTORE);
                    SetForegroundWindow(hwnd);
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            AuditLogService.WriteCrash("ActivateInstance", ex);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        if (MainWindow is MainWindow window)
            window.Fail("DispatcherUnhandledException", e.Exception);
        else
        {
            AuditLogService.WriteCrash("DispatcherUnhandledException", e.Exception);
            Shutdown(1);
        }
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

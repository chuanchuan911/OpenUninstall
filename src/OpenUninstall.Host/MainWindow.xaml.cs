using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using OpenUninstall.Core;

namespace OpenUninstall.Host;

public partial class MainWindow : Window
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private readonly BcuEngineService _engine;
    private readonly StartupOptions _options;
    private readonly HostPolicy _policy;
    private readonly HostLifetime _lifetime = new();
    private readonly DispatcherTimer _startupTimer = new() { Interval = TimeSpan.FromSeconds(60) };
    private readonly SemaphoreSlim _iconWorkers = new(4);
    private readonly TaskCompletionSource<bool> _pageReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ulong? _entryNavigation;
    private bool _closed;
    private bool _shutdownQueued;
    private const string BusyMessage = "任务正在进行中，请等待卸载、清理、还原或管理员重启完成。";

    internal bool IsBusy => _lifetime.Busy(_engine.IsMutationInProgress);

    internal MainWindow(StartupOptions options)
    {
        _options = options;
#if DEBUG
        const bool debug = true;
#else
        const bool debug = false;
#endif
        _policy = new HostPolicy(options, Environment.GetEnvironmentVariable("OU_DEV_URL"), debug,
            BcuEngineService.IsElevated());
        InitializeComponent();
        ApplyInitialBounds();
        if (options.Offscreen)
        {
            Title = "OpenUninstall (offscreen)";
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = SystemParameters.VirtualScreenLeft - Width - 100;
            Top = SystemParameters.VirtualScreenTop;
            ShowActivated = false;
            ShowInTaskbar = false;
        }
        if (!LocalResourcePath.TryValidate(CorePaths.BaseDataDir, out _, allowMissing: true))
            throw new IOException("无效的本地数据目录");
        _engine = new BcuEngineService();
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        StateChanged += OnWindowStateChanged;
        Closing += OnWindowClosing;
        Closed += (_, _) =>
        {
            _closed = true;
            _pageReady.TrySetResult(false);
            _startupTimer.Stop();
            WebView.Dispose();
        };
        _startupTimer.Tick += (_, _) => Fail("WebView2Timeout", new TimeoutException("WebView2 初始化或截图超时"));
    }

    private void ApplyInitialBounds()
    {
        var work = SystemParameters.WorkArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        var bounds = _options.InitialBounds(work.Width, work.Height, dpi.DpiScaleX, dpi.DpiScaleY);
        MinWidth = bounds.MinWidth;
        MinHeight = bounds.MinHeight;
        Width = bounds.Width;
        Height = bounds.Height;
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_lifetime.TryClose(_engine.IsMutationInProgress)) return;
        e.Cancel = true;
        if (!_options.Automation && !_lifetime.Failed)
            System.Windows.MessageBox.Show(this, BusyMessage, "OpenUninstall 任务保护",
                MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    internal void Fail(string source, Exception error)
    {
        AuditLogService.WriteCrash(source, error);
        if (_closed || _lifetime.Failed) return;
        _lifetime.Fail();
        _pageReady.TrySetResult(false);
        _startupTimer.Stop();
        if (!_options.Automation)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!_closed)
                    System.Windows.MessageBox.Show(this, $"运行失败：{error.Message}\n程序将在当前写入任务结束后退出。",
                        "OpenUninstall", MessageBoxButton.OK, MessageBoxImage.Error);
            });
        }
        QueueShutdownIfReady();
    }

    // 在 WebView2 回调返回后再销毁控件。异常也必须等到写入完成，不能绕过 Closing。
    private void QueueShutdownIfReady()
    {
        if (_closed || _shutdownQueued || (!_lifetime.Failed && !_lifetime.Closing) ||
            !_lifetime.TryClose(_engine.IsMutationInProgress)) return;
        _shutdownQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (_closed) return;
            if (_lifetime.Failed) System.Windows.Application.Current.Shutdown(1);
            else Close();
        });
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        if (_options.Offscreen)
        {
            // Re-evaluate after creating the HWND on the selected monitor.
            ApplyInitialBounds();
            Left = SystemParameters.VirtualScreenLeft - Width - 100;
        }
        var isLight = _options.Theme.Equals("paper", StringComparison.OrdinalIgnoreCase) ||
                      _options.Theme.Equals("light", StringComparison.OrdinalIgnoreCase);
        ApplyNativeFrame(isDark: !isLight);
    }

    private void ApplyNativeFrame(bool isDark, string? bgHex = null)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            var darkVal = isDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkVal, sizeof(int));
            var corner = 2;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        }

        var hex = bgHex ?? (isDark ? "#0A0A0B" : "#FAF9F7");
        if (hex.Length != 7 || hex[0] != '#' || !hex.Skip(1).All(char.IsAsciiHexDigit))
            throw new ArgumentException("无效的主题颜色");
        var color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        Background = brush;
        RootGrid.Background = brush;
        WebView.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, color.R, color.G, color.B);
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        RootGrid.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
        PushEvent("windowState", new { maximized = WindowState == WindowState.Maximized });
    }

    private async Task WarmupAsync()
    {
        try { await _engine.ListAppsAsync(forceRefresh: false, includeSystem: false, scanDrives: false); }
        catch (Exception ex) { AuditLogService.WriteCrash("ListAppsWarmup", ex); }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        _startupTimer.Start();
        try
        {
            var wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
            if (!_policy.Development && (!LocalResourcePath.TryValidate(Path.Combine(wwwroot, "index.html"), out var index) ||
                !File.Exists(index)))
                throw new FileNotFoundException("缺少有效的本地界面文件 wwwroot\\index.html，请重新构建或解压完整程序包");

            var profile = _policy.Development ? "webview2-dev" : _options.Automation ? "webview2-preview" :
                BcuEngineService.IsElevated() ? "webview2-admin" : "webview2";
            var userDataDir = Path.Combine(CorePaths.BaseDataDir, profile);
            if (!LocalResourcePath.TryValidate(userDataDir, out _, allowMissing: true))
                throw new IOException("无效的 WebView2 用户数据目录");
            Directory.CreateDirectory(userDataDir);
            _ = WarmupAsync();
            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
            if (!_lifetime.Accepting) return;
            await WebView.EnsureCoreWebView2Async(env);
            if (!_lifetime.Accepting) return;

            var core = WebView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = _policy.Development;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.Settings.IsBuiltInErrorPageEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.IsSwipeNavigationEnabled = false;
            core.NewWindowRequested += (_, args) => args.Handled = true;
            core.FrameNavigationStarting += (_, args) => args.Cancel = true;
            core.PermissionRequested += (_, args) =>
            {
                args.State = CoreWebView2PermissionState.Deny;
                args.SavesInProfile = false;
            };
            core.DownloadStarting += (_, args) => { args.Cancel = true; args.Handled = true; };
            core.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
            core.BasicAuthenticationRequested += (_, args) => args.Cancel = true;
            core.NavigationStarting += (_, args) =>
            {
                if (_entryNavigation.HasValue || args.IsRedirected || !_policy.IsEntry(args.Uri))
                    args.Cancel = true;
                else
                    _entryNavigation = args.NavigationId;
            };
            core.ProcessFailed += (_, args) =>
            {
                var failure = new InvalidOperationException($"WebView2 进程异常 ({args.ProcessFailedKind})");
                if (args.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited
                    or CoreWebView2ProcessFailedKind.RenderProcessExited)
                    Fail("WebView2Process", failure);
                else
                    AuditLogService.WriteCrash("WebView2Process", failure);
            };
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += OnWebResourceRequested;
            core.WebMessageReceived += OnWebMessageReceived;
            if (!_policy.Development)
                core.SetVirtualHostNameToFolderMapping("app.local", wwwroot, CoreWebView2HostResourceAccessKind.Deny);

            core.NavigationCompleted += OnNavigationCompleted;
            core.Navigate(_policy.EntryUrl);
        }
        catch (Exception ex)
        {
            if (!_closed) Fail("WebView2Init", ex);
        }
    }

    private async void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_closed || _entryNavigation != e.NavigationId) return;
        try
        {
            var core = WebView.CoreWebView2;
            if (_options.Offscreen)
                WebView.ZoomFactor = _options.PreviewZoom / 100.0;
            else if (MinWidth < 980)
                WebView.ZoomFactor = Math.Max(0.25, MinWidth / 980);
            core.NavigationCompleted -= OnNavigationCompleted;
            if (!_policy.NavigationSucceeded(e.IsSuccess, e.HttpStatusCode, core.Source))
                throw new IOException($"本地界面加载失败 ({e.WebErrorStatus}, HTTP {e.HttpStatusCode})");

            // 入口 HTML 成功不代表脚本已启动。等待前端完成首次状态请求，缺失脚本等由启动计时器兜底。
            if (!await _pageReady.Task || !_lifetime.Accepting) return;
            if (_options.Automation)
            {
                await Task.Delay(_options.DelayMs);
                if (_closed || !_lifetime.Accepting) return;
                if (_options.Screenshot is { } target)
                {
                    using var stream = new MemoryStream();
                    await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
                    if (_closed || !_lifetime.Accepting) return;
                    StartupOptions.SaveScreenshot(target, stream);
                }
                _lifetime.TryClose(_engine.IsMutationInProgress);
                QueueShutdownIfReady();
            }
            _startupTimer.Stop();
        }
        catch (Exception ex)
        {
            if (!_closed) Fail("WebView2Navigation", ex);
        }
    }

    private async void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        CoreWebView2Deferral? deferral = null;
        try
        {
            var url = e.Request.Uri;
            var method = e.Request.Method;
            if (method == "GET" && _policy.AllowsResource(url)) return;
            var env = WebView.CoreWebView2.Environment;
            if (!_policy.IsEntry(WebView.CoreWebView2.Source) ||
                !HostPolicy.TryGetIconId(method, url, out var id))
            {
                e.Response = env.CreateWebResourceResponse(Stream.Null, 403, "Forbidden", "Cache-Control: no-store");
                return;
            }

            deferral = e.GetDeferral();
            byte[]? png;
            await _iconWorkers.WaitAsync();
            try
            {
                if (_closed) return;
                png = await Task.Run(() => _engine.GetAppRealIconPng(id));
            }
            finally { _iconWorkers.Release(); }
            if (_closed) return;
            e.Response = png is { Length: > 0 }
                ? env.CreateWebResourceResponse(new MemoryStream(png, writable: false), 200, "OK",
                    "Content-Type: image/png\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store")
                : env.CreateWebResourceResponse(Stream.Null, 404, "Not Found", "Cache-Control: no-store");
        }
        catch (Exception ex)
        {
            if (_closed) return;
            AuditLogService.WriteCrash("WebResource", ex);
            try
            {
                e.Response = WebView.CoreWebView2.Environment.CreateWebResourceResponse(Stream.Null, 500,
                    "Internal Server Error", "Cache-Control: no-store");
            }
            catch (Exception error) { Fail("WebResourceResponse", error); }
        }
        finally
        {
            try { deferral?.Complete(); }
            catch (Exception ex) { if (!_closed) Fail("WebResourceDeferral", ex); }
        }
    }
}

using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Web;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using OpenUninstall.Core;

namespace OpenUninstall.Host;

public partial class MainWindow : Window
{
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int HTCAPTION = 0x0002;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr ILCreateFromPathW(string pszPath);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHOpenFolderAndSelectItems(IntPtr pidlFolder, uint cidl, IntPtr apidl, uint dwFlags);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern void ILFree(IntPtr pidl);

    private readonly BcuEngineService _engine = new();
    private readonly string[] _startupArgs;
    private readonly JsonSerializerOptions _jsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private bool _isOffscreen;
    private string? _autoShotPath;
    private int _autoShotDelayMs = 2600;
    private string _initialTheme = "";
    private string _initialView = "";
    private string _initialQuery = "";
    private string _initialSelect = "";

    public MainWindow(string[] args)
    {
        _startupArgs = args;
        InitializeComponent();
        ParseArgs(args);
        // 窗口启动即并行预热已装程序列表，与 WebView2 初始化完全重叠，显著缩短首屏呈现耗时
        _ = _engine.ListAppsAsync(forceRefresh: false, includeSystem: false, scanDrives: false);
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        StateChanged += OnWindowStateChanged;
        Closing += OnWindowClosing;
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_isOffscreen || !_engine.IsMutationInProgress)
            return;

        var res = System.Windows.MessageBox.Show(
            "当前有卸载、残留清理或还原任务正在执行中。\n强行退出可能导致文件或回滚清单（manifest.json）处于未完成状态。\n\n确定仍要立即关闭 OpenUninstall 吗？",
            "OpenUninstall 任务保护",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (res != MessageBoxResult.Yes)
            e.Cancel = true;
    }

    private void ParseArgs(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i].ToLowerInvariant();
            if (a == "--offscreen")
            {
                _isOffscreen = true;
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = -3200;
                Top = 80;
                ShowActivated = false;
            }
            else if (a == "--theme" && i + 1 < args.Length)
            {
                _initialTheme = args[++i];
            }
            else if (a == "--view" && i + 1 < args.Length)
            {
                _initialView = args[++i];
            }
            else if (a == "--query" && i + 1 < args.Length)
            {
                _initialQuery = args[++i];
            }
            else if (a == "--select" && i + 1 < args.Length)
            {
                _initialSelect = args[++i];
            }
            else if (a == "--screenshot" && i + 1 < args.Length)
            {
                _autoShotPath = args[++i];
            }
            else if (a == "--delay" && i + 1 < args.Length && int.TryParse(args[++i], out var d))
            {
                _autoShotDelayMs = Math.Clamp(d, 500, 15000);
            }
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var isLight = _initialTheme.Equals("paper", StringComparison.OrdinalIgnoreCase) ||
                      _initialTheme.Equals("light", StringComparison.OrdinalIgnoreCase);
        ApplyNativeFrame(isDark: !isLight);
    }

    private void ApplyNativeFrame(bool isDark, string? bgHex = null)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            var darkVal = isDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkVal, sizeof(int));
            var corner = 2; // DWMWCP_ROUND (Windows 11 圆角)
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        }

        var hex = bgHex ?? (isDark ? "#0A0A0B" : "#FAF9F7");
        try
        {
            var color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
            var brush = new SolidColorBrush(color);
            Background = brush;
            RootGrid.Background = brush;
            WebView.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, color.R, color.G, color.B);
        }
        catch { }
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        // 最大化时补偿 Win32 无边框窗口溢出边缘
        RootGrid.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
        PushEvent("windowState", new { maximized = WindowState == WindowState.Maximized });
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var userDataDir = Path.Combine(CorePaths.BaseDataDir, "webview2");
            Directory.CreateDirectory(userDataDir);
            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
            await WebView.EnsureCoreWebView2Async(env);

            var core = WebView.CoreWebView2;
            var devUriAllowed = TryGetAllowedDevUri(out var allowedDevUri);
            core.Settings.AreDefaultContextMenusEnabled = false;
#if DEBUG
            core.Settings.AreDevToolsEnabled = true;
#else
            core.Settings.AreDevToolsEnabled = devUriAllowed;
#endif
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;

            // 防止拖拽外部文件、弹窗、iframe 或意外链接导航离开本地应用沙箱
            core.NewWindowRequested += (_, nwArgs) => nwArgs.Handled = true;
            core.NavigationStarting += (_, navArgs) =>
            {
                if (!IsAllowedOrigin(navArgs.Uri))
                    navArgs.Cancel = true;
            };
            core.FrameNavigationStarting += (_, navArgs) =>
            {
                if (!IsAllowedOrigin(navArgs.Uri))
                    navArgs.Cancel = true;
            };

            // 注册独立图标主机拦截器（不绑定磁盘目录，确保 WebResourceRequested 100% 接管）：https://icons.openuninstall.local/icon?id=...
            core.AddWebResourceRequestedFilter("https://icons.openuninstall.local/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnWebResourceRequested;
            core.WebMessageReceived += OnWebMessageReceived;

            var wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
            if (!Directory.Exists(wwwroot))
            {
                // 开发模式回退到仓库 web/dist
                var devDist = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "web", "dist"));
                if (Directory.Exists(devDist)) wwwroot = devDist;
            }

            if (Directory.Exists(wwwroot))
            {
                core.SetVirtualHostNameToFolderMapping(
                    "app.local", wwwroot, CoreWebView2HostResourceAccessKind.Allow);
            }

            var baseUrl = devUriAllowed && allowedDevUri != null
                ? allowedDevUri.ToString().TrimEnd('/')
                : "https://app.local";

            var qs = new List<string>();
            if (!string.IsNullOrWhiteSpace(_initialTheme)) qs.Add("theme=" + Uri.EscapeDataString(_initialTheme));
            if (!string.IsNullOrWhiteSpace(_initialView)) qs.Add("view=" + Uri.EscapeDataString(_initialView));
            if (!string.IsNullOrWhiteSpace(_initialQuery)) qs.Add("query=" + Uri.EscapeDataString(_initialQuery));
            if (!string.IsNullOrWhiteSpace(_initialSelect)) qs.Add("select=" + Uri.EscapeDataString(_initialSelect));
            var url = qs.Count > 0 ? $"{baseUrl}/index.html?{string.Join("&", qs)}" : $"{baseUrl}/index.html";

            core.NavigationCompleted += OnNavigationCompleted;
            core.Navigate(url);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"初始化 WebView2 失败：{ex.Message}", "OpenUninstall", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_autoShotPath))
            return;

        var target = _autoShotPath;
        _autoShotPath = null; // 仅截一次
        await Task.Delay(_autoShotDelayMs);
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(target));
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            using var fs = File.Create(target);
            await WebView.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
        }
        catch (Exception ex)
        {
            File.WriteAllText(target + ".err.txt", ex.ToString());
        }
        finally
        {
            Dispatcher.Invoke(Close);
        }
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        try
        {
            var uri = new Uri(e.Request.Uri);
            var query = HttpUtility.ParseQueryString(uri.Query);
            var id = query["id"] ?? "";
            var pngBytes = _engine.GetAppRealIconPng(id);
            if (pngBytes == null || pngBytes.Length == 0)
            {
                e.Response = WebView.CoreWebView2.Environment.CreateWebResourceResponse(
                    Stream.Null, 404, "Not Found", "Access-Control-Allow-Origin: *");
                return;
            }
            var ms = new MemoryStream(pngBytes);
            e.Response = WebView.CoreWebView2.Environment.CreateWebResourceResponse(
                ms, 200, "OK", "Content-Type: image/png\r\nAccess-Control-Allow-Origin: *\r\nCache-Control: public, max-age=3600");
        }
        catch
        {
            e.Response = WebView.CoreWebView2.Environment.CreateWebResourceResponse(
                Stream.Null, 404, "Not Found", "");
        }
    }

    private void PushEvent(string eventName, object payload)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (WebView.CoreWebView2 == null) return;
            var json = JsonSerializer.Serialize(new { type = "event", @event = eventName, data = payload }, _jsonOpts);
            WebView.CoreWebView2.PostWebMessageAsJson(json);
        });
    }

    private void SendResponse(string id, bool ok, object? data = null, string? error = null)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (WebView.CoreWebView2 == null) return;
            var json = JsonSerializer.Serialize(new { type = "response", id, ok, data, error }, _jsonOpts);
            WebView.CoreWebView2.PostWebMessageAsJson(json);
        });
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!IsAllowedOrigin(e.Source))
            return;

        string reqId = "";
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            reqId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            var method = root.TryGetProperty("method", out var mEl) ? mEl.GetString() ?? "" : "";
            var hasParams = root.TryGetProperty("params", out var pEl);

            switch (method)
            {
                case "window.minimize":
                    WindowState = WindowState.Minimized;
                    SendResponse(reqId, true);
                    break;

                case "window.toggleMaximize":
                    WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                    SendResponse(reqId, true, new { maximized = WindowState == WindowState.Maximized });
                    break;

                case "window.close":
                    SendResponse(reqId, true);
                    Close();
                    break;

                case "window.startDrag":
                    ReleaseCapture();
                    SendMessage(new WindowInteropHelper(this).Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
                    SendResponse(reqId, true);
                    break;

                case "system.status":
                    SendResponse(reqId, true, _engine.GetSystemStatus());
                    break;

                case "system.setThemeMode":
                {
                    var isDark = hasParams && pEl.TryGetProperty("isDark", out var dEl) ? dEl.GetBoolean() : true;
                    var bgHex = hasParams && pEl.TryGetProperty("bgHex", out var bEl) ? bEl.GetString() : null;
                    ApplyNativeFrame(isDark, bgHex);
                    SendResponse(reqId, true);
                    break;
                }

                case "system.revealPath":
                {
                    var path = hasParams && pEl.TryGetProperty("path", out var pathEl) ? pathEl.GetString() ?? "" : "";
                    var ok = RevealPath(path);
                    SendResponse(reqId, ok, null, ok ? null : "路径不存在或无法打开");
                    break;
                }

                case "system.openFolder":
                {
                    var path = hasParams && pEl.TryGetProperty("path", out var pathEl) ? pathEl.GetString() ?? "" : "";
                    var ok = OpenFolderSafe(path);
                    SendResponse(reqId, ok, null, ok ? null : "无效或不允许创建的目录");
                    break;
                }

                case "system.copyText":
                {
                    var text = hasParams && pEl.TryGetProperty("text", out var tEl) ? tEl.GetString() ?? "" : "";
                    System.Windows.Clipboard.SetText(text);
                    SendResponse(reqId, true);
                    break;
                }

                case "system.relaunchAdmin":
                {
                    var exePath = Environment.ProcessPath;
                    if (!string.IsNullOrWhiteSpace(exePath))
                    {
                        try
                        {
                            Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = true, Verb = "runas" });
                            SendResponse(reqId, true);
                            Close();
                        }
                        catch (System.ComponentModel.Win32Exception wex) when (wex.NativeErrorCode == 1223)
                        {
                            SendResponse(reqId, false, null, "已取消管理员提权");
                        }
                    }
                    else SendResponse(reqId, false, null, "无法定位主程序路径");
                    break;
                }

                case "apps.list":
                {
                    var forceRefresh = hasParams && pEl.TryGetProperty("forceRefresh", out var fr) && fr.GetBoolean();
                    var includeSystem = hasParams && pEl.TryGetProperty("includeSystem", out var inc) && inc.GetBoolean();
                    var scanDrives = hasParams && pEl.TryGetProperty("scanDrives", out var sd) && sd.GetBoolean();
                    var apps = await _engine.ListAppsAsync(forceRefresh, includeSystem, scanDrives,
                        ev => PushEvent("progress", ev));
                    SendResponse(reqId, true, apps);
                    break;
                }

                case "apps.getCert":
                {
                    var appId = hasParams && pEl.TryGetProperty("appId", out var appIdEl) ? appIdEl.GetString() ?? "" : "";
                    var (pub, valid) = await Task.Run(() => _engine.GetAppCertificate(appId));
                    SendResponse(reqId, true, new { certPublisher = pub, certValid = valid });
                    break;
                }

                case "apps.uninstallBatch":
                {
                    var ids = hasParams && pEl.TryGetProperty("appIds", out var idsEl)
                        ? idsEl.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x != "").ToList()
                        : new List<string>();
                    var silent = !hasParams || !pEl.TryGetProperty("silent", out var silEl) || silEl.GetBoolean();
                    var autoJunk = !hasParams || !pEl.TryGetProperty("autoScanJunk", out var ajEl) || ajEl.GetBoolean();
                    var allowCritical = hasParams && pEl.TryGetProperty("allowCritical", out var acEl) && acEl.GetBoolean();
                    var res = await _engine.UninstallBatchAsync(ids, silent, autoJunk, allowReal: true,
                        ev => PushEvent("progress", ev), allowCritical: allowCritical);
                    SendResponse(reqId, true, res);
                    break;
                }

                case "apps.cancelUninstall":
                {
                    _engine.CancelActiveUninstallWait();
                    SendResponse(reqId, true);
                    break;
                }

                case "junk.scanByApps":
                {
                    var ids = hasParams && pEl.TryGetProperty("appIds", out var idsEl)
                        ? idsEl.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x != "").ToList()
                        : new List<string>();
                    var junk = await _engine.ScanJunkByAppIdsAsync(ids, ev => PushEvent("progress", ev));
                    SendResponse(reqId, true, junk);
                    break;
                }

                case "junk.scanByName":
                {
                    var name = hasParams && pEl.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    var pub = hasParams && pEl.TryGetProperty("publisher", out var pubEl) ? pubEl.GetString() ?? "" : "";
                    var loc = hasParams && pEl.TryGetProperty("installLocation", out var locEl) ? locEl.GetString() ?? "" : "";
                    var junk = await _engine.ScanJunkByNameAsync(name, pub, loc, ev => PushEvent("progress", ev));
                    SendResponse(reqId, true, junk);
                    break;
                }

                case "junk.clean":
                {
                    var ids = hasParams && pEl.TryGetProperty("junkIds", out var idsEl)
                        ? idsEl.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x != "").ToList()
                        : new List<string>();
                    var targetName = hasParams && pEl.TryGetProperty("targetName", out var tnEl) ? tnEl.GetString() ?? "" : "";
                    var res = await _engine.CleanJunkAsync(ids, targetName, allowReal: true,
                        ev => PushEvent("progress", ev));
                    SendResponse(reqId, true, res);
                    break;
                }

                case "recovery.list":
                {
                    var items = await Task.Run(RollbackTrashService.ListAllRecoveryItems);
                    SendResponse(reqId, true, items);
                    break;
                }

                case "recovery.restore":
                {
                    var filePath = hasParams && pEl.TryGetProperty("filePath", out var fpEl) ? fpEl.GetString() ?? "" : "";
                    var kind = hasParams && pEl.TryGetProperty("kind", out var kEl) ? kEl.GetString() ?? "" : "";
                    var apply = hasParams && pEl.TryGetProperty("apply", out var apEl) && apEl.GetBoolean();
                    var res = await _engine.RestoreRecoveryAsync(filePath, kind, apply, allowReal: true);
                    SendResponse(reqId, true, res);
                    break;
                }

                default:
                    SendResponse(reqId, false, null, $"未知方法: {method}");
                    break;
            }
        }
        catch (Exception ex)
        {
            SendResponse(reqId, false, null, ex.Message);
        }
    }

    private static bool TryGetAllowedDevUri(out Uri? devUri)
    {
        devUri = null;
        var dev = Environment.GetEnvironmentVariable("OU_DEV_URL");
        if (string.IsNullOrWhiteSpace(dev) || !Uri.TryCreate(dev, UriKind.Absolute, out var parsed))
            return false;

        if (!parsed.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
            !parsed.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            return false;

        // Release 构建严格限制 OU_DEV_URL 仅允许本机回环地址，防止外部网页劫持 WebView2 特权消息桥
#if !DEBUG
        if (!parsed.IsLoopback)
            return false;
#endif
        devUri = parsed;
        return true;
    }

    private static bool IsAllowedOrigin(string? rawUri)
    {
        if (string.IsNullOrWhiteSpace(rawUri) || !Uri.TryCreate(rawUri, UriKind.Absolute, out var uri))
            return false;

        if (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) &&
            uri.Host.Equals("app.local", StringComparison.OrdinalIgnoreCase) &&
            uri.IsDefaultPort)
            return true;

        if (TryGetAllowedDevUri(out var devUri) && devUri != null)
        {
            return uri.Scheme.Equals(devUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
                   uri.Host.Equals(devUri.Host, StringComparison.OrdinalIgnoreCase) &&
                   uri.Port == devUri.Port;
        }

        return false;
    }

    private static bool OpenFolderSafe(string rawPath)
    {
        var p = SafetyGate.CanonicalizePath(rawPath);
        if (string.IsNullOrEmpty(p) || p.StartsWith(@"\\", StringComparison.Ordinal))
            return false;

        // 仅允许自动创建 OpenUninstall 自身数据目录，严禁通过 WebView 消息在任意磁盘位置创建目录
        var allowedAutoCreate = new[]
        {
            SafetyGate.CanonicalizePath(CorePaths.TrashRootDir),
            SafetyGate.CanonicalizePath(CorePaths.BackupRootDir),
            SafetyGate.CanonicalizePath(CorePaths.LogsDir),
            SafetyGate.SandboxDir
        };

        if (!Directory.Exists(p))
        {
            if (allowedAutoCreate.Any(a => !string.IsNullOrEmpty(a) && a.Equals(p, StringComparison.OrdinalIgnoreCase)))
                Directory.CreateDirectory(p);
            else
                return false;
        }

        var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
        psi.ArgumentList.Add(p);
        using var proc = Process.Start(psi);
        return proc != null;
    }

    private static bool TrySelectFileInExplorer(string filePath)
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            return false;

        var pidl = IntPtr.Zero;
        try
        {
            pidl = ILCreateFromPathW(filePath);
            if (pidl == IntPtr.Zero)
                return false;

            // Vista+ 官方约定：cidl == 0 且 apidl == NULL 时，SHOpenFolderAndSelectItems 自动打开父目录并选中该 PIDL 项，
            // 完全绕过 explorer.exe /select, 按逗号切分参数的限制（支持逗号、空格与 Unicode 路径）
            var hr = SHOpenFolderAndSelectItems(pidl, 0, IntPtr.Zero, 0);
            return hr >= 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (pidl != IntPtr.Zero)
                ILFree(pidl);
        }
    }

    private static bool RevealPath(string rawPath)
    {
        var p = SafetyGate.CanonicalizePath(rawPath);
        if (string.IsNullOrEmpty(p) || p.StartsWith(@"\\", StringComparison.Ordinal))
            return false;

        if (File.Exists(p))
        {
            if (TrySelectFileInExplorer(p))
                return true;

            var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            // 必须拆分两个参数：若把 "/select," + p 合并在一个含空格 ArgumentList 项中，.NET 会将整体加引号导致 explorer /select 失效
            psi.ArgumentList.Add("/select,");
            psi.ArgumentList.Add(p);
            using var proc = Process.Start(psi);
            return proc != null;
        }
        if (Directory.Exists(p))
        {
            var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            psi.ArgumentList.Add(p);
            using var proc = Process.Start(psi);
            return proc != null;
        }
        return false;
    }
}

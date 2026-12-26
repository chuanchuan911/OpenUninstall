using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using OpenUninstall.Core;

namespace OpenUninstall.Host;

public partial class MainWindow
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly HashSet<string> _pendingRequests = new(StringComparer.Ordinal);
    private HashSet<(string Kind, string FilePath)> _recoveryItems = new();
    private readonly RecoveryGate _recoveryGate = new();

    private void PushEvent(string eventName, object payload)
    {
        if (Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_closed || !_lifetime.Accepting) return;
            try { Post(new { type = "event", @event = eventName, data = payload }); }
            catch (Exception ex) { Fail("WebView2Event", ex); }
        });
    }

    private void Post(object message)
    {
        // RPC 续体在 UI 线程；直接投递，避免第二次排队时页面已切换或窗口被销毁。
        var core = WebView.CoreWebView2;
        if (!_closed && core != null && _policy.IsEntry(core.Source))
            core.PostWebMessageAsJson(JsonSerializer.Serialize(message, JsonOptions));
    }

    // Capture only after all three normal startup responses have reached the
    // WebView. A fixed delay after the first status message can capture a spinner.
    private readonly HashSet<string> _previewPending = ["system.status", "apps.list", "recovery.list"];

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string? id = null;
        var writing = false;
        try
        {
            if (_closed || !_policy.IsEntry(e.Source) || !_policy.IsEntry(WebView.CoreWebView2.Source)) return;
            var json = e.WebMessageAsJson;
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            var root = doc.RootElement;
            var requestId = HostPolicy.RequiredString(root, "id", 128);
            // 同一请求尚未完成时不得重复执行，也不能抢先用错误响应结算原请求。
            if (!_pendingRequests.Add(requestId)) return;
            id = requestId;
            HostPolicy.RequireObject(root);
            var method = HostPolicy.RequiredString(root, "method", 64);
            if (!root.TryGetProperty("params", out var parameters))
                throw new ArgumentException("缺少请求参数");
            HostPolicy.RequireObject(parameters);
            if (!_lifetime.Accepting) throw new InvalidOperationException(BusyMessage);
            if (!_policy.AllowsMethod(method))
                throw new InvalidOperationException("调试或自动化模式不允许此操作");
            if (HostPolicy.IsWrite(method))
            {
                writing = _lifetime.TryBeginWrite(_engine.IsMutationInProgress);
                if (!writing) throw new InvalidOperationException(BusyMessage);
            }

            var data = await DispatchAsync(method, parameters);
            if (!_closed && !_lifetime.Failed)
            {
                Post(new { type = "response", id, ok = true, data });
                if (_options.Automation)
                {
                    if (_previewPending.Remove(method) && _previewPending.Count == 0)
                        _pageReady.TrySetResult(true);
                }
                else if (method == "system.status") _pageReady.TrySetResult(true);
            }
        }
        catch (Exception ex)
        {
            if (ex is not (ArgumentException or InvalidOperationException or JsonException))
                AuditLogService.WriteCrash("WebView2Rpc", ex);
            if (id == null || _closed || _lifetime.Failed) return;
            try { Post(new { type = "response", id, ok = false, error = ex.Message }); }
            catch (Exception error) { Fail("WebView2Response", error); }
        }
        finally
        {
            if (id != null) _pendingRequests.Remove(id);
            if (writing) _lifetime.EndWrite();
            QueueShutdownIfReady();
        }
    }

    private async Task<object?> DispatchAsync(string method, JsonElement p)
    {
        bool Flag(string key, bool fallback = false) => p.TryGetProperty(key, out _) ? HostPolicy.RequiredBoolean(p, key) : fallback;
        string Text(string key) => p.TryGetProperty(key, out var v) ? v.GetString() ?? "" : "";
        void Progress(ProgressEventDto ev) => PushEvent("progress", ev);
        switch (method)
        {
            case "window.minimize":
                WindowState = WindowState.Minimized;
                return null;
            case "window.toggleMaximize":
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                return new { maximized = WindowState == WindowState.Maximized };
            case "window.close":
                if (!_lifetime.TryClose(_engine.IsMutationInProgress)) throw new InvalidOperationException(BusyMessage);
                return null;
            case "window.startDrag":
                await Dispatcher.Yield();
                if (_lifetime.Accepting)
                {
                    ReleaseCapture();
                    SendMessage(new WindowInteropHelper(this).Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
                }
                return null;
            case "system.status":
                return _engine.GetSystemStatus();
            case "system.setThemeMode":
                ApplyNativeFrame(Flag("isDark", true), p.TryGetProperty("bgHex", out var color) ? color.GetString() : null);
                return null;
            case "system.revealPath":
            case "system.openFolder":
                if (!OpenLocalPath(HostPolicy.RequiredString(p, "path", 32767), method == "system.openFolder"))
                    throw new ArgumentException("路径不存在或不允许打开");
                return null;
            case "system.copyText":
                System.Windows.Clipboard.SetText(Text("text"));
                return null;
            case "system.relaunchAdmin":
                await RestartElevatedAsync();
                return null;
            case "apps.list":
                return await _engine.ListAppsAsync(Flag("forceRefresh"), Flag("includeSystem"), Flag("scanDrives"), Progress);
            case "apps.getCert":
            {
                var appId = HostPolicy.RequiredString(p, "appId");
                var (pub, valid) = await Task.Run(() => _engine.GetAppCertificate(appId));
                return new { certPublisher = pub, certValid = valid };
            }
            case "apps.uninstallBatch":
            {
                var ids = HostPolicy.ReadIds(p, "appIds");
                var planTokens = HostPolicy.ReadPlanTokens(p, ids);
                var silent = HostPolicy.RequiredBoolean(p, "silent");
                var autoJunk = HostPolicy.RequiredBoolean(p, "autoScanJunk");
                var allowCritical = Flag("allowCritical");
                return await _engine.UninstallBatchAsync(ids, silent, autoJunk, allowReal: true,
                    Progress, allowCritical: allowCritical, planTokens: planTokens);
            }
            case "apps.cancelUninstall":
                _engine.CancelActiveUninstallWait();
                return null;
            case "junk.scanByApps":
                return await _engine.ScanJunkByAppIdsAsync(HostPolicy.ReadIds(p, "appIds"), Progress);
            case "junk.scanByName":
            {
                var location = Text("installLocation");
                if (location.Length > 0 && !LocalResourcePath.TryValidate(location, out location, allowMissing: true))
                    throw new ArgumentException("无效的本地安装目录");
                return await _engine.ScanJunkByNameAsync(HostPolicy.RequiredString(p, "name"), Text("publisher"),
                    location, Progress);
            }
            case "junk.clean":
                return await _engine.CleanJunkAsync(HostPolicy.ReadIds(p, "junkIds"), Text("targetName"),
                    allowReal: true, Progress);
            case "recovery.list":
            {
                var items = await Task.Run(RollbackTrashService.ListAllRecoveryItems);
                _recoveryGate.Reset();
                _recoveryItems = items.Select(item => (item.Kind, item.FilePath)).ToHashSet();
                return items;
            }
            case "recovery.restore":
            {
                var file = HostPolicy.RequiredString(p, "filePath", 32767);
                var kind = HostPolicy.RequiredString(p, "kind");
                var apply = HostPolicy.RequiredBoolean(p, "apply");
                if (!_recoveryItems.Contains((kind, file)))
                    throw new ArgumentException("请刷新恢复列表后重新选择备份");
                var path = HostPolicy.ValidateRecoveryPath(file, kind, CorePaths.TrashRootDir, CorePaths.BackupRootDir);
                return await _recoveryGate.RestoreAsync(kind, path, apply, execute =>
                {
                    if (_lifetime.Failed) throw new InvalidOperationException("宿主出现异常，已停止还原");
                    return _engine.RestoreRecoveryAsync(path, kind, execute, allowReal: true);
                });
            }
            default:
                throw new ArgumentException($"未知方法 {method}");
        }
    }

    private async Task RestartElevatedAsync()
    {
        if (BcuEngineService.IsElevated()) throw new InvalidOperationException("当前已具备管理员权限");
        if (!_lifetime.TryBeginRestart(_engine.IsMutationInProgress)) throw new InvalidOperationException(BusyMessage);
        var launched = false;
        try
        {
            await Dispatcher.Yield();
            if (_lifetime.Failed) throw new InvalidOperationException("当前窗口出现异常，无法重启");
            var exe = Environment.ProcessPath;
            if (!LocalResourcePath.TryValidate(exe, out var path) ||
                !string.Equals(Path.GetFileName(path), "OpenUninstall.exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("无法定位本地 OpenUninstall.exe");

            var nonce = Guid.NewGuid();
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, InstanceLock.ReadyName(nonce),
                out var created);
            if (!created) throw new InvalidOperationException("无法创建管理员重启事件");
            var start = new ProcessStartInfo(path)
            {
                UseShellExecute = true,
                WorkingDirectory = AppContext.BaseDirectory,
                Verb = "runas",
                ArgumentList = { "--handoff", nonce.ToString("N") }
            };
            using var child = Process.Start(start) ?? throw new InvalidOperationException("无法启动管理员实例");
            // UAC 取消、进程创建失败或握手超时，旧实例仍持有锁并继续可用。
            if (!await Task.Run(() => ready.WaitOne(TimeSpan.FromSeconds(15))) || child.HasExited)
                throw new InvalidOperationException("管理员实例未就绪，当前窗口将继续运行");
            launched = true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException("已取消管理员提权", ex);
        }
        finally { _lifetime.EndRestart(launched); }
    }

    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int HTCAPTION = 0x0002;

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr ILCreateFromPathW(string pszPath);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHOpenFolderAndSelectItems(IntPtr pidlFolder, uint cidl, IntPtr apidl, uint dwFlags);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern void ILFree(IntPtr pidl);

    private static bool OpenLocalPath(string raw, bool dataFolder)
    {
        if (!LocalResourcePath.TryValidate(raw, out var path, allowMissing: dataFolder)) return false;
        if (dataFolder)
        {
            var roots = new[] { CorePaths.TrashRootDir, CorePaths.BackupRootDir, CorePaths.LogsDir,
                Path.Combine(Path.GetTempPath(), SafetyGate.SandboxDirName) };
            if (!roots.Any(root => string.Equals(path, Path.TrimEndingDirectorySeparator(root),
                    StringComparison.OrdinalIgnoreCase))) return false;
            if (!Directory.Exists(path)) Directory.CreateDirectory(path);
            if (!LocalResourcePath.TryValidate(path, out _)) return false;
        }
        else if (File.Exists(path))
        {
            var pidl = ILCreateFromPathW(path);
            if (pidl == IntPtr.Zero) return false;
            // 直接选中 PIDL，避免 explorer.exe /select 对空格、逗号和 Unicode 的二次解析。
            try { return SHOpenFolderAndSelectItems(pidl, 0, IntPtr.Zero, 0) >= 0; }
            finally { ILFree(pidl); }
        }

        if (!Directory.Exists(path)) return false;
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        using var process = Process.Start(new ProcessStartInfo(explorer)
        {
            UseShellExecute = false,
            ArgumentList = { path }
        });
        return process != null;
    }
}

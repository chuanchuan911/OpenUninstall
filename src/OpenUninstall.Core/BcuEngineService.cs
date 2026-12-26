using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Klocman.Forms.Tools;
using Klocman.IO;
using Klocman.Tools;
using UninstallTools;
using UninstallTools.Factory;
using UninstallTools.Junk;
using UninstallTools.Junk.Confidence;
using UninstallTools.Junk.Containers;
using UninstallTools.Startup.Normal;
using UninstallTools.Startup.Service;
using UninstallTools.Uninstaller;

namespace OpenUninstall.Core;

/// <summary>
/// 融合 BCUninstaller (UninstallTools, Apache-2.0) 内核与 OpenUninstall 纵深安全/回滚引擎的核心编排服务。
/// </summary>
public sealed partial class BcuEngineService
{
    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _mutationLock = new(1, 1);
    private static readonly SemaphoreSlim _scanLock = new(1, 1);
    private static readonly SemaphoreSlim _junkScanLock = new(1, 1);
    private int _activeMutations;
    private readonly Dictionary<string, ApplicationUninstallerEntry> _appsById = new(StringComparer.Ordinal);

    public const string GlobalMutationMutexName = @"Global\OpenUninstall.GlobalMutationLock";
    internal const string SessionMutationMutexName = @"Local\OpenUninstall.GlobalMutationLock";
    public bool IsMutationInProgress => Volatile.Read(ref _activeMutations) > 0 || _mutationLock.CurrentCount == 0;

    public sealed class CrossProcessMutationGuard : IDisposable
    {
        private readonly Stack<Mutex> _owned = new();

        private CrossProcessMutationGuard() { }

        public static CrossProcessMutationGuard? TryAcquire(int timeoutMs = 0, string? mutexName = null)
        {
            // A legacy process can only see the session-local mutex. New processes
            // also serialize across interactive/RDP sessions, always in this order.
            string[] names = string.IsNullOrWhiteSpace(mutexName)
                ? [GlobalMutationMutexName, SessionMutationMutexName] : [mutexName];
            var guard = new CrossProcessMutationGuard();
            var start = Environment.TickCount64;
            var acquired = false;
            try
            {
                foreach (var name in names)
                {
                    var mutex = new Mutex(false, name);
                    var held = false;
                    try
                    {
                        var wait = timeoutMs < 0 ? timeoutMs :
                            (int)Math.Max(0, timeoutMs - (Environment.TickCount64 - start));
                        try { held = mutex.WaitOne(wait); }
                        catch (AbandonedMutexException) { held = true; }
                        if (!held) return null;
                        guard._owned.Push(mutex);
                    }
                    finally { if (!held) mutex.Dispose(); }
                }
                acquired = true;
                return guard;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
            {
                return null;
            }
            finally { if (!acquired) guard.Dispose(); }
        }

        // Windows mutex ownership is thread-affine. Mutation code acquires
        // and disposes synchronously on the same worker thread.
        public void Dispose()
        {
            while (_owned.TryPop(out var mutex))
            {
                try { mutex.ReleaseMutex(); }
                finally { mutex.Dispose(); }
            }
        }
    }

    public static CrossProcessMutationGuard? TryAcquireCrossProcessMutationLock(int timeoutMs = 0)
        => CrossProcessMutationGuard.TryAcquire(timeoutMs);
    private readonly Dictionary<string, IJunkResult> _junkById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JunkItemDto> _junkDtoById = new(StringComparer.Ordinal);
    private readonly IconCacheService _icons = new();
    private List<ApplicationUninstallerEntry> _allEntries = new();
    private bool? _lastScanDrives;
    private CancellationTokenSource? _activeUninstallCts;

    private static readonly Regex MsiInstallToUninstallRegex = new(@"(^|\s)[/-][Ii](\s*""?\s*\{)", RegexOptions.Compiled);
    private static readonly Regex MsiQuietFlagRegex = new(@"(^|\s)[/-](q[nbfr]?|quiet)(\s|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex InnoQuietFlagRegex = new(@"(^|\s)[/-](very)?silent(\s|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex NsisQuietFlagRegex = new(@"(^|\s)/S(\s|$)", RegexOptions.Compiled);
    private static readonly Regex SquirrelQuietFlagRegex = new(@"(^|\s)-s(\s|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DangerousShellDeleteRegex = new(@"(^|[\s""'&|(])(del|erase|rd|rmdir)([\s""'/&|]|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CmdInvokesPowerShellRegex = new(@"(^|[\s""'&|(])(?:[^\s""'&|(]*[\\/])?(powershell|pwsh)(\.exe)?([\s""']|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DangerousPowerShellDeleteRegex = new(@"(^|[\s""'&|;(\\])(remove-item|ri|rm|del|rd|rmdir|erase)([\s""';&|)-]|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PowerShellEncodedCommandRegex = new(@"(^|[\s""'])[/\-\u2013\u2014\u2015](e|ec|en[a-z]*)(?=[\s:""']|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DangerousPowerShellDotNetDeleteRegex = new(
        @"\[\s*(system\.)?io\.(directory|file)\s*\]\s*::\s*[""']?delete[""']?\b|\b(system\.)?io\.(directory|file)info\b[\s\S]{0,256}?\.\s*[""']?delete[""']?\s*\(",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SafeScoopArgsRegex = new(
        @"^(?:\s*(?:-(?:NoProfile|NoLogo|NonInteractive|File|f)|-(?:ExecutionPolicy|Exec|Ex|Ep|WindowStyle|w)[\s:]+[A-Za-z]+))*\s*(?:""(?<script>[A-Za-z]:[\\/][^""$%]*?[\\/]scoop\.ps1)""|'(?<script>[A-Za-z]:[\\/][^'$%]*?[\\/]scoop\.ps1)'|(?<script>[A-Za-z]:[\\/][^\s""'$%]*?[\\/]scoop\.ps1))\s+uninstall(?:\s+(?:-g|--global|-p|--purge))*\s+(?:""[A-Za-z0-9_][A-Za-z0-9._\-/@+]*""|'[A-Za-z0-9_][A-Za-z0-9._\-/@+]*'|[A-Za-z0-9_][A-Za-z0-9._\-/@+]*)(?:\s+(?:-g|--global|-p|--purge))*\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public IconCacheService Icons => _icons;

    public BcuEngineService() => PremadeDialogs.SuppressDialogs = true;

    // BCU options are process-wide. Set them only while holding the shared scan lock.
    private static void ConfigureInventory(bool scanDrives)
    {
        // 禁用 BCU 内置 WinForms 弹窗，所有异常交由现代前端或日志处理
        PremadeDialogs.SuppressDialogs = true;

        // 配置 BCU 全局扫描器：默认开启注册表/商店/Steam/Scoop/Chocolatey/Oculus，关闭系统补丁与慢速全盘遍历
        UninstallToolsGlobalConfig.ScanRegistry = true;
        UninstallToolsGlobalConfig.ScanStoreApps = true;
        UninstallToolsGlobalConfig.ScanSteam = true;
        UninstallToolsGlobalConfig.ScanScoop = true;
        UninstallToolsGlobalConfig.ScanChocolatey = true;
        UninstallToolsGlobalConfig.ScanOculus = true;
        UninstallToolsGlobalConfig.ScanPreDefined = false;
        UninstallToolsGlobalConfig.ScanWinFeatures = false;
        UninstallToolsGlobalConfig.ScanWinUpdates = false;
        UninstallToolsGlobalConfig.ScanDrives = scanDrives;
        UninstallToolsGlobalConfig.AutoDetectCustomProgramFiles = false;
        UninstallToolsGlobalConfig.FastStartupMode = true;

        var cacheDir = CorePaths.BaseDataDir;
        Directory.CreateDirectory(cacheDir);
        UninstallToolsGlobalConfig.AppInfoCachePath = Path.Combine(cacheDir, "InfoCache.xml");
        UninstallToolsGlobalConfig.EnableAppInfoCache = true;
    }

    public void CancelActiveUninstallWait()
    {
        try
        {
            _activeUninstallCts?.Cancel();
        }
        catch
        {
            // ignore
        }
    }

    public static bool IsElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public SystemStatusDto GetSystemStatus()
    {
        return new SystemStatusDto
        {
            IsElevated = IsElevated(),
            AppVersion = "2.0.1",
            BcuEngineVersion = "6.3 (Apache-2.0)",
            OsVersion = Environment.OSVersion.VersionString,
            SandboxDir = SafetyGate.SandboxDir,
            TrashDir = CorePaths.TrashRootDir,
            BackupDir = CorePaths.BackupRootDir,
            LogsDir = CorePaths.LogsDir
        };
    }

    public byte[]? GetAppRealIconPng(string appId)
    {
        ApplicationUninstallerEntry? entry;
        lock (_stateLock)
        {
            _appsById.TryGetValue(appId, out entry);
        }
        return _icons.GetRealIconPng(appId, entry);
    }

    public byte[] GetAppIconPng(string appId)
    {
        ApplicationUninstallerEntry? entry;
        lock (_stateLock)
        {
            _appsById.TryGetValue(appId, out entry);
        }
        return _icons.GetIconPng(appId, entry);
    }

    public (string Publisher, bool? Valid) GetAppCertificate(string appId)
    {
        ApplicationUninstallerEntry? entry;
        lock (_stateLock)
        {
            _appsById.TryGetValue(appId, out entry);
        }
        if (entry == null) return ("", null);
        try
        {
            var cert = entry.GetCertificate();
            if (cert == null) return ("", null);
            // A certificate chain alone does not validate the Authenticode
            // signature of the executable. Only expose the recorded subject.
            var pub = cert.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false) ?? "";
            return (pub, null);
        }
        catch
        {
            return ("", null);
        }
    }

    private sealed record InventoryRead(List<ApplicationUninstallerEntry> Entries, HashSet<Type> Incomplete, bool ScanDrives);
    private HashSet<Type> _incompleteSources = new();

    private InventoryRead? CachedInventory()
    {
        lock (_stateLock)
            return _allEntries.Count > 0 && _lastScanDrives is bool scope
                ? new InventoryRead(_allEntries, _incompleteSources, scope) : null;
    }

    // Preserve a scan's entries and its completion evidence together. A concurrent UI
    // refresh must never provide the verification for a different write operation.
    private async Task<InventoryRead> ReadInventoryAsync(bool forceRefresh, bool scanDrives, Action<ProgressEventDto>? onProgress)
    {
        await _scanLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!forceRefresh && CachedInventory() is { } cached && cached.ScanDrives == scanDrives) return cached;

            return await Task.Run(() =>
            {
                ConfigureInventory(scanDrives);
                var incomplete = new HashSet<Type>();
                var entries = ApplicationUninstallerFactory.GetUninstallerEntries(progress =>
                {
                    onProgress?.Invoke(new ProgressEventDto
                    {
                        Channel = "scanApps", Stage = "scanning",
                        Message = progress.Inner?.Message ?? progress.Message ?? "正在扫描已安装程序…",
                        Current = progress.CurrentCount, Total = Math.Max(1, progress.TotalCount)
                    });
                }, source => incomplete.Add(source)).ToList();

                lock (_stateLock)
                {
                    _allEntries = entries;
                    _incompleteSources = incomplete;
                    _lastScanDrives = scanDrives;
                    _appsById.Clear();
                    foreach (var entry in entries) _appsById[ComputeEntryId(entry)] = entry;
                }
                if (forceRefresh) _icons.Clear();
                if (incomplete.Count != 0)
                    Trace.WriteLine("Incomplete inventory sources: " + string.Join(", ", incomplete.Select(t => t.Name).Order()));
                return new InventoryRead(entries, incomplete, scanDrives);
            }).ConfigureAwait(false);
        }
        finally { _scanLock.Release(); }
    }

    public async Task<List<AppItemDto>> ListAppsAsync(
        bool forceRefresh = false,
        bool includeSystem = false,
        bool scanDrives = false,
        Action<ProgressEventDto>? onProgress = null)
    {
        var snapshot = await ReadInventoryAsync(forceRefresh, scanDrives, onProgress).ConfigureAwait(false);
        var entries = snapshot.Entries;
        var elevated = IsElevated();
        var result = new List<AppItemDto>(entries.Count);
        foreach (var e in entries)
        {
            if (!includeSystem && (e.SystemComponent || e.IsUpdate))
                continue;
            if (string.IsNullOrWhiteSpace(e.DisplayName))
                continue;
            result.Add(MapAppDto(e, elevated, snapshot));
        }

        result.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
        onProgress?.Invoke(new ProgressEventDto
        {
            Channel = "scanApps",
            Stage = "done",
            Message = snapshot.Incomplete.Count == 0 ? $"扫描完成，共 {result.Count} 个程序" :
                $"列出 {result.Count} 个程序，{snapshot.Incomplete.Count} 个来源未能完整读取，相关操作已暂停",
            Current = result.Count,
            Total = result.Count
        });
        return result;
    }

    public async Task<UninstallBatchResultDto> UninstallBatchAsync(
        IReadOnlyList<string> appIds,
        bool silent,
        bool autoScanJunk,
        bool allowReal,
        Action<ProgressEventDto>? onProgress = null,
        bool allowCritical = false,
        IReadOnlyDictionary<string, string>? planTokens = null)
    {
        if (!await _mutationLock.WaitAsync(0).ConfigureAwait(false))
        {
            return new UninstallBatchResultDto
            {
                Ok = false,
                Results = new List<UninstallAppResultDto>
                {
                    new() { AppId = "", AppName = "并发保护", Ok = false, Error = "当前已有卸载或清理任务正在执行，请等待其完成后重试" }
                }
            };
        }

        using var cts = new CancellationTokenSource();
        _activeUninstallCts = cts;
        InvalidateJunkSelection();
        Interlocked.Increment(ref _activeMutations);
        try
        {
            return await Task.Run(() =>
            {
                using var crossLock = CrossProcessMutationGuard.TryAcquire(0);
                if (crossLock == null)
                {
                    return new UninstallBatchResultDto
                    {
                        Ok = false,
                        Results = new List<UninstallAppResultDto>
                        {
                            new() { AppId = "", AppName = "跨进程并发保护", Ok = false, Error = "另一个 OpenUninstall / oucli 进程正在执行卸载、清理或还原任务，请等待完成后重试" }
                        }
                    };
                }

                var requested = appIds.Distinct(StringComparer.Ordinal).ToArray();
                var results = new List<UninstallAppResultDto>();
                UninstallBatchResultDto Reject(string message) => new()
                {
                    Ok = false,
                    Results = requested.Select(id => new UninstallAppResultDto
                    {
                        AppId = id, AppName = id, Error = message
                    }).ToList()
                };
                if (requested.Length == 0 || planTokens == null || planTokens.Count != requested.Length ||
                    requested.Any(id => !planTokens.ContainsKey(id)))
                    return Reject("缺少已确认的卸载计划，请刷新并重新选择");

                var scanDrives = CachedInventory()?.ScanDrives ?? false;
                var before = RefreshInventoryForWrite(scanDrives);
                var snapshotBefore = before.Entries;
                var targets = new List<(string Id, ApplicationUninstallerEntry Entry, UninstallPlanDto Plan)>();
                foreach (var id in requested)
                {
                    var matches = snapshotBefore.Where(x => ComputeEntryId(x) == id).Take(2).ToArray();
                    if (matches.Length != 1)
                        return Reject("目标程序已变化、缺失或重复，请刷新已安装列表后重新确认");
                    var entry = matches[0];
                    if (!CanVerifyOrigin(entry, before.Incomplete))
                        return Reject("未能完整读取软件来源，已暂停本次卸载，请重新扫描");
                    var plan = BuildPlan(entry, silent, IsElevated(), scanDrives, before.Incomplete.Count == 0);
                    if (!plan.Allowed) return Reject(plan.Reason);
                    if (!MatchesConfirmedPlan(plan, planTokens[id]))
                        return Reject("程序版本、路径、权限或卸载命令已变化，已取消本批次，请刷新后重新确认");
                    if ((entry.IsProtected || ClassifyAppRisk(entry).Level == "critical") &&
                        (!allowCritical || requested.Length > 1))
                        return Reject("高危组件仅允许单独确认后交互卸载");
                    targets.Add((id, entry, plan));
                }

                var candidateSucceeded = new List<(int ResultIndex, ApplicationUninstallerEntry Entry)>();
                var total = targets.Count;
                var stopAfterUncertain = false;

                for (var i = 0; i < targets.Count; i++)
                {
                    if (cts.Token.IsCancellationRequested)
                    {
                        results.Add(new UninstallAppResultDto
                        {
                            AppId = targets[i].Id,
                            AppName = targets[i].Entry.DisplayName,
                            Ok = false,
                            Error = stopAfterUncertain ? "上一项仍需核实，未启动此项" : "用户取消了后续卸载任务"
                        });
                        continue;
                    }

                    var (id, entry, plan) = targets[i];
                    // A previous vendor uninstaller can also change a sibling product.
                    if (i > 0)
                    {
                        before = RefreshInventoryForWrite(scanDrives);
                        snapshotBefore = before.Entries;
                        var current = snapshotBefore.Where(x => ComputeEntryId(x) == id).Take(2).ToArray();
                        if (current.Length != 1 || !CanVerifyOrigin(current[0], before.Incomplete) ||
                            !MatchesConfirmedPlan(BuildPlan(current[0], silent, IsElevated(), scanDrives,
                                before.Incomplete.Count == 0), plan.Token))
                        {
                            results.Add(new UninstallAppResultDto { AppId = id, AppName = entry.DisplayName,
                                Error = "前一操作后目标状态已变化，请重新扫描确认" });
                            continue;
                        }
                        entry = current[0];
                    }
                    onProgress?.Invoke(new ProgressEventDto
                    {
                        Channel = "uninstall",
                        Stage = "starting",
                        AppId = id,
                        Message = $"[{i + 1}/{total}] 准备卸载 {entry.DisplayName}…",
                        Current = i,
                        Total = total
                    });

                    // 2. 安全闸门校验
                    if (!string.IsNullOrWhiteSpace(entry.RegistryPath))
                    {
                        var verdict = SafetyGate.CheckRegistryKey(entry.RegistryPath, allowReal);
                        if (!verdict.Allowed)
                        {
                            results.Add(new UninstallAppResultDto
                            {
                                AppId = id,
                                AppName = entry.DisplayName,
                                Ok = false,
                                Error = "安全闸门拒绝：" + verdict.Reason
                            });
                            continue;
                        }
                    }
                    else if (!allowReal)
                    {
                        results.Add(new UninstallAppResultDto
                        {
                            AppId = id,
                            AppName = entry.DisplayName,
                            Ok = false,
                            Error = "未启用真实操作模式（allowReal=false）"
                        });
                        continue;
                    }

                    // 3. 卸载前全类型无损备份注册表（同秒防重名 + 异常隔离）
                    var backupPath = "";
                    if (!string.IsNullOrWhiteSpace(entry.RegistryPath))
                    {
                        // A missing or unreadable key must fail backup and prevent launch.
                        onProgress?.Invoke(new ProgressEventDto
                        {
                            Channel = "uninstall",
                            Stage = "backup",
                            AppId = id,
                            Message = $"[{i + 1}/{total}] 正在备份 {entry.DisplayName} 注册表…",
                            Current = i,
                            Total = total
                        });

                        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                        var baseName = CorePaths.SanitizeFileName(entry.DisplayName);
                        var bakDir = Path.Combine(CorePaths.BackupRootDir, stamp);
                        backupPath = Path.Combine(bakDir, $"{baseName}.regbak.json");
                        var seq = 1;
                        while (File.Exists(backupPath))
                            backupPath = Path.Combine(bakDir, $"{baseName}_{seq++}.regbak.json");

                        bool bakOk;
                        try
                        {
                            (bakOk, _, _) = RegBackupService.BackupKey(entry.RegistryPath, backupPath, entry.DisplayName);
                        }
                        catch
                        {
                            bakOk = false;
                        }

                        if (!bakOk)
                        {
                            results.Add(new UninstallAppResultDto
                            {
                                AppId = id,
                                AppName = entry.DisplayName,
                                Ok = false,
                                Error = "卸载前注册表备份失败，已中止卸载"
                            });
                            continue;
                        }
                    }

                    // 4. 执行卸载器
                    onProgress?.Invoke(new ProgressEventDto
                    {
                        Channel = "uninstall",
                        Stage = "running",
                        AppId = id,
                        Message = $"[{i + 1}/{total}] 正在卸载 {entry.DisplayName}…",
                        Current = i,
                        Total = total
                    });

                    // Registry data, executable metadata and effective arguments must
                    // still describe the operation confirmed before backup and callbacks.
                    if (!MatchesConfirmedPlan(BuildPlan(entry, silent, IsElevated(), scanDrives,
                            before.Incomplete.Count == 0), plan.Token))
                    {
                        results.Add(new UninstallAppResultDto { AppId = id, AppName = entry.DisplayName,
                            BackupPath = backupPath, Error = "启动前卸载信息发生变化，请重新扫描确认" });
                        continue;
                    }
                    var appResult = ExecuteSingleUninstaller(id, entry, plan, allowReal, backupPath, snapshotBefore, cts.Token);
                    if (appResult.TimedOut || appResult.ExecutionUncertain)
                    {
                        stopAfterUncertain = true;
                        cts.Cancel();
                    }
                    var resIdx = results.Count;
                    results.Add(appResult);
                    if (appResult.Ok)
                        candidateSucceeded.Add((resIdx, entry));

                    onProgress?.Invoke(new ProgressEventDto
                    {
                        Channel = "uninstall",
                        Stage = appResult.Ok ? "itemDone" : "itemFailed",
                        AppId = id,
                        Message = appResult.Ok
                            ? $"[{i + 1}/{total}] {entry.DisplayName} 卸载进程已结束"
                            : $"[{i + 1}/{total}] {entry.DisplayName} 卸载失败：{appResult.Error}",
                        Current = i + 1,
                        Total = total
                    });
                }

                // 5. 卸载结束后刷新内存缓存并二次核验目标是否真的已卸载（防向导点取消却返回 0 导致误扫活动程序！）
                var detectedJunk = new List<JunkItemDto>();
                if (candidateSucceeded.Count > 0)
                {
                    onProgress?.Invoke(new ProgressEventDto
                    {
                        Channel = "uninstall",
                        Stage = "refreshing",
                        Message = "正在刷新已装列表并核验卸载状态…",
                        Current = total,
                        Total = total
                    });
                    InventoryRead? after = null;
                    try { after = RefreshInventoryForWrite(scanDrives); }
                    catch (Exception ex)
                    {
                        // Keep each already-launched operation and its backup visible.
                        AuditLogService.WriteCrash("Uninstall.PostScan", ex);
                    }

                    var verifiedRemoved = new List<ApplicationUninstallerEntry>();
                    foreach (var (resIdx, entry) in candidateSucceeded)
                    {
                        if (after == null || !CanVerifyOrigin(entry, after.Incomplete))
                        {
                            results[resIdx] = results[resIdx] with
                            {
                                Ok = false, ExecutionUncertain = true,
                                Error = "相关软件来源未能完整刷新，卸载结果需核实，已停止清理"
                            };
                            stopAfterUncertain = true;
                            continue;
                        }
                        var stillExists = IsEntryStillInstalledAfterRefresh(entry, after.Entries, after.Incomplete);
                        if (!stillExists && results[resIdx].ExitCode != 3010)
                        {
                            verifiedRemoved.Add(entry);
                        }
                        else if (results[resIdx].ExitCode == 3010)
                        {
                            // MSI 3010 需要重启后彻底完成：保持卸载成功提示，但暂不自动清扫其活动残留
                            results[resIdx] = results[resIdx] with
                            {
                                Error = "卸载已安排（需重启系统生效），已暂缓自动残留清扫"
                            };
                        }
                        else
                        {
                            // 卸载器返回 0 但程序仍在（常见于交互向导点击取消）：绝不视作已卸载！
                            results[resIdx] = results[resIdx] with
                            {
                                Ok = false,
                                Error = "卸载程序已退出，但仍处于已安装状态或原卸载器尚在，可能已取消或需重启，请核实"
                            };
                        }
                    }

                    if (autoScanJunk && !stopAfterUncertain && verifiedRemoved.Count > 0 && after != null)
                    {
                        onProgress?.Invoke(new ProgressEventDto
                        {
                            Channel = "uninstall",
                            Stage = "scanningJunk",
                            Message = "正在通过 BCUninstaller 深度残留引擎扫描残留项…",
                            Current = total,
                            Total = total
                        });
                        detectedJunk = ScanJunkInternal(verifiedRemoved, targetWasJustUninstalled: true, relatedLiveApps: null, onProgress, after);
                    }
                }

                AuditLogService.WriteAudit("uninstallVerification", new
                {
                    requested = requested.Length,
                    ok = results.Count == requested.Length && results.All(r => r.Ok),
                    failed = results.Count(r => !r.Ok),
                    executionUncertain = results.Any(r => r.ExecutionUncertain)
                });
                return new UninstallBatchResultDto
                {
                    Ok = results.Count == requested.Length && results.Count > 0 && results.All(r => r.Ok),
                    Results = results,
                    DetectedJunk = detectedJunk
                };
            }).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _activeMutations);
            _activeUninstallCts = null;
            _mutationLock.Release();
        }
    }

    private InventoryRead RefreshInventoryForWrite(bool scanDrives)
    {
        var scan = ReadInventoryAsync(true, scanDrives, null).GetAwaiter().GetResult();
        if (scan.Incomplete.Count != 0)
            AuditLogService.WriteAudit("inventoryIncomplete", new { failed = scan.Incomplete.Count });
        if (scan.Entries.Count == 0)
            throw new InvalidOperationException("无法核对已安装程序列表，已停止本次操作");
        return scan;
    }

    internal static bool CanVerifyOrigin(ApplicationUninstallerEntry? entry, IReadOnlySet<Type> incomplete)
    {
        if (incomplete.Count == 0) return true;
        if (incomplete.Contains(typeof(RegistryFactory))) return false;
        if (entry == null) return false;
        var source = entry.UninstallerKind switch
        {
            UninstallerType.Steam => typeof(SteamFactory),
            UninstallerType.StoreApp => typeof(StoreAppFactory),
            UninstallerType.Oculus => typeof(OculusFactory),
            UninstallerType.Chocolatey => typeof(ChocolateyFactory),
            UninstallerType.PowerShell when IsScoopUninstallEntry(entry) => typeof(ScoopFactory),
            _ when entry.IsOrphaned => typeof(DirectoryFactory),
            _ => null
        };
        return source == null || !incomplete.Contains(source);
    }

    private static string? ProviderIdentity(ApplicationUninstallerEntry entry) =>
        entry.UninstallerKind is UninstallerType.Steam or UninstallerType.StoreApp or
            UninstallerType.PowerShell or UninstallerType.Chocolatey && !string.IsNullOrWhiteSpace(entry.RatingId)
            ? $"{entry.UninstallerKind}:{entry.RatingId.Trim()}" : null;

    internal static bool IsEntryStillInstalledAfterRefresh(ApplicationUninstallerEntry entry,
        IReadOnlyList<ApplicationUninstallerEntry> after, IReadOnlySet<Type> incomplete)
    {
        if (!CanVerifyOrigin(entry, incomplete)) return true;
        if (!string.IsNullOrWhiteSpace(entry.RegistryPath) &&
            (!RegBackupService.TryKeyExists(entry.RegistryPath, out var exists) || exists))
            return true;

        var id = ComputeEntryId(entry);
        var provider = ProviderIdentity(entry);
        var root = SafetyGate.CanonicalizePath(entry.InstallLocation);
        // An NSIS / Inno uninstaller in its own install tree is normally removed
        // together with the product. If it survived, the registry alone does not
        // prove completion. Never auto-clean this tree on the strength of exit 0.
        if (entry.UninstallerKind is UninstallerType.Nsis or UninstallerType.InnoSetup &&
            ParseUninstallCommand(entry.UninstallString, out var exe, out _) && SafetyGate.IsLiteralAbsolutePath(exe) &&
            root.Length != 0 && SafetyGate.PathHasPrefix(SafetyGate.CanonicalizePath(exe), root))
        {
            try { _ = File.GetAttributes(exe); return true; }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { return true; }
        }
        foreach (var current in after)
        {
            if (ComputeEntryId(current) == id) return true;
            if (provider != null && string.Equals(provider, ProviderIdentity(current), StringComparison.OrdinalIgnoreCase))
                return true;
            if (entry.BundleProviderKey != Guid.Empty && entry.BundleProviderKey == current.BundleProviderKey)
                return true;
            if (root.Length == 0 || !string.Equals(root, SafetyGate.CanonicalizePath(current.InstallLocation),
                    StringComparison.OrdinalIgnoreCase)) continue;
            if (entry.IsOrphaned || string.Equals(entry.DisplayName?.Trim(), current.DisplayName?.Trim(),
                    StringComparison.OrdinalIgnoreCase) ||
                string.Equals(entry.DisplayNameTrimmed?.Trim(), current.DisplayNameTrimmed?.Trim(),
                    StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(entry.DisplayNameTrimmed))
                return true;
        }
        return false;
    }

    public async Task<RestoreResultDto> RestoreRecoveryAsync(string filePath, string kind, bool apply, bool allowReal = true)
    {
        if (!await _mutationLock.WaitAsync(0).ConfigureAwait(false))
        {
            return new RestoreResultDto
            {
                Busy = true,
                Ok = false,
                DryRun = !apply,
                Error = "当前已有卸载、清理或还原任务正在执行，请等待其完成后重试"
            };
        }

        Interlocked.Increment(ref _activeMutations);
        try
        {
            if (apply) InvalidateJunkSelection();
            return await Task.Run(() =>
            {
                using var crossLock = CrossProcessMutationGuard.TryAcquire(0);
                if (crossLock == null)
                {
                    return new RestoreResultDto
                    {
                        Busy = true,
                        Ok = false,
                        DryRun = !apply,
                        Error = "另一个 OpenUninstall / oucli 进程正在执行卸载、清理或还原任务，请等待完成后重试"
                    };
                }

                var canon = SafetyGate.CanonicalizePath(filePath);
                if (!SafetyGate.IsLiteralAbsolutePath(filePath) || string.IsNullOrEmpty(canon) || SafetyGate.IsReparsePoint(canon))
                    return new RestoreResultDto { Ok = false, DryRun = !apply, Error = "无效或非法的恢复文件路径" };

                if (!SafetyGate.TryResolveFinalPath(canon, out var finalPath) || string.IsNullOrEmpty(finalPath))
                    return new RestoreResultDto { Ok = false, DryRun = !apply, Error = "安全拦截：恢复文件路径包含无法解析的重解析点/符号链接" };

                RestoreResultDto res;
                if (string.Equals(kind, "batch", StringComparison.OrdinalIgnoreCase))
                {
                    var trashRoot = SafetyGate.CanonicalizePath(CorePaths.TrashRootDir);
                    if (!SafetyGate.TryResolveFinalPath(trashRoot, out var trashRootReal) ||
                        !SafetyGate.PathHasPrefix(canon, trashRoot) ||
                        !SafetyGate.PathHasPrefix(finalPath, trashRootReal) ||
                        !Path.GetFileName(canon).Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
                    {
                        return new RestoreResultDto { Ok = false, DryRun = !apply, Error = "安全拦截：批次清单文件必须位于 OpenUninstall 回收站目录内" };
                    }

                    res = RollbackTrashService.RestoreBatch(canon, apply, allowReal);
                    if (apply && res.Restored > 0)
                    {
                        lock (_stateLock) { _lastScanDrives = null; }
                    }
                }
                else
                {
                    if (!string.Equals(kind, "regBackup", StringComparison.OrdinalIgnoreCase))
                        return new RestoreResultDto { DryRun = !apply, Error = "无法识别的恢复类型" };
                    var bakRoot = SafetyGate.CanonicalizePath(CorePaths.BackupRootDir);
                    if (!SafetyGate.TryResolveFinalPath(bakRoot, out var bakRootReal) ||
                        !SafetyGate.PathHasPrefix(canon, bakRoot) ||
                        !SafetyGate.PathHasPrefix(finalPath, bakRootReal) ||
                        !canon.EndsWith(".regbak.json", StringComparison.OrdinalIgnoreCase))
                    {
                        return new RestoreResultDto { Ok = false, DryRun = !apply, Error = "安全拦截：注册表备份文件必须位于 OpenUninstall 备份目录内" };
                    }

                    res = RegBackupService.RestoreBackup(canon, apply, allowReal);
                    if (apply && res.Restored > 0)
                    {
                        lock (_stateLock) { _lastScanDrives = null; }
                    }
                }

                AuditLogService.WriteAudit("restore", new
                {
                    kind,
                    filePath = canon,
                    apply,
                    ok = res.Ok,
                    restored = res.Restored,
                    failed = res.Failed,
                    summary = res.Summary,
                    error = res.Error
                });
                return res;
            }).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _activeMutations);
            _mutationLock.Release();
        }
    }

    private void InvalidateJunkSelection()
    {
        lock (_stateLock)
        {
            _junkById.Clear();
            _junkDtoById.Clear();
        }
    }

    // The same engine instance cannot publish a new list while a submitted
    // selection is being cleaned. Starting any scan revokes the previous IDs.
    internal async Task<List<JunkItemDto>> ReplaceJunkSelectionAsync(Func<Task<List<JunkItemDto>>> scan)
    {
        if (!await _mutationLock.WaitAsync(0).ConfigureAwait(false))
            throw new InvalidOperationException("当前任务尚未完成，请稍后再扫描");
        try
        {
            InvalidateJunkSelection();
            return await scan().ConfigureAwait(false);
        }
        catch
        {
            InvalidateJunkSelection();
            throw;
        }
        finally { _mutationLock.Release(); }
    }

    public Task<List<JunkItemDto>> ScanJunkByAppIdsAsync(
        IReadOnlyList<string> appIds,
        Action<ProgressEventDto>? onProgress = null)
    {
        return ReplaceJunkSelectionAsync(() => Task.Run(() =>
        {
            var targets = new List<ApplicationUninstallerEntry>();
            InventoryRead? snapshot;
            lock (_stateLock)
            {
                snapshot = CachedInventory();
                if (snapshot == null) return new List<JunkItemDto>();
                foreach (var id in appIds)
                {
                    if (!_appsById.TryGetValue(id, out var e))
                        return new List<JunkItemDto>();
                    targets.Add(e);
                }
            }
            // 目标可能仍处于已安装状态：targetWasJustUninstalled = false，严禁误标活动安装目录或活动注册表键
            return ScanJunkInternal(targets, targetWasJustUninstalled: false, relatedLiveApps: null, onProgress, snapshot);
        }));
    }

    public Task<List<JunkItemDto>> ScanJunkByNameAsync(
        string appName,
        string publisher = "",
        string installLocation = "",
        Action<ProgressEventDto>? onProgress = null) =>
        ReplaceJunkSelectionAsync(() => ScanJunkByNameCoreAsync(appName, publisher, installLocation, onProgress));

    private async Task<List<JunkItemDto>> ScanJunkByNameCoreAsync(
        string appName, string publisher, string installLocation, Action<ProgressEventDto>? onProgress)
    {
        if (string.IsNullOrWhiteSpace(appName))
            return new List<JunkItemDto>();

        // 确保内存中的已装程序列表已加载（防止 CLI 直接调用 oucli clean/residue 时 _allEntries 为空误删活动程序！）
        var snapshot = CachedInventory() ?? await ReadInventoryAsync(false, false, null).ConfigureAwait(false);

        return await Task.Run(() =>
        {
            var query = appName.Trim();
            ApplicationUninstallerEntry? exact;
            List<ApplicationUninstallerEntry> relatedLive;
            {
                var matches = snapshot.Entries.Where(e =>
                    string.Equals(e.DisplayName, query, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                if (matches.Length > 1)
                    throw new InvalidOperationException("有多个同名程序，请在已装列表按具体实例扫描");
                exact = matches.SingleOrDefault();

                relatedLive = query.Length >= 2
                    ? snapshot.Entries.Where(e =>
                    {
                        if (string.IsNullOrWhiteSpace(e.DisplayName))
                            return false;
                        if (e.DisplayName.Equals(query, StringComparison.OrdinalIgnoreCase))
                            return true;
                        if (!string.IsNullOrWhiteSpace(e.DisplayNameTrimmed) &&
                            e.DisplayNameTrimmed.Equals(query, StringComparison.OrdinalIgnoreCase))
                            return true;
                        if (query.Length >= 3)
                        {
                            if (e.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase))
                                return true;
                            if (e.DisplayName.Length >= 4 && query.Contains(e.DisplayName, StringComparison.OrdinalIgnoreCase))
                                return true;
                        }
                        else
                        {
                            // 短名称（如 "QQ" / "Go"）：前缀词边界匹配（如 "QQ 9.9"、"QQ-"）防误伤无关软件
                            if (e.DisplayName.StartsWith(query + " ", StringComparison.OrdinalIgnoreCase) ||
                                e.DisplayName.StartsWith(query + "-", StringComparison.OrdinalIgnoreCase) ||
                                e.DisplayName.StartsWith(query + "_", StringComparison.OrdinalIgnoreCase))
                                return true;
                        }
                        return false;
                    }).ToList()
                    : new List<ApplicationUninstallerEntry>();
            }

            if (exact != null)
            {
                return ScanJunkInternal(new[] { exact }, targetWasJustUninstalled: false, relatedLiveApps: relatedLive, onProgress, snapshot);
            }

            var target = new ApplicationUninstallerEntry
            {
                DisplayName = query,
                Publisher = publisher.Trim(),
                InstallLocation = installLocation.Trim(),
                IsRegistered = false
            };

            // 若本机仍有名称包含该关键词的已安装软件（例如输入 "Adobe" 但装有 Adobe Photoshop），视为仍存在相关已装软件以保护其活动数据！
            var hasLiveMatch = relatedLive.Count > 0;
            return ScanJunkInternal(new[] { target }, targetWasJustUninstalled: !hasLiveMatch, relatedLiveApps: relatedLive, onProgress, snapshot);
        }).ConfigureAwait(false);
    }

    public async Task<CleanJunkResultDto> CleanJunkAsync(
        IReadOnlyList<string> junkIds,
        string targetName,
        bool allowReal,
        Action<ProgressEventDto>? onProgress = null)
    {
        if (!await _mutationLock.WaitAsync(0).ConfigureAwait(false))
        {
            return new CleanJunkResultDto
            {
                Ok = false,
                Errors = new List<string> { "当前已有卸载或清理任务正在执行，请稍候再试" }
            };
        }

        Interlocked.Increment(ref _activeMutations);
        try
        {
            return await Task.Run(() =>
            {
                using var crossLock = CrossProcessMutationGuard.TryAcquire(0);
                if (crossLock == null)
                {
                    return new CleanJunkResultDto
                    {
                        Ok = false,
                        Errors = new List<string> { "另一个 OpenUninstall / oucli 进程正在执行卸载、清理或还原任务，请等待完成后重试" }
                    };
                }

                var distinctIds = junkIds.Distinct(StringComparer.Ordinal).ToList();
                var rawSelected = new List<(string Id, JunkItemDto Dto, IJunkResult? Raw)>();
                lock (_stateLock)
                {
                    foreach (var id in distinctIds)
                    {
                        if (_junkDtoById.TryGetValue(id, out var dto))
                        {
                            _junkById.TryGetValue(id, out var raw);
                            rawSelected.Add((id, dto, raw));
                        }
                    }
                }
                if (distinctIds.Count == 0)
                    return new CleanJunkResultDto { Ok = true };

                if (rawSelected.Count != distinctIds.Count)
                {
                    return new CleanJunkResultDto
                    {
                        Ok = false,
                        Failed = distinctIds.Count,
                        Errors = new List<string> { "所选残留列表已过期或已被清理，请重新扫描后再执行清理" }
                    };
                }

                // Refresh the inventory under both mutation locks. A cached list cannot
                // prove that a directory is still unclaimed after a reinstall.
                var includeDrives = rawSelected.Any(item => item.Dto.RequiresDriveScan) || CachedInventory()?.ScanDrives == true;
                var liveSnapshot = RefreshInventoryForWrite(includeDrives);
                // A different provider could own a shared directory or registry key.
                if (liveSnapshot.Incomplete.Count != 0)
                    return new CleanJunkResultDto { Failed = distinctIds.Count, Blocked = distinctIds.Count,
                        Errors = new() { "未能完整读取相关软件来源，已停止清理，请重新扫描" } };
                var live = new LiveOwnership(liveSnapshot.Entries);
                var selectedIds = distinctIds.ToHashSet(StringComparer.Ordinal);
                (JunkItemDto Item, IJunkResult? Raw)[] candidates;
                lock (_stateLock)
                {
                    if (rawSelected.Any(item => !_junkDtoById.TryGetValue(item.Id, out var current) ||
                                                !ReferenceEquals(current, item.Dto)))
                        return new CleanJunkResultDto { Failed = distinctIds.Count, Errors = new() { "扫描结果已刷新，请重新选择" } };
                    candidates = _junkDtoById.Values.Select(dto => (dto, _junkById.GetValueOrDefault(dto.Id))).ToArray();
                }
                foreach (var (_, dto, raw) in rawSelected)
                {
                    var reason = live.Reject(dto, raw, allowReal);
                    if (string.IsNullOrEmpty(dto.Observation)) reason ??= "缺少扫描时的内容记录";
                    if (dto.Kind is "dir" or "regKey" && candidates.Any(child =>
                            ContainsCandidate(dto, child.Item, child.Raw) && (!selectedIds.Contains(child.Item.Id) ||
                            !child.Item.SafetyAllowed || dto.AppId != child.Item.AppId)))
                        reason = "包含已取消勾选、受保护或属于其他应用的子项";
                    if (reason != null)
                        return new CleanJunkResultDto { Failed = distinctIds.Count, Blocked = 1,
                            Errors = new() { $"已保护 {dto.Path}：{reason}，请重新扫描或调整选择" } };
                }
                var selected = PruneNestedSelections(rawSelected);
                var journal = new RecoveryJournal(string.IsNullOrWhiteSpace(targetName) ? "junk-cleanup" : targetName);
                int deleted = 0, failed = 0, blocked = 0;
                long freedKb = 0;
                var errors = new List<string>();
                var cleanedIds = new List<string>();

                for (var i = 0; i < selected.Count; i++)
                {
                    var (selId, dto, raw, coveredChildIds) = selected[i];
                    onProgress?.Invoke(new ProgressEventDto
                    {
                        Channel = "cleanJunk",
                        Stage = "cleaning",
                        Message = $"[{i + 1}/{selected.Count}] 正在安全移入回收站：{dto.Path}",
                        Current = i,
                        Total = selected.Count
                    });

                    try
                    {
                        lock (_stateLock)
                        {
                            if (!_junkDtoById.TryGetValue(selId, out var seen) || !ReferenceEquals(seen, dto))
                                throw new InvalidOperationException("扫描结果已刷新，请重新选择");
                        }
                        var reason = live.Reject(dto, raw, allowReal);
                        if (reason != null)
                        {
                            blocked++;
                            failed++;
                            errors.Add($"已保护 {dto.Path}：{reason}");
                            continue;
                        }

                        var backupExists = false;
                        bool success = dto.Kind switch
                        {
                            "dir" or "file" => journal.Move(dto.Path, i + 1, dto.Kind == "dir", allowReal, out backupExists, dto.Observation),
                            "regKey" => journal.RemoveKey(dto.Path, i + 1, dto.AppName, allowReal, dto.Observation),
                            "regValue" => journal.RemoveValue(dto.Path, dto.ValueName, allowReal, dto.Observation),
                            "startup" when raw is StartupJunkNode { Entry: StartupEntry { Disabled: false } se } =>
                                se.IsRegKey
                                    ? journal.RemoveValue(se.ParentLongName, se.EntryLongName, allowReal, dto.Observation)
                                    : journal.Move(se.FullLongName, i + 1, false, allowReal, out backupExists, dto.Observation),
                            _ => false
                        };
                        if (!success)
                        {
                            failed++;
                            errors.Add(backupExists
                                ? $"原路径部分内容仍被占用，已保留备份：{dto.Path}"
                                : $"清理失败或对象已变化，未确认删除：{dto.Path}");
                            continue;
                        }
                        deleted++;
                        cleanedIds.Add(selId);
                        cleanedIds.AddRange(coveredChildIds);
                        if (dto.SizeKb > 0) freedKb += dto.SizeKb;
                    }
                    catch (Exception ex)
                    {
                        // In particular, a full drive or failed journal publication
                        // must stop the batch before touching any subsequent item.
                        failed += selected.Count - i;
                        errors.Add($"清理已中止，请核对恢复记录：{dto.Path}（{ex.Message}）");
                        break;
                    }
                }

                // 清理已成功移除的条目缓存，防止前端重复提交二次删除
                if (cleanedIds.Count > 0)
                {
                    lock (_stateLock)
                    {
                        foreach (var cid in cleanedIds)
                        {
                            _junkById.Remove(cid);
                            _junkDtoById.Remove(cid);
                        }
                    }
                }

                try { journal.Finish(); }
                catch (Exception ex)
                {
                    failed++;
                    errors.Add($"无法完成清单，请检查恢复中心：{ex.Message}");
                }
                var trashDir = journal.HasItems ? journal.DirectoryPath : "";
                var manifestPath = journal.HasItems ? journal.ManifestPath : "";

                onProgress?.Invoke(new ProgressEventDto
                {
                    Channel = "cleanJunk",
                    Stage = "done",
                    Message = $"清理完成：成功 {deleted} 项，失败 {failed} 项",
                    Current = selected.Count,
                    Total = selected.Count
                });

                var cleanRes = new CleanJunkResultDto
                {
                    Ok = failed == 0,
                    Deleted = deleted,
                    Failed = failed,
                    Blocked = blocked,
                    FreedKb = freedKb,
                    TrashDir = trashDir,
                    ManifestPath = manifestPath,
                    CleanedIds = cleanedIds,
                    Errors = errors
                };

                AuditLogService.WriteAudit("cleanJunk", new
                {
                    targetName,
                    requested = distinctIds.Count,
                    deleted,
                    failed,
                    blocked,
                    freedKb,
                    manifestPath,
                    errors = errors.Take(10).ToList()
                });

                return cleanRes;
            }).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _activeMutations);
            _mutationLock.Release();
        }
    }

    internal static List<(string Id, JunkItemDto Dto, IJunkResult? Raw, List<string> CoveredChildIds)> PruneNestedSelections(
        List<(string Id, JunkItemDto Dto, IJunkResult? Raw)> items)
    {
        // 按路径由短到长排序，保证父目录/父键先被保留，子项精准挂载到对应父项的 CoveredChildIds
        var dirParents = new List<(string Canon, List<string> Covered)>();
        var regParents = new List<(string Norm, List<string> Covered)>();
        var seenKeyToCovered = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        var ordered = items
            .OrderBy(x => x.Dto.Kind switch
            {
                "dir" => 0,
                "regKey" => 1,
                _ => 2
            })
            .ThenBy(x => x.Dto.Kind switch
            {
                "dir" or "file" => SafetyGate.CanonicalizePath(x.Dto.Path).Length,
                "regKey" or "regValue" => SafetyGate.NormalizeRegKey(x.Dto.Path).Length,
                _ => x.Dto.Path.Length
            })
            .ThenBy(x => x.Dto.SafetyAllowed ? 1 : 0)
            .ToList();

        var pruned = new List<(string Id, JunkItemDto Dto, IJunkResult? Raw, List<string> CoveredChildIds)>(items.Count);
        foreach (var item in ordered)
        {
            if (item.Dto.Kind is "dir" or "file")
            {
                var canon = SafetyGate.CanonicalizePath(item.Dto.Path);
                if (string.IsNullOrEmpty(canon))
                {
                    pruned.Add((item.Id, item.Dto, item.Raw, new List<string>()));
                    continue;
                }
                var parent = dirParents.FirstOrDefault(d =>
                    !d.Canon.Equals(canon, StringComparison.OrdinalIgnoreCase) &&
                    SafetyGate.PathHasPrefix(canon, d.Canon));
                if (parent.Covered != null)
                {
                    parent.Covered.Add(item.Id);
                    continue;
                }
                var dk = $"{item.Dto.Kind}|{canon}";
                if (seenKeyToCovered.TryGetValue(dk, out var dupList))
                {
                    dupList.Add(item.Id);
                    continue;
                }
                var covered = new List<string>();
                seenKeyToCovered[dk] = covered;
                if (item.Dto.Kind == "dir" && item.Dto.SafetyAllowed)
                    dirParents.Add((canon, covered));
                pruned.Add((item.Id, item.Dto, item.Raw, covered));
            }
            else if (item.Dto.Kind is "regKey" or "regValue")
            {
                var norm = SafetyGate.NormalizeRegKey(item.Dto.Path);
                if (string.IsNullOrEmpty(norm))
                {
                    pruned.Add((item.Id, item.Dto, item.Raw, new List<string>()));
                    continue;
                }
                var parent = regParents.FirstOrDefault(k =>
                    (item.Dto.Kind == "regValue" && SafetyGate.PathHasPrefix(norm, k.Norm)) ||
                    (item.Dto.Kind == "regKey" && !k.Norm.Equals(norm, StringComparison.OrdinalIgnoreCase) && SafetyGate.PathHasPrefix(norm, k.Norm)));
                if (parent.Covered != null)
                {
                    parent.Covered.Add(item.Id);
                    continue;
                }
                var dk = item.Dto.Kind == "regValue" ? $"regValue|{norm}|{item.Dto.ValueName}" : $"regKey|{norm}";
                if (seenKeyToCovered.TryGetValue(dk, out var dupList))
                {
                    dupList.Add(item.Id);
                    continue;
                }
                var covered = new List<string>();
                seenKeyToCovered[dk] = covered;
                if (item.Dto.Kind == "regKey" && item.Dto.SafetyAllowed)
                    regParents.Add((norm, covered));
                pruned.Add((item.Id, item.Dto, item.Raw, covered));
            }
            else
            {
                pruned.Add((item.Id, item.Dto, item.Raw, new List<string>()));
            }
        }
        return pruned;
    }

    private static readonly string[] KnownExecutableExtensions =
    {
        ".exe", ".msi", ".bat", ".cmd", ".com", ".ps1", ".vbs", ".msc"
    };

    private static readonly string[] KnownBareShellCommands =
    {
        "msiexec", "cmd", "powershell", "pwsh", "rundll32", "sdbinst", "wscript", "cscript"
    };

    private static readonly HashSet<string> PrimaryUninstallExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".bat", ".cmd"
    };

    private static bool ContainsCliDashFlag(string segment)
    {
        for (var i = 0; i < segment.Length - 2; i++)
        {
            if (char.IsWhiteSpace(segment[i]) && segment[i + 1] == '-' && !char.IsWhiteSpace(segment[i + 2]))
                return true;
        }
        return false;
    }

    private static bool IsLikelyMidPathCandidate(
        (string Exe, string Args, string Ext) cand,
        List<(string Exe, string Args, string Ext)> rootedCandidates)
    {
        if (string.IsNullOrEmpty(cand.Args))
            return false;

        // 若当前候选本身已属于主卸载可执行扩展名（.exe/.msi/.bat/.cmd），则不应将其后继相对路径参数（如 wrapper.exe run scripts\clean.bat）误并入可执行路径
        if (PrimaryUninstallExtensions.Contains(cand.Ext))
            return false;

        foreach (var longer in rootedCandidates)
        {
            if (longer.Exe.Length <= cand.Exe.Length)
                continue;
            if (!PrimaryUninstallExtensions.Contains(longer.Ext))
                continue;
            if (!longer.Exe.StartsWith(cand.Exe, StringComparison.OrdinalIgnoreCase))
                continue;

            var between = longer.Exe[cand.Exe.Length..].TrimStart();
            if (string.IsNullOrEmpty(between))
                continue;

            // 后继片段若为开关参数（/flag、-flag）、引号参数或新的绝对盘符路径，则不是当前路径的中间目录段；
            // 注意允许目录名中常见的分隔短横线（如 "Example.com - Client\uninstall.exe"）
            var c0 = between[0];
            if (c0 is '/' or '"' or '\'' or '\\')
                continue;
            if (c0 == '-' && (between.Length < 2 || !char.IsWhiteSpace(between[1])))
                continue;
            if (between.Length >= 2 && char.IsAsciiLetter(between[0]) && between[1] == ':')
                continue;

            var firstSlash = between.IndexOf('\\');
            if (firstSlash < 0)
                continue;

            var beforeSlash = between[..firstSlash];
            if (beforeSlash.IndexOfAny(new[] { '/', '=', ':', '"', '\'' }) >= 0 ||
                ContainsCliDashFlag(beforeSlash))
                continue;

            return true;
        }

        return false;
    }

    /// <summary>
    /// 健壮拆分 Windows 卸载命令行：支持引号路径、环境变量展开、含空格/逗号/多点号的未加引号路径（优先真实磁盘存在校验）。
    /// </summary>
    public static bool ParseUninstallCommand(string? rawCommand, out string exe, out string args)
    {
        exe = "";
        args = "";
        if (string.IsNullOrWhiteSpace(rawCommand))
            return false;

        var expanded = Environment.ExpandEnvironmentVariables(rawCommand.Trim()).Trim();
        if (string.IsNullOrWhiteSpace(expanded))
            return false;

        // 1. 显式引号包裹的可执行文件
        if (expanded[0] == '"')
        {
            var endQuote = expanded.IndexOf('"', 1);
            if (endQuote > 1)
            {
                exe = expanded[1..endQuote].Trim();
                args = expanded[(endQuote + 1)..].Trim();
                return !string.IsNullOrEmpty(exe);
            }
            return false;
        }

        // 2. 扫描未加引号的常见可执行扩展名边界（优先匹配磁盘上真实存在的最长路径，修复含逗号/点号+空格目录名拆分失败）
        var candidates = new List<(string Exe, string Args, string Ext)>();
        foreach (var ext in KnownExecutableExtensions)
        {
            var searchFrom = 0;
            while (searchFrom < expanded.Length)
            {
                var idx = expanded.IndexOf(ext, searchFrom, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) break;
                var end = idx + ext.Length;
                if (end == expanded.Length || char.IsWhiteSpace(expanded[end]) ||
                    (expanded[end] == '/' && !expanded.StartsWith(@"\\", StringComparison.Ordinal) && File.Exists(expanded[..end].Trim())))
                {
                    var candExe = expanded[..end].Trim();
                    var candArgs = end < expanded.Length ? expanded[end..].Trim() : "";
                    candidates.Add((candExe, candArgs, ext));
                }
                searchFrom = end;
            }
        }

        if (candidates.Count > 0)
        {
            // 先找磁盘真实存在的最长匹配
            var existing = candidates
                .Where(c => !c.Exe.StartsWith(@"\\", StringComparison.Ordinal) && File.Exists(c.Exe))
                .OrderByDescending(c => c.Exe.Length)
                .FirstOrDefault();
            if (!string.IsNullOrEmpty(existing.Exe))
            {
                exe = existing.Exe;
                args = existing.Args;
                return true;
            }

            // 次优：若是驱动器根路径（如 C:\Program Files\Example.com Client\uninstall.exe /S），
            // 排除后继片段仍属目录中间段的误命中（例如目录名含 .com 且后续存在更长的 .exe/.msi/.bat/.cmd）
            var rootedCandidates = candidates
                .Where(c => c.Exe.Length >= 3 && char.IsAsciiLetter(c.Exe[0]) && c.Exe[1] == ':' && c.Exe[2] == '\\')
                .OrderBy(c => c.Exe.Length)
                .ToList();
            if (rootedCandidates.Count > 0)
            {
                var preferred = rootedCandidates.FirstOrDefault(c => !IsLikelyMidPathCandidate(c, rootedCandidates));
                var chosen = !string.IsNullOrEmpty(preferred.Exe) ? preferred : rootedCandidates[0];
                exe = chosen.Exe;
                args = chosen.Args;
                return true;
            }
        }

        // 3. 裸系统命令（无路径前缀，兼容带或不带 .exe，如 msiexec /X{GUID}、msiexec.exe /I{GUID}、cmd /c ...、powershell.exe ...）
        var firstSpace = expanded.IndexOf(' ');
        var head = firstSpace < 0 ? expanded : expanded[..firstSpace];
        var headBase = head.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? head[..^4] : head;
        if (KnownBareShellCommands.Contains(headBase, StringComparer.OrdinalIgnoreCase))
        {
            exe = head;
            args = firstSpace < 0 ? "" : expanded[(firstSpace + 1)..].Trim();
            return true;
        }

        // 4. 回退至 BCU 解析器
        try
        {
            var parsed = ProcessTools.SeparateArgsFromCommand(expanded);
            exe = (parsed.FileName ?? "").Trim();
            args = (parsed.Arguments ?? "").Trim();
            return !string.IsNullOrEmpty(exe);
        }
        catch
        {
            return false;
        }
    }

    private static bool HasScoopInjectionMetachars(string text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        foreach (var ch in text)
        {
            if ((ch < 0x20 && ch != '\t') ||
                ch is ';' or '|' or '&' or '`' or '#' or '>' or '<' or '\u0085' or '\u2028' or '\u2029')
                return true;
        }

        if (text.Contains("$(", StringComparison.Ordinal) ||
            text.Contains("${", StringComparison.Ordinal) ||
            text.Contains("@(", StringComparison.Ordinal))
            return true;

        return PowerShellEncodedCommandRegex.IsMatch(text);
    }

    private static bool IsSafeScoopUninstallArgs(string? args)
    {
        if (string.IsNullOrWhiteSpace(args))
            return false;

        if (HasScoopInjectionMetachars(args))
            return false;

        var m = SafeScoopArgsRegex.Match(args);
        if (!m.Success)
            return false;

        var scriptPath = m.Groups["script"].Value;
        if (string.IsNullOrWhiteSpace(scriptPath) || scriptPath.Contains("..", StringComparison.Ordinal))
            return false;

        var normScript = scriptPath.Replace('/', '\\');
        if (!normScript.EndsWith(@"\scoop.ps1", StringComparison.OrdinalIgnoreCase))
            return false;

        // 必须位于本机 Scoop 目录树（\scoop\...\scoop.ps1）或标准 shims/bin 子目录，防止任意 Downloads\scoop.ps1 或 UNC 远程脚本伪装
        var hasScoopSegment = normScript.Contains(@"\scoop\", StringComparison.OrdinalIgnoreCase);
        var isShimOrBin = normScript.EndsWith(@"\shims\scoop.ps1", StringComparison.OrdinalIgnoreCase) ||
                          normScript.EndsWith(@"\bin\scoop.ps1", StringComparison.OrdinalIgnoreCase);
        return hasScoopSegment || isShimOrBin;
    }

    private static bool IsPowerShellExecutable(string exe)
    {
        var fileName = Path.GetFileName((exe ?? "").Trim().Trim('"'));
        return fileName.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals("powershell", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals("pwsh", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSafeScoopCommandLine(string? rawCommand)
    {
        if (string.IsNullOrWhiteSpace(rawCommand))
            return false;
        if (!ParseUninstallCommand(rawCommand, out var exe, out var args))
            return false;
        return IsPowerShellExecutable(exe) && IsSafeScoopUninstallArgs(args);
    }

    internal static bool IsScoopUninstallEntry(ApplicationUninstallerEntry entry)
    {
        if (entry == null)
            return false;

        // 传统 Win32 注册表卸载项绝不可借 Scoop 原生辅助白名单绕过安全检查与 Job Object
        if (!string.IsNullOrWhiteSpace(entry.RegistryPath))
            return false;

        var loc = (entry.InstallLocation ?? "").Trim().Replace('/', '\\').TrimEnd('\\');
        var isScoopOrigin =
            loc.Contains(@"\scoop\apps\", StringComparison.OrdinalIgnoreCase) ||
            loc.EndsWith(@"\scoop", StringComparison.OrdinalIgnoreCase) ||
            (entry.RatingId ?? "").StartsWith("Scoop", StringComparison.OrdinalIgnoreCase);
        if (!isScoopOrigin)
            return false;

        if (!IsSafeScoopCommandLine(entry.UninstallString))
            return false;

        if (!string.IsNullOrWhiteSpace(entry.QuietUninstallString) &&
            !IsSafeScoopCommandLine(entry.QuietUninstallString))
            return false;

        return true;
    }

    private static bool IsDangerousPowerShellArgs(string args)
    {
        // 仅放行严格校验通过的正规 Scoop 包管理器脚本 (scoop.ps1 uninstall <pkg>)，拒绝任何注入字符与编码命令
        if (IsSafeScoopUninstallArgs(args))
            return false;

        if (PowerShellEncodedCommandRegex.IsMatch(args))
            return true;

        var mentionsScoop = args.Contains("scoop.ps1", StringComparison.OrdinalIgnoreCase) ||
                            (args.Contains("scoop", StringComparison.OrdinalIgnoreCase) &&
                             args.Contains("uninstall", StringComparison.OrdinalIgnoreCase));
        if (mentionsScoop && HasScoopInjectionMetachars(args))
            return true;

        var deobfuscated = args.Contains('`') ? args.Replace("`", "", StringComparison.Ordinal) : args;
        return DangerousPowerShellDeleteRegex.IsMatch(args) ||
               DangerousPowerShellDeleteRegex.IsMatch(deobfuscated) ||
               DangerousPowerShellDotNetDeleteRegex.IsMatch(args) ||
               DangerousPowerShellDotNetDeleteRegex.IsMatch(deobfuscated);
    }

    public static bool IsDangerousShellDelete(string exe, string args)
    {
        if (string.IsNullOrWhiteSpace(exe) || string.IsNullOrWhiteSpace(args))
            return false;
        var fileName = Path.GetFileName(exe.Trim().Trim('"'));
        var isCmd = fileName.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase) ||
                    fileName.Equals("cmd", StringComparison.OrdinalIgnoreCase);
        if (isCmd)
        {
            var cmdDeobf = args.Contains('^') ? args.Replace("^", "", StringComparison.Ordinal) : args;
            if (DangerousShellDeleteRegex.IsMatch(args) || DangerousShellDeleteRegex.IsMatch(cmdDeobf))
                return true;

            // 拦截通过 cmd /c 嵌套调用 powershell/pwsh 执行编码命令或强制删除的绕过手法
            var psMatch = CmdInvokesPowerShellRegex.Match(cmdDeobf);
            if (psMatch.Success)
            {
                var nestedArgs = cmdDeobf[(psMatch.Index + psMatch.Length)..].Trim();
                if (!string.IsNullOrEmpty(nestedArgs) && IsDangerousPowerShellArgs(nestedArgs))
                    return true;
            }
            return false;
        }

        if (IsPowerShellExecutable(exe))
            return IsDangerousPowerShellArgs(args);

        return false;
    }

    public static string BuildUninstallArguments(string exe, string args, UninstallerType kind, bool silent)
    {
        var result = (args ?? "").Trim();
        var fileName = Path.GetFileName((exe ?? "").Trim().Trim('"'));
        var isRealMsiExec = fileName.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase) ||
                            fileName.Equals("msiexec", StringComparison.OrdinalIgnoreCase);

        if (isRealMsiExec)
        {
            // 确保 /I{GUID} 或 /I "{GUID}" 转为 /X，且不重复追加 /q* 参数
            result = MsiInstallToUninstallRegex.Replace(result, "$1/X$2");
            if (silent && !MsiQuietFlagRegex.IsMatch(result))
                result = (result + " /qn").Trim();
            if (silent) result = SuppressReboot(result);
            return result;
        }

        if (kind == UninstallerType.Msiexec)
        {
            // WiX Burn 引导包（如 Package Cache\{GUID}\vcredist.exe /uninstall）仅认 /quiet，不认 /qn！
            if (silent && !MsiQuietFlagRegex.IsMatch(result))
                result = (result + " /quiet").Trim();
            if (silent) result = SuppressReboot(result);
            return result;
        }

        if (!silent)
            return result;

        if (kind == UninstallerType.Nsis && !NsisQuietFlagRegex.IsMatch(result))
        {
            // NSIS 规定 _?= 必须位于命令行最末尾，因此 /S 必须插在 _?= 之前！
            var nsisDirIdx = result.IndexOf("_?=", StringComparison.OrdinalIgnoreCase);
            if (nsisDirIdx >= 0)
            {
                var before = result[..nsisDirIdx].TrimEnd();
                var after = result[nsisDirIdx..];
                result = string.IsNullOrEmpty(before) ? $"/S {after}" : $"{before} /S {after}";
            }
            else
            {
                result = (result + " /S").Trim();
            }
        }
        else if (kind == UninstallerType.InnoSetup)
        {
            if (!InnoQuietFlagRegex.IsMatch(result))
                result = (result + " /VERYSILENT /SUPPRESSMSGBOXES").Trim();
            result = SuppressReboot(result, "/NORESTART");
        }
        else if (fileName.Equals("update.exe", StringComparison.OrdinalIgnoreCase) &&
                 result.Contains("--uninstall", StringComparison.OrdinalIgnoreCase) &&
                 !SquirrelQuietFlagRegex.IsMatch(result))
        {
            result = (result + " -s").Trim();
        }

        return result;
    }

    private static string SuppressReboot(string args, string option = "/norestart") =>
        Regex.IsMatch(args, @"(?:^|\s)[/-]norestart(?=\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            ? args : (args + " " + option).Trim();

    internal static (bool Ok, bool TimedOut, bool Uncertain, string Message) ClassifyCompletedExit(
        UninstallerType kind, int exitCode)
    {
        // A completed helper does not imply that the client or package manager has stopped.
        if (exitCode == 1460 && kind is UninstallerType.StoreApp or UninstallerType.Steam)
            return (false, true, true, "辅助器超时，客户端可能仍在处理，已停止批量操作");
        if (exitCode == 1641)
            return (false, false, true, "卸载程序已启动系统重启，请在重启后核实结果");
        if (exitCode == 3010 && kind == UninstallerType.Msiexec)
            return (true, false, false, "需重启后核实结果，已暂停该项清理");
        return (exitCode == 0, false, false, "");
    }

    private UninstallAppResultDto ExecuteSingleUninstaller(
        string appId,
        ApplicationUninstallerEntry entry,
        UninstallPlanDto plan,
        bool allowReal,
        string backupPath,
        IReadOnlyList<ApplicationUninstallerEntry> allSnapshot,
        CancellationToken ct)
    {
        try
        {
            if (ct.IsCancellationRequested)
                return new UninstallAppResultDto { AppId = appId, AppName = entry.DisplayName, BackupPath = backupPath, Error = "已取消卸载" };
            if (plan.UseTrash)
            {
                var simple = ExecuteSafeSimpleDelete(appId, entry, allowReal, backupPath, allSnapshot, plan.TreeObservation);
                AuditLogService.WriteAudit("uninstall", new
                {
                    appId, appName = entry.DisplayName, kind = entry.UninstallerKind.ToString(),
                    silent = false, command = "[RollbackTrash]", ok = simple.Ok, exitCode = simple.ExitCode,
                    backupPath = simple.BackupPath, error = simple.Error
                });
                return simple;
            }

            if (string.IsNullOrEmpty(plan.ExecutableObservation))
                return new UninstallAppResultDto { AppId = appId, AppName = entry.DisplayName, BackupPath = backupPath,
                    Error = "缺少卸载程序的文件校验信息，请重新扫描" };
            var run = JobProcessRunner.RunAndWaitTree(plan.Executable, plan.Arguments, TimeSpan.FromMinutes(30),
                allowElevation: true, cancellationToken: ct, expectedExecutable: plan.ExecutableObservation);
            UninstallAppResultDto finalRes;
            if (!run.Launched)
            {
                var launchErr = run.Cancelled
                    ? (run.LastWin32Error == 1223 ? "用户取消了 UAC 管理员提权请求" : "已取消启动卸载程序")
                    : $"卸载程序启动失败（Win32 错误 {run.LastWin32Error}）";
                finalRes = new UninstallAppResultDto { AppId = appId, AppName = entry.DisplayName, Ok = false, BackupPath = backupPath, Error = launchErr };
            }
            else if (run.Cancelled)
            {
                finalRes = new UninstallAppResultDto { AppId = appId, AppName = entry.DisplayName, Ok = false, BackupPath = backupPath, Error = "已停止等待卸载器（若卸载窗口仍在运行请手动完成）" };
            }
            else if (run.TimedOut)
            {
                finalRes = new UninstallAppResultDto { AppId = appId, AppName = entry.DisplayName, Ok = false, TimedOut = true, BackupPath = backupPath, Error = "卸载等待超时（30分钟，进程未强杀）" };
            }
            else if (!run.Completed)
            {
                finalRes = new UninstallAppResultDto { AppId = appId, AppName = entry.DisplayName, Ok = false, BackupPath = backupPath, Error = "无法确认卸载进程已结束，已停止后续清理" };
            }
            else
            {
                // MSI / Burn 3010 = 卸载成功但需要重启
                var completion = ClassifyCompletedExit(entry.UninstallerKind, run.ExitCode);
                var isHklm = !string.IsNullOrWhiteSpace(entry.RegistryPath) &&
                             entry.RegistryPath.StartsWith("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase);
                var exitErr = completion.Ok || completion.Uncertain
                    ? completion.Message
                    : (!IsElevated() && isHklm
                        ? $"卸载程序退出码 {run.ExitCode}（该应用为系统级安装，建议以管理员身份运行 OpenUninstall 后重试）"
                        : $"卸载程序退出码 {run.ExitCode}");
                finalRes = new UninstallAppResultDto
                {
                    AppId = appId,
                    AppName = entry.DisplayName,
                    Ok = completion.Ok,
                    TimedOut = completion.TimedOut,
                    ExecutionUncertain = completion.Uncertain,
                    ExitCode = run.ExitCode,
                    BackupPath = backupPath,
                    Error = exitErr
                };
            }

            finalRes = finalRes with { ExecutionUncertain = finalRes.ExecutionUncertain || (run.Launched && !run.Completed) };
            AuditLogService.WriteAudit("uninstall", new
            {
                appId,
                appName = entry.DisplayName,
                kind = entry.UninstallerKind.ToString(),
                silent = plan.Silent,
                command = Path.GetFileName(plan.Executable),
                ok = finalRes.Ok,
                exitCode = finalRes.ExitCode,
                timedOut = finalRes.TimedOut,
                cancelled = run.Cancelled,
                executionUncertain = finalRes.ExecutionUncertain,
                backupPath = finalRes.BackupPath,
                error = finalRes.Error
            });
            return finalRes;
        }
        catch (Exception ex)
        {
            return new UninstallAppResultDto
            {
                AppId = appId,
                AppName = entry.DisplayName,
                Ok = false,
                BackupPath = backupPath,
                Error = ex.Message
            };
        }
    }

    /// <summary>
    /// 彻底替代 BCU 危险的 cmd.exe /C del /F /S /Q：
    /// 便携软件 / 孤立目录卸载必须通过 SafetyGate + 共享目录检测 + RollbackTrashService 可回滚移入回收站。
    /// </summary>
    private static UninstallAppResultDto ExecuteSafeSimpleDelete(
        string appId,
        ApplicationUninstallerEntry entry,
        bool allowReal,
        string backupPath,
        IReadOnlyList<ApplicationUninstallerEntry> allSnapshot,
        string treeObservation)
    {
        var canon = SafetyGate.CanonicalizePath(entry.InstallLocation);
        if (!SafetyGate.IsLiteralAbsolutePath(entry.InstallLocation) || string.IsNullOrEmpty(canon) || !Directory.Exists(canon))
        {
            return new UninstallAppResultDto
            {
                AppId = appId,
                AppName = entry.DisplayName,
                Ok = false,
                BackupPath = backupPath,
                Error = "无独立卸载器且未找到有效安装目录"
            };
        }

        var verdict = SafetyGate.CheckPath(canon, allowReal);
        if (!verdict.Allowed)
        {
            return new UninstallAppResultDto
            {
                AppId = appId,
                AppName = entry.DisplayName,
                Ok = false,
                BackupPath = backupPath,
                Error = "安全闸门拒绝直接删除安装目录：" + verdict.Reason
            };
        }

        var otherRoots = CollectOtherInstalledRoots(allSnapshot, new[] { entry });
        if (IsSharedOrAncestorOfInstalledApp(canon, otherRoots, out var conflictApp))
        {
            return new UninstallAppResultDto
            {
                AppId = appId,
                AppName = entry.DisplayName,
                Ok = false,
                BackupPath = backupPath,
                Error = $"安全拦截：目录 {canon} 与其他已安装程序（{conflictApp}）共享或包含其目录，已阻止删除"
            };
        }

        // 提权前置检查：若存在注册表卸载键且当前权限无法写删该键（常见于非提权态卸载 HKLM 应用），先中止以防半截卸载！
        if (!string.IsNullOrWhiteSpace(entry.RegistryPath))
        {
            var canWriteReg = false;
            try
            {
                using var testReg = RegBackupService.OpenKey(entry.RegistryPath, writable: true);
                var before = RegBackupService.ReadBackupFile(backupPath);
                canWriteReg = testReg != null && before is { Format: 3, View: "Registry64" } &&
                    string.Equals(SafetyGate.NormalizeRegKey(entry.RegistryPath), SafetyGate.NormalizeRegKey(before.RootKey),
                        StringComparison.OrdinalIgnoreCase) &&
                    RegBackupService.ObserveKey(entry.RegistryPath) == Fingerprint.Json(before.Keys);
            }
            catch
            {
                canWriteReg = false;
            }

            if (!canWriteReg)
            {
                return new UninstallAppResultDto
                {
                    AppId = appId,
                    AppName = entry.DisplayName,
                    Ok = false,
                    BackupPath = backupPath,
                    Error = "注册表卸载项不可写、状态变化或备份无法核对，已中止目录回收"
                };
            }
        }

        var journal = new RecoveryJournal(entry.DisplayName);
        var ok = journal.Move(canon, 1, true, allowReal, out var hasBackup, treeObservation);
        var regErr = "";
        if (ok && !string.IsNullOrWhiteSpace(entry.RegistryPath))
        {
            // Also include the exact ARP key in this batch. A restart can then
            // recover the entire safe-delete operation from a single record.
            try
            {
                if (!journal.RemoveKey(entry.RegistryPath, 2, entry.DisplayName, allowReal, existingBackup: backupPath))
                {
                    ok = false;
                    regErr = "注册表项发生变化或不能删除，已保留原键";
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AuditLogService.WriteCrash("SimpleDelete.RegistryJournal", ex);
                return new UninstallAppResultDto { AppId = appId, AppName = entry.DisplayName,
                    ExecutionUncertain = true, BackupPath = journal.ManifestPath,
                    Error = "无法确认注册表事务或清单状态，请先在恢复中心检查中断批次" };
            }
        }
        journal.Finish();
        if (hasBackup && regErr.Length > 0)
        {
            var undo = RollbackTrashService.RestoreBatch(journal.ManifestPath, true, allowReal);
            regErr += undo.Ok ? "，原目录已还原" : "，目录备份已保留，请检查恢复中心";
        }
        var manifestPath = hasBackup ? journal.ManifestPath : "";

        return new UninstallAppResultDto
        {
            AppId = appId,
            AppName = entry.DisplayName,
            Ok = ok,
            ExitCode = ok ? 0 : 1,
            BackupPath = string.IsNullOrEmpty(manifestPath) ? backupPath : manifestPath,
            Error = ok ? "" : (!string.IsNullOrEmpty(regErr)
                ? regErr
                : (string.IsNullOrEmpty(manifestPath) ? "目录内容变化、被占用或无权限，未修改原目录" : "目录回收未完成，请检查恢复中心的清单"))
        };
    }

    private static List<(string RootPath, string AppName)> CollectOtherInstalledRoots(
        IEnumerable<ApplicationUninstallerEntry> allEntries,
        IEnumerable<ApplicationUninstallerEntry> excludedTargets)
    {
        var excludedIds = new HashSet<string>(excludedTargets.Select(ComputeEntryId), StringComparer.Ordinal);
        var excludedRegPaths = new HashSet<string>(
            excludedTargets.Select(t => SafetyGate.NormalizeRegKey(t.RegistryPath)).Where(s => !string.IsNullOrEmpty(s)),
            StringComparer.OrdinalIgnoreCase);

        var roots = new List<(string RootPath, string AppName)>();
        foreach (var e in allEntries)
        {
            if (excludedIds.Contains(ComputeEntryId(e)))
                continue;
            var eReg = SafetyGate.NormalizeRegKey(e.RegistryPath);
            if (!string.IsNullOrEmpty(eReg) && excludedRegPaths.Contains(eReg))
                continue;

            var loc = SafetyGate.CanonicalizePath(e.InstallLocation);
            if (!string.IsNullOrEmpty(loc))
                roots.Add((loc, e.DisplayName));

            var uloc = SafetyGate.CanonicalizePath(e.UninstallerLocation);
            if (!string.IsNullOrEmpty(uloc) && !uloc.Equals(loc, StringComparison.OrdinalIgnoreCase))
                roots.Add((uloc, e.DisplayName));
        }
        return roots;
    }

    internal static bool IsSharedOrAncestorOfInstalledApp(
        string candidateDir,
        IReadOnlyList<(string RootPath, string AppName)> otherRoots,
        out string conflictApp)
    {
        conflictApp = "";
        if (string.IsNullOrEmpty(candidateDir))
            return false;

        foreach (var (otherRoot, appName) in otherRoots)
        {
            // 如果候选删除目录等于或包含另一个已安装程序的目录（例如 D:\Steam 包含 D:\Steam\steamapps\common\Terraria，或 C:\Python312 被多个组件共享）
            if (SafetyGate.PathHasPrefix(otherRoot, candidateDir) || SafetyGate.PathHasPrefix(candidateDir, otherRoot))
            {
                conflictApp = string.IsNullOrWhiteSpace(appName) ? otherRoot : appName;
                return true;
            }
        }
        return false;
    }

    private List<JunkItemDto> ScanJunkInternal(
        IEnumerable<ApplicationUninstallerEntry> targets,
        bool targetWasJustUninstalled,
        IReadOnlyList<ApplicationUninstallerEntry>? relatedLiveApps,
        Action<ProgressEventDto>? onProgress,
        InventoryRead snapshot)
    {
        var targetList = targets.ToList();
        if (targetList.Count == 0)
            return new List<JunkItemDto>();

        var allSnapshot = snapshot.Entries.ToList();

        var installedById = new HashSet<string>(allSnapshot.Select(ComputeEntryId), StringComparer.Ordinal);
        var otherInstalledRoots = CollectOtherInstalledRoots(allSnapshot, targetList);

        // 识别哪些目标程序当前仍然处于已安装状态（覆盖 Win32 注册表程序以及 Store/Steam/Scoop/Oculus/便携程序！）
        var liveInstallDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var liveRegKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var anyTargetStillInstalled = false;

        void RegisterLiveApp(ApplicationUninstallerEntry app)
        {
            anyTargetStillInstalled = true;
            var loc = SafetyGate.CanonicalizePath(app.InstallLocation);
            if (!string.IsNullOrEmpty(loc))
                liveInstallDirs.Add(loc);

            var uloc = SafetyGate.CanonicalizePath(app.UninstallerLocation);
            if (!string.IsNullOrEmpty(uloc) && SafetyGate.CheckPath(uloc, allowReal: true).Allowed)
                liveInstallDirs.Add(uloc);

            var reg = SafetyGate.NormalizeRegKey(app.RegistryPath);
            if (!string.IsNullOrEmpty(reg))
                liveRegKeys.Add(reg);
        }

        if (!targetWasJustUninstalled)
        {
            foreach (var t in targetList)
            {
                var inSnapshot = installedById.Contains(ComputeEntryId(t));
                var regAlive = !string.IsNullOrWhiteSpace(t.RegistryPath) &&
                    (!RegBackupService.TryKeyExists(t.RegistryPath, out var exists) || exists);
                var dirAlive = !t.IsRegistered && !string.IsNullOrWhiteSpace(t.InstallLocation) && Directory.Exists(t.InstallLocation);
                var stillInstalled = inSnapshot || regAlive || dirAlive || (t.IsRegistered && string.IsNullOrWhiteSpace(t.RegistryPath));
                if (!stillInstalled) continue;
                RegisterLiveApp(t);
            }
        }

        if (relatedLiveApps != null)
        {
            foreach (var live in relatedLiveApps)
                RegisterLiveApp(live);
        }

        _junkScanLock.Wait();
        try
        {
            var bcuResults = JunkManager.FindJunk(targetList, allSnapshot, progress =>
            {
                onProgress?.Invoke(new ProgressEventDto
                {
                    Channel = "scanJunk",
                    Stage = "scanning",
                    Message = $"深度扫描：{progress.Message} {progress.Inner?.Message}".Trim(),
                    Current = progress.CurrentCount,
                    Total = Math.Max(1, progress.TotalCount)
                });
            }).ToList();

            var dtos = new List<JunkItemDto>();
            var newJunkById = new Dictionary<string, IJunkResult>(StringComparer.Ordinal);
            var newJunkDtoById = new Dictionary<string, JunkItemDto>(StringComparer.Ordinal);
            var byLocation = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            void Add(JunkItemDto item, string key, IJunkResult? raw = null)
            {
                if (byLocation.TryGetValue(key, out var index))
                {
                    dtos[index] = MergeEvidence(dtos[index], item);
                    return;
                }
                byLocation.Add(key, dtos.Count);
                if (raw != null) newJunkById[item.Id] = raw;
                dtos.Add(item);
            }

            // An install path can contain user data, even after the vendor's
            // uninstaller returned success. It always requires a separate choice.
            foreach (var t in targetList)
            {
                if (!SafetyGate.IsLiteralAbsolutePath(t.InstallLocation)) continue;
                var canon = SafetyGate.CanonicalizePath(t.InstallLocation);
                if (string.IsNullOrEmpty(canon) || !Directory.Exists(canon)) continue;
                if (anyTargetStillInstalled || liveInstallDirs.Any(live =>
                        SafetyGate.PathHasPrefix(canon, live) || SafetyGate.PathHasPrefix(live, canon))) continue;

                var v = SafetyGate.CheckPath(canon, allowReal: true);
                if (IsSharedOrAncestorOfInstalledApp(canon, otherInstalledRoots, out var owner))
                    v = new(false, $"与其他已安装的程序（{owner}）共享目录");
                Add(new JunkItemDto
                {
                    Id = "junk_" + Guid.NewGuid().ToString("N"),
                    AppId = ComputeEntryId(t), AppName = t.DisplayName,
                    Kind = "dir", KindLabel = "安装目录", Path = canon,
                    Detail = "安装位置仍有内容，请先检查个人文件和存档",
                    SizeKb = v.Allowed ? RollbackTrashService.CalcDirectorySizeKb(canon) : -1,
                    Confidence = v.Allowed ? "questionable" : "bad",
                    ConfidenceLabel = v.Allowed ? "需确认" : "已保护",
                    ConfidenceScore = v.Allowed ? 0 : -10,
                    Reasons = new() { "安装路径不能单独证明全部内容归属" },
                    SafetyAllowed = v.Allowed, SafetyReason = v.Reason, DefaultChecked = false
                }, "dir|" + canon, new FileSystemJunk(new DirectoryInfo(canon), t, null));
            }

            // 2. 映射 BCUninstaller 全部深度残留结果（叠加共享目录校验 + 活动程序保护 + COM/服务/厂商根键防护）
            var otherPublishers = new HashSet<string>(
                allSnapshot
                    .Where(e => !targetList.Any(t => ComputeEntryId(t) == ComputeEntryId(e)))
                    .Select(e => (e.Publisher ?? "").Trim())
                    .Where(p => p.Length >= 3),
                StringComparer.OrdinalIgnoreCase);

            // Keep the startup node (and its original command) as the raw record,
            // even when a generic scanner reported this same file/value first.
            foreach (var r in bcuResults.OrderByDescending(result => result is StartupJunkNode))
            {
                var dto = MapJunkDto(r, otherInstalledRoots, otherPublishers, liveInstallDirs, liveRegKeys, anyTargetStillInstalled, out var dedupeKey);
                if (dto != null) Add(dto, dedupeKey, r);
            }

            var ownership = new LiveOwnership(allSnapshot);
            for (var index = 0; index < dtos.Count; index++)
            {
                var dto = dtos[index] with { RequiresDriveScan = snapshot.ScanDrives };
                var raw = newJunkById.GetValueOrDefault(dto.Id);
                var reason = snapshot.Incomplete.Count != 0 || allSnapshot.Count == 0
                    ? "部分软件来源未能完整读取，无法确认残留归属，请重新扫描"
                    : ownership.Reject(dto, raw, allowReal: true);
                if (reason != null) dto = Protected(dto, reason);
                else
                {
                    // A free-text lookup has no verified uninstall event. The
                    // caller can still explicitly select individually reviewed items.
                    if (relatedLiveApps != null) dto = dto with { DefaultChecked = false };
                    dto = Observe(dto, raw);
                }
                dtos[index] = dto;
            }
            ProtectContainers(dtos, newJunkById);
            foreach (var dto in dtos) newJunkDtoById.Add(dto.Id, dto);

            // 原子替换内存残留缓存
            lock (_stateLock)
            {
                _junkById.Clear();
                _junkDtoById.Clear();
                foreach (var kv in newJunkById) _junkById[kv.Key] = kv.Value;
                foreach (var kv in newJunkDtoById) _junkDtoById[kv.Key] = kv.Value;
            }

            dtos.Sort((a, b) =>
            {
                var safeCmp = b.SafetyAllowed.CompareTo(a.SafetyAllowed);
                if (safeCmp != 0) return safeCmp;
                var cmp = b.ConfidenceScore.CompareTo(a.ConfidenceScore);
                return cmp != 0 ? cmp : b.SizeKb.CompareTo(a.SizeKb);
            });

            onProgress?.Invoke(new ProgressEventDto
            {
                Channel = "scanJunk",
                Stage = "done",
                Message = $"残留扫描完成，共发现 {dtos.Count} 项",
                Current = dtos.Count,
                Total = dtos.Count
            });

            return dtos;
        }
        finally
        {
            _junkScanLock.Release();
        }
    }

    private static bool ComTargetFileExists(string? rawSpec)
    {
        if (string.IsNullOrWhiteSpace(rawSpec))
            return false;

        var expanded = Environment.ExpandEnvironmentVariables(rawSpec.Trim()).Trim('"').Trim();
        if (string.IsNullOrWhiteSpace(expanded))
            return false;

        // 裸系统 DLL/EXE 名称（如 mscoree.dll / ole32.dll / shell32.dll）需检查 System32 与 SysWOW64
        if (!expanded.Contains('\\') && !expanded.Contains('/'))
        {
            var sys32 = Path.Combine(Environment.SystemDirectory, expanded);
            if (File.Exists(sys32)) return true;
            var sysWow = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), expanded);
            if (File.Exists(sysWow)) return true;
            return false;
        }

        var canon = SafetyGate.CanonicalizePath(expanded);
        if (!string.IsNullOrEmpty(canon) && File.Exists(canon))
            return true;

        if (ParseUninstallCommand(expanded, out var exe, out _))
        {
            var exeCanon = SafetyGate.CanonicalizePath(exe);
            if (!string.IsNullOrEmpty(exeCanon) && File.Exists(exeCanon))
                return true;
        }

        return false;
    }

    private static bool IsLiveComClsidKey(string normRegPath)
    {
        try
        {
            // BCU emits the precise server/TypeLib leaf, not a whole GUID branch.
            var isServer = normRegPath.Contains(@"\CLSID\{", StringComparison.OrdinalIgnoreCase) &&
                normRegPath.EndsWith(@"\InprocServer32", StringComparison.OrdinalIgnoreCase);
            var isLibrary = normRegPath.Contains(@"\TypeLib\{", StringComparison.OrdinalIgnoreCase) &&
                (normRegPath.EndsWith(@"\win32", StringComparison.OrdinalIgnoreCase) ||
                 normRegPath.EndsWith(@"\win64", StringComparison.OrdinalIgnoreCase));
            if (isServer || isLibrary)
            {
                using var leaf = RegBackupService.OpenKey(normRegPath, writable: false);
                if (leaf == null || leaf.SubKeyCount != 0 || leaf.GetValue(null) is not string target) return true;
                target = target.Trim().Trim('"');
                if (!SafetyGate.IsLiteralAbsolutePath(target) ||
                    !SafetyGate.TryResolveFinalPath(target, out var actual) ||
                    !string.Equals(SafetyGate.CanonicalizePath(target), actual, StringComparison.OrdinalIgnoreCase))
                    return true;
                try { _ = File.GetAttributes(target); return true; }
                catch (FileNotFoundException) { return false; }
                catch (DirectoryNotFoundException) { return false; }
            }
            if (normRegPath.Contains(@"\CLSID\{", StringComparison.OrdinalIgnoreCase))
            {
                string[] serverSubs = { @"\InprocServer32", @"\InprocServer", @"\LocalServer32", @"\LocalServer", @"\InprocHandler32", @"\InprocHandler" };
                foreach (var sub in serverSubs)
                {
                    using var k = RegBackupService.OpenKey(normRegPath + sub, writable: false);
                    var val = k?.GetValue(null) as string;
                    if (ComTargetFileExists(val))
                        return true;
                }
                return false;
            }

            // TypeLib：检查任意版本与任意区域 LCID 下的 win32 或 win64 指向文件是否仍存在
            if (normRegPath.Contains(@"\TypeLib\{", StringComparison.OrdinalIgnoreCase))
            {
                using var tlKey = RegBackupService.OpenKey(normRegPath, writable: false);
                if (tlKey != null)
                {
                    foreach (var ver in tlKey.GetSubKeyNames())
                    {
                        using var verKey = tlKey.OpenSubKey(ver);
                        if (verKey == null) continue;
                        foreach (var lcid in verKey.GetSubKeyNames())
                        {
                            foreach (var arch in new[] { "win64", "win32" })
                            {
                                using var fKey = verKey.OpenSubKey($@"{lcid}\{arch}");
                                if (ComTargetFileExists(fKey?.GetValue(null) as string))
                                    return true;
                            }
                        }
                    }
                }
                return false;
            }

            // ProgID：检查 CLSID 子键或 CurVer 指向的版本化 ProgID 是否对应活动文件
            if (IsClassesRegistryPath(normRegPath))
            {
                using var progClsid = RegBackupService.OpenKey(normRegPath + @"\CLSID", writable: false);
                var guid = (progClsid?.GetValue(null) as string)?.Trim();
                if (!string.IsNullOrWhiteSpace(guid) && guid.StartsWith('{'))
                {
                    if (IsLiveComClsidKey($@"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\CLSID\{guid}") ||
                        IsLiveComClsidKey($@"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\WOW6432Node\CLSID\{guid}") ||
                        IsLiveComClsidKey($@"HKEY_CURRENT_USER\SOFTWARE\Classes\CLSID\{guid}") ||
                        IsLiveComClsidKey($@"HKEY_CURRENT_USER\SOFTWARE\Classes\WOW6432Node\CLSID\{guid}"))
                        return true;
                }

                using var curVerKey = RegBackupService.OpenKey(normRegPath + @"\CurVer", writable: false);
                var curVerProgId = (curVerKey?.GetValue(null) as string)?.Trim();
                if (!string.IsNullOrWhiteSpace(curVerProgId) && !curVerProgId.Contains('\\'))
                {
                    foreach (var clsRoot in new[] { @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\", @"HKEY_CURRENT_USER\SOFTWARE\Classes\" })
                    {
                        using var cvClsid = RegBackupService.OpenKey(clsRoot + curVerProgId + @"\CLSID", writable: false);
                        var cvGuid = (cvClsid?.GetValue(null) as string)?.Trim();
                        if (!string.IsNullOrWhiteSpace(cvGuid) && cvGuid.StartsWith('{'))
                        {
                            if (IsLiveComClsidKey($@"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\CLSID\{cvGuid}") ||
                                IsLiveComClsidKey($@"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\WOW6432Node\CLSID\{cvGuid}") ||
                                IsLiveComClsidKey($@"HKEY_CURRENT_USER\SOFTWARE\Classes\CLSID\{cvGuid}") ||
                                IsLiveComClsidKey($@"HKEY_CURRENT_USER\SOFTWARE\Classes\WOW6432Node\CLSID\{cvGuid}"))
                                return true;
                        }
                    }
                }
            }
        }
        catch
        {
            return true; // 未能核实 COM 归属时禁止自动删除
        }
        return false;
    }

    private static bool IsSharedVendorRootRegistryKey(string normRegPath, HashSet<string> otherPublishers, out string reason)
    {
        reason = "";
        if (!SafetyGate.TryGetTopLevelSoftwareVendor(normRegPath, out var vendor))
            return false;

        try
        {
            using var key = RegBackupService.OpenKey(normRegPath, writable: false);
            if (key != null)
            {
                var subs = key.GetSubKeyNames();
                if (subs.Length >= 2)
                {
                    reason = $"厂商一级根键（{vendor}）下含 {subs.Length} 个子程序配置，禁止整树删除";
                    return true;
                }
            }
        }
        catch
        {
            reason = $"无法完整检查厂商根键（{vendor}）子项，已自动保护";
            return true;
        }

        if (otherPublishers.Any(p =>
            p.Equals(vendor, StringComparison.OrdinalIgnoreCase) ||
            (vendor.Length >= 4 && p.Contains(vendor, StringComparison.OrdinalIgnoreCase))))
        {
            reason = $"机器上仍有同一厂商（{vendor}）的其他已装软件，禁止整树删除厂商根键";
            return true;
        }

        return false;
    }

    private static bool IsClassesRegistryPath(string normRegPath)
    {
        return normRegPath.StartsWith(@"HKEY_LOCAL_MACHINE\SOFTWARE\CLASSES\", StringComparison.OrdinalIgnoreCase) ||
               normRegPath.StartsWith(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432NODE\CLASSES\", StringComparison.OrdinalIgnoreCase) ||
               normRegPath.StartsWith(@"HKEY_CURRENT_USER\SOFTWARE\CLASSES\", StringComparison.OrdinalIgnoreCase) ||
               normRegPath.StartsWith(@"HKEY_CURRENT_USER\SOFTWARE\WOW6432NODE\CLASSES\", StringComparison.OrdinalIgnoreCase) ||
               normRegPath.StartsWith(@"HKEY_CLASSES_ROOT\", StringComparison.OrdinalIgnoreCase);
    }

    private static JunkItemDto? MapJunkDto(
        IJunkResult r,
        IReadOnlyList<(string RootPath, string AppName)> otherInstalledRoots,
        HashSet<string> otherPublishers,
        HashSet<string> liveInstallDirs,
        HashSet<string> liveRegKeys,
        bool anyTargetStillInstalled,
        out string dedupeKey)
    {
        dedupeKey = "";
        var jid = "junk_" + Guid.NewGuid().ToString("N");
        var confLevel = r.Confidence.GetConfidence();
        var confScore = r.Confidence.GetRawConfidence();
        var (confKey, confLabel) = confLevel switch
        {
            ConfidenceLevel.VeryGood => ("veryGood", "极高置信"),
            ConfidenceLevel.Good => ("good", "高置信"),
            ConfidenceLevel.Questionable => ("questionable", "需确认"),
            ConfidenceLevel.Bad => ("bad", "高风险"),
            _ => ("questionable", "需确认")
        };

        var reasons = r.Confidence.ConfidenceParts
            .Where(p => !string.IsNullOrWhiteSpace(p.Reason))
            .Select(p => p.Reason!)
            .Distinct()
            .ToList();
        var sourceCat = r.Source?.CategoryName ?? "深度扫描";
        var detail = reasons.Count > 0 ? $"{sourceCat} · {string.Join("；", reasons.Take(2))}" : sourceCat;

        string kind, kindLabel, path, valueName = "";
        long sizeKb = -1;
        SafetyVerdict safety;
        var stillInstalledTarget = anyTargetStillInstalled || liveInstallDirs.Count > 0 || liveRegKeys.Count > 0;

        if (r is FileSystemJunk fsj && fsj.Path != null)
        {
            if (!SafetyGate.IsLiteralAbsolutePath(fsj.Path.FullName)) return null;
            var canon = SafetyGate.CanonicalizePath(fsj.Path.FullName);
            if (string.IsNullOrEmpty(canon)) return null;
            var isDir = fsj.Path is DirectoryInfo || Directory.Exists(canon);
            if (!isDir && !File.Exists(canon)) return null;

            kind = isDir ? "dir" : "file";
            kindLabel = isDir ? "目录" : (canon.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? "快捷方式" : "文件");
            path = canon;
            if (isDir)
            {
                sizeKb = RollbackTrashService.CalcDirectorySizeKb(canon);
            }
            else
            {
                try
                {
                    sizeKb = SafetyGate.IsReparsePoint(canon) ? 0 : ((new FileInfo(canon).Length + 1023) / 1024);
                }
                catch
                {
                    return null; // 并发消失或失效符号链接安全跳过，绝不中断整个残留扫描
                }
            }
            safety = SafetyGate.CheckPath(canon, allowReal: true);

            // 保护尚未卸载的自身活动安装目录
            if (safety.Allowed && liveInstallDirs.Any(live => SafetyGate.PathHasPrefix(canon, live) || SafetyGate.PathHasPrefix(live, canon)))
            {
                safety = new SafetyVerdict(false, "目标程序尚未卸载，已保护其活动安装目录");
            }
            // 保护其他已安装程序共享或嵌套的目录（如 D:\Steam 包含 Steam 游戏目录）
            else if (safety.Allowed && IsSharedOrAncestorOfInstalledApp(canon, otherInstalledRoots, out var conflictApp))
            {
                safety = new SafetyVerdict(false, $"包含或共享其他已安装程序（{conflictApp}）");
            }

            dedupeKey = $"{kind}|{canon}";
        }
        else if (r is RegistryValueJunk rvj)
        {
            kind = "regValue";
            kindLabel = "注册表值";
            path = SafetyGate.NormalizeRegKey(rvj.FullRegKeyPath);
            valueName = rvj.ValueName ?? "";
            safety = SafetyGate.CheckRegistryValue(path, valueName, allowReal: true);
            if (safety.Allowed && liveRegKeys.Any(live => SafetyGate.PathHasPrefix(path, live)))
                safety = new SafetyVerdict(false, "目标程序尚未卸载，已保护其活动注册表卸载键");
            dedupeKey = $"regValue|{path}\0{valueName}";
        }
        else if (r is RegistryKeyJunk rkj)
        {
            kind = "regKey";
            kindLabel = "注册表键";
            path = SafetyGate.NormalizeRegKey(rkj.FullRegKeyPath);
            safety = SafetyGate.CheckRegistryKey(path, allowReal: true);
            if (safety.Allowed && liveRegKeys.Any(live => SafetyGate.PathHasPrefix(path, live) || SafetyGate.PathHasPrefix(live, path)))
                safety = new SafetyVerdict(false, "目标程序尚未卸载，已保护其活动注册表卸载键");
            else if (safety.Allowed && IsLiveComClsidKey(path))
                safety = new SafetyVerdict(false, "该 COM/TypeLib/ProgID 指向的 DLL/EXE 仍存在于磁盘，禁止误删以防破坏系统或关联程序");
            else if (safety.Allowed && IsSharedVendorRootRegistryKey(path, otherPublishers, out var vendorReason))
                safety = new SafetyVerdict(false, vendorReason);
            dedupeKey = $"regKey|{path}";
        }
        else if (r is StartupJunkNode sjn)
        {
            kind = "startup";
            if (sjn.Entry is ServiceEntry)
            {
                kindLabel = "系统服务";
                path = sjn.GetDisplayName();
                detail = "Windows 系统/驱动服务（防蓝屏红线：禁止在此删除服务）";
                safety = new SafetyVerdict(false, "Windows 服务位于 HKLM\\SYSTEM，禁止通过残留清理删除以防蓝屏或断网");
            }
            else if (sjn.Entry is StartupEntry se && !se.Disabled)
            {
                kindLabel = "启动项";
                if (!se.IsRegKey && !SafetyGate.IsLiteralAbsolutePath(se.FullLongName)) return null;
                path = se.IsRegKey ? $"{SafetyGate.NormalizeRegKey(se.ParentLongName)} => {se.EntryLongName}" : SafetyGate.CanonicalizePath(se.FullLongName);
                detail = "开机启动项（已纳入安全闸门与 manifest.json 自动回滚，需人工勾选）";
                if (stillInstalledTarget)
                {
                    safety = new SafetyVerdict(false, "目标程序尚未卸载，已保护其活动启动项");
                }
                else
                {
                    safety = se.IsRegKey
                        ? SafetyGate.CheckRegistryValue(se.ParentLongName, se.EntryLongName, allowReal: true)
                        : SafetyGate.CheckPath(se.FullLongName, allowReal: true);
                }
            }
            else
            {
                kindLabel = "计划任务/插件";
                path = sjn.GetDisplayName();
                detail = "计划任务/浏览器扩展暂不支持自动回滚，已拦截自动删除";
                safety = new SafetyVerdict(false, "计划任务/浏览器扩展暂不支持自动回滚，请使用系统管理工具手动处理");
            }
            dedupeKey = sjn.Entry switch
            {
                StartupEntry { IsRegKey: true } run => $"regValue|{SafetyGate.NormalizeRegKey(run.ParentLongName)}\0{run.EntryLongName}",
                StartupEntry link => $"file|{SafetyGate.CanonicalizePath(link.FullLongName)}",
                _ => $"startup|{path}"
            };
        }
        else
        {
            kind = "process";
            kindLabel = "外部命令";
            path = r.GetDisplayName();
            detail = "外部命令型清理项（不支持自动回滚，已自动拦截）";
            safety = new SafetyVerdict(false, "外部命令不支持可逆回滚，已禁用自动执行");
            dedupeKey = $"process|{path}";
        }

        // 严谨默认勾选策略：
        // 1) 必须通过安全闸门
        // 2) 若目标程序本身尚未卸载，一律不默认勾选任何项
        // 3) 任何 HKLM/HKCU Classes (COM/CLSID/ProgID) 键一律不自动默认勾选，需人工复核
        // 4) 整棵目录和整键可混有用户数据、其他版本或第三方配置，必须逐项确认。
        var isClassesKey = (kind is "regKey" or "regValue") && IsClassesRegistryPath(path);
        if (stillInstalledTarget && safety.Allowed)
            safety = new SafetyVerdict(false, "发现仍在安装的目标或相关程序，已暂停清理");
        var defaultChecked = !stillInstalledTarget &&
            !isClassesKey &&
            safety.Allowed &&
            confLevel is ConfidenceLevel.VeryGood or ConfidenceLevel.Good &&
            kind is "file" or "regValue";

        return new JunkItemDto
        {
            Id = jid,
            AppId = r.Application != null ? ComputeEntryId(r.Application) : "",
            AppName = r.Application?.DisplayName ?? "",
            Kind = kind,
            KindLabel = kindLabel,
            Path = path,
            ValueName = valueName,
            Detail = detail,
            SizeKb = sizeKb,
            Confidence = confKey,
            ConfidenceLabel = confLabel,
            ConfidenceScore = confScore,
            Reasons = reasons,
            SafetyAllowed = safety.Allowed,
            SafetyReason = safety.Reason,
            DefaultChecked = defaultChecked
        };
    }

    private static AppItemDto MapAppDto(ApplicationUninstallerEntry e, bool elevated, InventoryRead snapshot)
    {
        var id = ComputeEntryId(e);
        var isScoop = IsScoopUninstallEntry(e) ||
            (e.UninstallerKind == UninstallerType.PowerShell && e.RatingId == "Scoop");
        var isSquirrel = (e.UninstallString ?? "").Contains("update.exe", StringComparison.OrdinalIgnoreCase) &&
                         (e.UninstallString ?? "").Contains("--uninstall", StringComparison.OrdinalIgnoreCase);

        var source = e.UninstallerKind switch
        {
            UninstallerType.StoreApp => "Store",
            UninstallerType.Steam => "Steam",
            UninstallerType.Oculus => "Oculus",
            UninstallerType.Chocolatey => "Chocolatey",
            _ => isScoop ? "Scoop" : (e.IsOrphaned ? "Orphan" : "Win32")
        };

        var kindLabel = e.UninstallerKind switch
        {
            UninstallerType.Msiexec => "MSI",
            UninstallerType.InnoSetup => "Inno",
            UninstallerType.Nsis => "NSIS",
            UninstallerType.StoreApp => "Store",
            UninstallerType.Steam => "Steam",
            UninstallerType.Oculus => "Oculus",
            UninstallerType.InstallShield => "InstallShield",
            UninstallerType.SimpleDelete => "便携/直接删除",
            UninstallerType.Chocolatey => "Chocolatey",
            UninstallerType.PowerShell => isScoop ? "Scoop" : "PowerShell",
            UninstallerType.SdbInst => "SdbInst",
            _ => isSquirrel ? "Squirrel" : "未知"
        };

        var arch = e.Is64Bit switch
        {
            MachineType.X64 => "64位",
            MachineType.X86 => "32位",
            _ => "未知"
        };

        var regPath = e.RegistryPath ?? "";
        var scope = regPath.StartsWith("HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase) ||
                    e.UninstallerKind == UninstallerType.StoreApp || (isScoop && !IsGlobalScoop(e))
            ? "user"
            : "machine";

        var installDate = e.InstallDate.Year > 1990 ? e.InstallDate.ToString("yyyy-MM-dd") : "";
        long sizeKb = e.EstimatedSize.GetKbSize();
        if (sizeKb < 0) sizeKb = 0;

        var (riskLevel, riskReason) = ClassifyAppRisk(e);
        var sourceComplete = CanVerifyOrigin(e, snapshot.Incomplete);
        var ownershipComplete = snapshot.Incomplete.Count == 0;
        var standardPlan = sourceComplete ? BuildPlan(e, false, elevated, snapshot.ScanDrives, ownershipComplete) :
            new UninstallPlanDto { ModeLabel = "已保护", Reason = "本次未能完整读取相关软件来源，请重新扫描" };
        var silentPlan = !sourceComplete || e.UninstallerKind == UninstallerType.SimpleDelete
            ? standardPlan : BuildPlan(e, true, elevated, snapshot.ScanDrives, ownershipComplete);

        return new AppItemDto
        {
            Id = id,
            Name = e.DisplayName,
            Publisher = e.Publisher ?? "",
            Version = e.DisplayVersion ?? "",
            InstallDate = installDate,
            SizeKb = sizeKb,
            Source = source,
            UninstallerKind = kindLabel,
            Architecture = arch,
            Scope = scope,
            InstallLocation = e.InstallLocation ?? "",
            RegistryPath = regPath,
            UninstallString = e.UninstallString ?? "",
            QuietUninstallString = e.UninstallerKind == UninstallerType.Steam ? "" : (e.QuietUninstallString ?? ""),
            QuietPossible = silentPlan.Allowed && silentPlan.Silent && (e.QuietUninstallPossible ||
                standardPlan.Command != silentPlan.Command),
            UninstallPossible = standardPlan.Allowed || silentPlan.Allowed,
            StandardPlan = standardPlan,
            SilentPlan = silentPlan,
            IsProtected = e.IsProtected,
            IsOrphaned = e.IsOrphaned,
            HasStartups = e.HasStartups,
            IsValid = e.IsValid,
            RiskLevel = riskLevel,
            RiskReason = riskReason,
            CertPublisher = "",
            CertValid = null,
            IconUrl = $"https://icons.openuninstall.local/icon?id={Uri.EscapeDataString(id)}"
        };
    }

    public static (string Level, string Reason) ClassifyAppRisk(ApplicationUninstallerEntry e)
    {
        var name = e.DisplayName ?? "";
        var pub = e.Publisher ?? "";
        var combined = $"{name} {pub}";

        if (e.IsProtected)
            return ("critical", "Windows 系统标记受保护组件，卸载可能破坏系统核心功能");

        var winDir = SafetyGate.CanonicalizePath(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        var instCanon = SafetyGate.CanonicalizePath(e.InstallLocation);
        if (e.SystemComponent || (!string.IsNullOrEmpty(winDir) && !string.IsNullOrEmpty(instCanon) && SafetyGate.PathHasPrefix(instCanon, winDir)))
            return ("critical", "Windows 系统级组件或位于系统目录内，卸载可能导致开始菜单、桌面外壳或系统功能异常");

        // 高危硬件/内核驱动与底层安全组件（蓝屏、黑屏、断网、输入失灵高发源）
        string[] driverKeywords =
        {
            "Driver", "驱动", "Chipset", "Serial IO", "Management Engine", "ME WMI",
            "Ethernet", "Wi-Fi", "WLAN", "Wireless", "Bluetooth", "Audio Driver",
            "图形驱动", "Graphics", "Display Driver", "PhysX", "ViGEm", "Bus Driver",
            "Virtual Audio", "VBCABLE", "NVMe", "RAID", "ACPI", "Realtek", "Intel(R) Icls",
            "Dynamic Application Loader", "Platform Controllers",
            "AMD Software", "AMD Chipset", "Radeon Software", "Wintun", "Npcap", "WinPcap",
            "Windows Security", "Windows Defender", "BitLocker", "VMware Tools", "VirtualBox Guest"
        };
        if (driverKeywords.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase)))
            return ("critical", "硬件/内核驱动程序或底层安全组件：卸载或静默批删可能导致蓝屏、黑屏、断网或外设失灵");

        // 本工具自身与 Windows 核心运行环境及关键应用商店内置包依赖
        var storePkgId = $"{e.RatingId} {e.Comment}";
        string[] criticalStorePackages =
        {
            "Microsoft.WindowsStore", "Microsoft.DesktopAppInstaller", "Microsoft.StorePurchaseApp",
            "Microsoft.SecHealthUI", "Microsoft.VCLibs", "Microsoft.UI.Xaml", "Microsoft.NET.Native",
            "Microsoft.WindowsAppRuntime", "Microsoft.AAD.BrokerPlugin", "Microsoft.AccountsControl",
            "Microsoft.Windows.ShellExperienceHost", "Microsoft.Windows.StartMenuExperienceHost",
            "Microsoft.Windows.CloudExperienceHost", "MicrosoftWindows.Client."
        };
        if (name.Contains("Edge WebView2", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Windows Subsystem for Linux", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Windows App Runtime", StringComparison.OrdinalIgnoreCase) ||
            (e.UninstallerKind == UninstallerType.StoreApp && criticalStorePackages.Any(p => storePkgId.Contains(p, StringComparison.OrdinalIgnoreCase))))
            return ("critical", "Windows 核心运行组件或关键内置应用包（WebView2/Store/WinUI/WSL）：卸载会导致 OpenUninstall 或系统内置功能异常");

        if (e.UninstallerKind == UninstallerType.Oculus)
            return ("caution", "请在 Meta Quest 官方客户端中管理该游戏，已禁止直接删除游戏库文件");

        // 共享运行库（谨慎）
        string[] runtimeKeywords =
        {
            "Visual C++", "Redistributable", ".NET Runtime", ".NET Desktop Runtime",
            ".NET Host", "Universal CRT", "DirectX", "XNA Framework", "OpenAL", "Vulkan"
        };
        if (runtimeKeywords.Any(k => combined.Contains(k, StringComparison.OrdinalIgnoreCase)))
            return ("caution", "公共共享运行库：许多游戏和桌面软件依赖它，不建议随意卸载");

        return ("normal", "");
    }

    public static string ComputeEntryId(ApplicationUninstallerEntry e)
    {
        var normReg = SafetyGate.NormalizeRegKey(e.RegistryPath);
        var raw = !string.IsNullOrWhiteSpace(normReg)
            ? normReg
            : $"{e.UninstallerKind}|{e.RatingId}|{e.Comment}|{e.DisplayName}|{e.InstallLocation}|{e.UninstallString}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw.ToLowerInvariant()));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }
}

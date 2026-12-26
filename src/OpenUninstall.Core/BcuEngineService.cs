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
public sealed class BcuEngineService
{
    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _mutationLock = new(1, 1);
    private readonly SemaphoreSlim _scanLock = new(1, 1);
    private readonly SemaphoreSlim _junkScanLock = new(1, 1);
    private int _activeMutations;
    private readonly Dictionary<string, ApplicationUninstallerEntry> _appsById = new(StringComparer.Ordinal);

    public const string GlobalMutationMutexName = @"Local\OpenUninstall.GlobalMutationLock";
    public bool IsMutationInProgress => Volatile.Read(ref _activeMutations) > 0 || _mutationLock.CurrentCount == 0;

    public sealed class CrossProcessMutationGuard : IDisposable
    {
        private Mutex? _mutex;
        private bool _disposed;

        private CrossProcessMutationGuard(Mutex mutex) => _mutex = mutex;

        public static CrossProcessMutationGuard? TryAcquire(int timeoutMs = 0, string? mutexName = null)
        {
            var name = string.IsNullOrWhiteSpace(mutexName) ? GlobalMutationMutexName : mutexName;
            Mutex? m = null;
            try
            {
                m = new Mutex(false, name);
                bool acquired;
                try
                {
                    acquired = m.WaitOne(timeoutMs);
                }
                catch (AbandonedMutexException)
                {
                    // 先前持有锁的进程异常崩溃：安全接管互斥锁，避免永久死锁
                    acquired = true;
                }

                if (acquired)
                    return new CrossProcessMutationGuard(m);

                m.Dispose();
                return null;
            }
            catch
            {
                m?.Dispose();
                return null;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            var m = Interlocked.Exchange(ref _mutex, null);
            if (m != null)
            {
                try { m.ReleaseMutex(); } catch { }
                m.Dispose();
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
    private Action<ProgressEventDto>? _activeProgressSink;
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

    public BcuEngineService()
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
        UninstallToolsGlobalConfig.ScanDrives = false;
        UninstallToolsGlobalConfig.AutoDetectCustomProgramFiles = false;
        UninstallToolsGlobalConfig.FastStartupMode = true;

        var cacheDir = CorePaths.BaseDataDir;
        try { Directory.CreateDirectory(cacheDir); } catch { }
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
            using var chain = new System.Security.Cryptography.X509Certificates.X509Chain();
            chain.ChainPolicy.RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
            var valid = chain.Build(cert);
            var pub = cert.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false) ?? "";
            return (pub, valid);
        }
        catch
        {
            return ("", null);
        }
    }

    public async Task<List<AppItemDto>> ListAppsAsync(
        bool forceRefresh = false,
        bool includeSystem = false,
        bool scanDrives = false,
        Action<ProgressEventDto>? onProgress = null)
    {
        List<ApplicationUninstallerEntry> entries;

        // 快速命中路径：当前无并发扫描且缓存参数一致
        List<ApplicationUninstallerEntry>? cached = null;
        if (!forceRefresh && _scanLock.CurrentCount > 0)
        {
            lock (_stateLock)
            {
                if (_allEntries.Count > 0 && _lastScanDrives == scanDrives)
                    cached = _allEntries;
            }
        }

        if (cached != null)
        {
            entries = cached;
        }
        else
        {
            await _scanLock.WaitAsync().ConfigureAwait(false);
            try
            {
                List<ApplicationUninstallerEntry>? recheck = null;
                lock (_stateLock)
                {
                    if (onProgress != null)
                        _activeProgressSink = onProgress;

                    if (!forceRefresh && _allEntries.Count > 0 && _lastScanDrives == scanDrives)
                        recheck = _allEntries;
                }

                if (recheck != null)
                {
                    entries = recheck;
                }
                else
                {
                    entries = await Task.Run(() =>
                    {
                        UninstallToolsGlobalConfig.ScanDrives = scanDrives;
                        var raw = ApplicationUninstallerFactory.GetUninstallerEntries(progress =>
                        {
                            var sink = onProgress ?? _activeProgressSink;
                            sink?.Invoke(new ProgressEventDto
                            {
                                Channel = "scanApps",
                                Stage = "scanning",
                                Message = progress.Inner?.Message ?? progress.Message ?? "正在扫描已安装程序…",
                                Current = progress.CurrentCount,
                                Total = Math.Max(1, progress.TotalCount)
                            });
                        });

                        var list = raw.ToList();
                        lock (_stateLock)
                        {
                            _allEntries = list;
                            _lastScanDrives = scanDrives;
                            _appsById.Clear();
                            foreach (var e in _allEntries)
                            {
                                var id = ComputeEntryId(e);
                                _appsById[id] = e;
                            }
                        }
                        if (forceRefresh)
                            _icons.Clear();
                        return list;
                    }).ConfigureAwait(false);
                }
            }
            finally
            {
                _scanLock.Release();
            }
        }

        var result = new List<AppItemDto>(entries.Count);
        foreach (var e in entries)
        {
            if (!includeSystem && (e.SystemComponent || e.IsUpdate))
                continue;
            if (string.IsNullOrWhiteSpace(e.DisplayName))
                continue;
            result.Add(MapAppDto(e));
        }

        result.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
        onProgress?.Invoke(new ProgressEventDto
        {
            Channel = "scanApps",
            Stage = "done",
            Message = $"扫描完成，共 {result.Count} 个程序",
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
        bool allowCritical = false)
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

                var targets = new List<(string Id, ApplicationUninstallerEntry Entry)>();
                var missingIds = new List<string>();
                List<ApplicationUninstallerEntry> snapshotBefore;
                lock (_stateLock)
                {
                    snapshotBefore = _allEntries.ToList();
                    foreach (var id in appIds.Distinct(StringComparer.Ordinal))
                    {
                        if (_appsById.TryGetValue(id, out var entry))
                            targets.Add((id, entry));
                        else
                            missingIds.Add(id);
                    }
                }

                var results = new List<UninstallAppResultDto>();
                foreach (var mid in missingIds)
                {
                    results.Add(new UninstallAppResultDto
                    {
                        AppId = mid,
                        AppName = mid,
                        Ok = false,
                        Error = "目标程序已不在当前已装列表中（缓存可能已刷新），请重新选择"
                    });
                }

                var candidateSucceeded = new List<(int ResultIndex, ApplicationUninstallerEntry Entry)>();
                var total = targets.Count;

                for (var i = 0; i < targets.Count; i++)
                {
                    if (cts.Token.IsCancellationRequested)
                    {
                        results.Add(new UninstallAppResultDto
                        {
                            AppId = targets[i].Id,
                            AppName = targets[i].Entry.DisplayName,
                            Ok = false,
                            Error = "用户取消了后续卸载任务"
                        });
                        continue;
                    }

                    var (id, entry) = targets[i];
                    onProgress?.Invoke(new ProgressEventDto
                    {
                        Channel = "uninstall",
                        Stage = "starting",
                        AppId = id,
                        Message = $"[{i + 1}/{total}] 准备卸载 {entry.DisplayName}…",
                        Current = i,
                        Total = total
                    });

                    // 1. 后端高危硬件驱动/受保护系统组件闸门（防止 CLI / RPC 绕过前端确认静默批删驱动或系统组件）
                    var (riskLevel, riskReason) = ClassifyAppRisk(entry);
                    var isCritical = entry.IsProtected || riskLevel == "critical";
                    if (isCritical && !allowCritical)
                    {
                        results.Add(new UninstallAppResultDto
                        {
                            AppId = id,
                            AppName = entry.DisplayName,
                            Ok = false,
                            Error = "高危/系统受保护组件拒绝自动卸载：" + (string.IsNullOrEmpty(riskReason) ? "系统受保护组件，请显式确认风险" : riskReason)
                        });
                        continue;
                    }
                    // 对高危硬件驱动/系统受保护组件及 Steam 游戏强制关闭静默模式（Steam 禁止强杀客户端或绕过回滚裸删目录）
                    var effectiveSilent = (isCritical || entry.UninstallerKind == UninstallerType.Steam) ? false : silent;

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
                    if (!string.IsNullOrWhiteSpace(entry.RegistryPath) && RegBackupService.KeyExists(entry.RegistryPath))
                    {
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

                    var appResult = ExecuteSingleUninstaller(id, entry, effectiveSilent, allowReal, backupPath, snapshotBefore, cts.Token);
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
                    var curScanDrives = _lastScanDrives ?? UninstallToolsGlobalConfig.ScanDrives;
                    ListAppsAsync(forceRefresh: true, includeSystem: false, scanDrives: curScanDrives).GetAwaiter().GetResult();

                    var verifiedRemoved = new List<ApplicationUninstallerEntry>();
                    foreach (var (resIdx, entry) in candidateSucceeded)
                    {
                        var stillExists = IsEntryStillInstalledAfterRefresh(entry);
                        if (!stillExists)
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
                                Error = "卸载程序已退出，但检测到该应用仍处于已安装状态（可能已取消或需重启）"
                            };
                        }
                    }

                    if (autoScanJunk && verifiedRemoved.Count > 0)
                    {
                        onProgress?.Invoke(new ProgressEventDto
                        {
                            Channel = "uninstall",
                            Stage = "scanningJunk",
                            Message = "正在通过 BCUninstaller 深度残留引擎扫描残留项…",
                            Current = total,
                            Total = total
                        });
                        detectedJunk = ScanJunkInternal(verifiedRemoved, targetWasJustUninstalled: true, relatedLiveApps: null, onProgress);
                    }
                }

                return new UninstallBatchResultDto
                {
                    Ok = results.Count > 0 && results.All(r => r.Ok),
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

    private bool IsEntryStillInstalledAfterRefresh(ApplicationUninstallerEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.RegistryPath) && RegBackupService.KeyExists(entry.RegistryPath))
            return true;

        var id = ComputeEntryId(entry);
        lock (_stateLock)
        {
            return _appsById.ContainsKey(id);
        }
    }

    public async Task<RestoreResultDto> RestoreRecoveryAsync(string filePath, string kind, bool apply, bool allowReal = true)
    {
        if (!await _mutationLock.WaitAsync(0).ConfigureAwait(false))
        {
            return new RestoreResultDto
            {
                Ok = false,
                DryRun = !apply,
                Error = "当前已有卸载、清理或还原任务正在执行，请等待其完成后重试"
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
                    return new RestoreResultDto
                    {
                        Ok = false,
                        DryRun = !apply,
                        Error = "另一个 OpenUninstall / oucli 进程正在执行卸载、清理或还原任务，请等待完成后重试"
                    };
                }

                var canon = SafetyGate.CanonicalizePath(filePath);
                if (string.IsNullOrEmpty(canon) || SafetyGate.IsReparsePoint(canon))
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

    public Task<List<JunkItemDto>> ScanJunkByAppIdsAsync(
        IReadOnlyList<string> appIds,
        Action<ProgressEventDto>? onProgress = null)
    {
        return Task.Run(() =>
        {
            var targets = new List<ApplicationUninstallerEntry>();
            lock (_stateLock)
            {
                foreach (var id in appIds)
                {
                    if (_appsById.TryGetValue(id, out var e))
                        targets.Add(e);
                }
            }
            // 目标可能仍处于已安装状态：targetWasJustUninstalled = false，严禁误标活动安装目录或活动注册表键
            return ScanJunkInternal(targets, targetWasJustUninstalled: false, relatedLiveApps: null, onProgress);
        });
    }

    public async Task<List<JunkItemDto>> ScanJunkByNameAsync(
        string appName,
        string publisher = "",
        string installLocation = "",
        Action<ProgressEventDto>? onProgress = null)
    {
        if (string.IsNullOrWhiteSpace(appName))
            return new List<JunkItemDto>();

        // 确保内存中的已装程序列表已加载（防止 CLI 直接调用 oucli clean/residue 时 _allEntries 为空误删活动程序！）
        bool empty;
        lock (_stateLock) { empty = _allEntries.Count == 0; }
        if (empty)
            await ListAppsAsync(forceRefresh: false, includeSystem: false, scanDrives: false).ConfigureAwait(false);

        return await Task.Run(() =>
        {
            var query = appName.Trim();
            ApplicationUninstallerEntry? exact;
            List<ApplicationUninstallerEntry> relatedLive;
            lock (_stateLock)
            {
                exact = _allEntries.FirstOrDefault(e =>
                    e.DisplayName.Equals(query, StringComparison.OrdinalIgnoreCase));

                relatedLive = query.Length >= 2
                    ? _allEntries.Where(e =>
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
                return ScanJunkInternal(new[] { exact }, targetWasJustUninstalled: false, relatedLiveApps: relatedLive, onProgress);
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
            return ScanJunkInternal(new[] { target }, targetWasJustUninstalled: !hasLiveMatch, relatedLiveApps: relatedLive, onProgress);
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
                List<ApplicationUninstallerEntry> liveSnapshot;
                lock (_stateLock)
                {
                    liveSnapshot = _allEntries.ToList();
                    foreach (var id in distinctIds)
                    {
                        if (_junkDtoById.TryGetValue(id, out var dto))
                        {
                            _junkById.TryGetValue(id, out var raw);
                            rawSelected.Add((id, dto, raw));
                        }
                    }
                }
                var liveInstalledRoots = CollectOtherInstalledRoots(liveSnapshot, Array.Empty<ApplicationUninstallerEntry>());

                if (distinctIds.Count == 0)
                    return new CleanJunkResultDto { Ok = true };

                if (rawSelected.Count == 0)
                {
                    return new CleanJunkResultDto
                    {
                        Ok = false,
                        Failed = distinctIds.Count,
                        Errors = new List<string> { "所选残留列表已过期或已被清理，请重新扫描后再执行清理" }
                    };
                }

                // 去重嵌套路径与嵌套注册表子键，同时去除重复规范路径
                var selected = PruneNestedSelections(rawSelected);

                var trashDir = RollbackTrashService.CreateBatchDir(string.IsNullOrWhiteSpace(targetName) ? "junk-cleanup" : targetName);
                var manifestPath = Path.Combine(trashDir, "manifest.json");
                var manifest = new RollbackTrashService.TrashManifest
                {
                    Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    TargetName = string.IsNullOrWhiteSpace(targetName) ? "残留清理" : targetName,
                    TrashDir = trashDir
                };

                int deleted = 0, failed = 0, blocked = 0;
                long freedKb = 0;
                var errors = new List<string>();
                var cleanedIds = new List<string>();

                var staleCount = distinctIds.Count - rawSelected.Count;
                if (staleCount > 0)
                {
                    failed += staleCount;
                    errors.Add($"有 {staleCount} 项残留已过期或重复提交，已跳过");
                }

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

                    // 先复核 DTO 级安全标记（防止前端或调用方绕过共享目录/未卸载保护）
                    if (!dto.SafetyAllowed)
                    {
                        blocked++;
                        failed++;
                        errors.Add($"安全保护拒绝 {dto.Path}：{dto.SafetyReason}");
                        continue;
                    }

                    try
                    {
                        if (dto.Kind is "dir" or "file")
                        {
                            var v = SafetyGate.CheckPath(dto.Path, allowReal);
                            if (!v.Allowed)
                            {
                                blocked++;
                                failed++;
                                errors.Add($"安全闸门拦截 {dto.Path}：{v.Reason}");
                                continue;
                            }

                            // TOCTOU 写前二次校验：防止扫描与清理间隔期有仍处于已装状态的程序共享该目录
                            var dirCanon = SafetyGate.CanonicalizePath(dto.Path);
                            if (dto.Kind == "dir" && IsSharedOrAncestorOfInstalledApp(dirCanon, liveInstalledRoots, out var liveConflict))
                            {
                                blocked++;
                                failed++;
                                errors.Add($"TOCTOU 二次安全拦截 {dto.Path}：检测到当前已安装程序（{liveConflict}）共享或位于该目录内");
                                continue;
                            }

                            var movedAll = RollbackTrashService.MovePathToTrash(dto.Path, trashDir, i + 1, out var saved, out var isDir, allowReal);
                            // 若跨盘复制已完整落盘，即使原目录部分文件被占用，也务必记录入 manifest.json 确保可回滚
                            if (!string.IsNullOrEmpty(saved) && (Directory.Exists(saved) || File.Exists(saved)))
                            {
                                manifest.Items.Add(new RollbackTrashService.ManifestEntry
                                {
                                    Kind = isDir ? "dir" : "file",
                                    OriginalPath = SafetyGate.CanonicalizePath(dto.Path),
                                    SavedPath = saved
                                });
                            }

                            if (movedAll)
                            {
                                deleted++;
                                cleanedIds.Add(selId);
                                cleanedIds.AddRange(coveredChildIds);
                                if (dto.SizeKb > 0) freedKb += dto.SizeKb;
                            }
                            else
                            {
                                failed++;
                                errors.Add(string.IsNullOrEmpty(saved)
                                    ? $"移动失败（文件可能被占用或无权限）：{dto.Path}"
                                    : $"部分文件被占用未能删尽（已完整备份至回滚清单）：{dto.Path}");
                            }
                        }
                        else if (dto.Kind == "regKey")
                        {
                            var v = SafetyGate.CheckRegistryKey(dto.Path, allowReal);
                            if (!v.Allowed)
                            {
                                blocked++;
                                failed++;
                                errors.Add($"安全闸门拦截 {dto.Path}：{v.Reason}");
                                continue;
                            }

                            var bakFile = Path.Combine(trashDir, $"reg-{i + 1}.regbak.json");
                            var (bakOk, _, _) = RegBackupService.BackupKey(dto.Path, bakFile, dto.AppName);
                            if (!bakOk)
                            {
                                try { if (File.Exists(bakFile)) File.Delete(bakFile); } catch { }
                                failed++;
                                errors.Add($"备份注册表键失败（Fail-Closed，未执行删除）：{dto.Path}");
                                continue;
                            }

                            // 只要备份落盘就纳入 manifest，防止 DeleteKeyTree 部分删掉子键后因权限失败导致备份被清理！
                            manifest.Items.Add(new RollbackTrashService.ManifestEntry
                            {
                                Kind = "regKey",
                                OriginalPath = SafetyGate.NormalizeRegKey(dto.Path),
                                SavedPath = bakFile
                            });

                            if (RegBackupService.DeleteKeyTree(dto.Path, allowReal))
                            {
                                deleted++;
                                cleanedIds.Add(selId);
                                cleanedIds.AddRange(coveredChildIds);
                            }
                            else
                            {
                                failed++;
                                errors.Add($"删除注册表键失败或部分受限（已完整备份至回滚清单）：{dto.Path}");
                            }
                        }
                        else if (dto.Kind == "regValue")
                        {
                            var v = SafetyGate.CheckRegistryValue(dto.Path, dto.ValueName, allowReal);
                            if (!v.Allowed)
                            {
                                blocked++;
                                failed++;
                                errors.Add($"安全闸门拦截 {dto.Path} => {dto.ValueName}：{v.Reason}");
                                continue;
                            }

                            if (!RegBackupService.TryCaptureSingleValue(dto.Path, dto.ValueName, out var exists, out var snap))
                            {
                                failed++;
                                errors.Add($"备份注册表值失败（无权限或不支持类型，已中止删除）：{dto.Path} => {dto.ValueName}");
                                continue;
                            }
                            if (!exists || snap == null)
                            {
                                failed++;
                                errors.Add($"注册表值已不存在，已跳过：{dto.Path} => {dto.ValueName}");
                                continue;
                            }

                            using var key = RegBackupService.OpenKey(dto.Path, writable: true);
                            if (key != null)
                            {
                                key.DeleteValue(dto.ValueName, throwOnMissingValue: false);
                                deleted++;
                                cleanedIds.Add(selId);
                                cleanedIds.AddRange(coveredChildIds);
                                manifest.Items.Add(new RollbackTrashService.ManifestEntry
                                {
                                    Kind = "regValue",
                                    OriginalPath = SafetyGate.NormalizeRegKey(dto.Path),
                                    ValueName = dto.ValueName,
                                    SavedRegValue = snap
                                });
                            }
                            else
                            {
                                failed++;
                                errors.Add($"无法打开注册表键删除值：{dto.Path}");
                            }
                        }
                        else if (dto.Kind == "startup" && raw is StartupJunkNode sjn)
                        {
                            // 防蓝屏红线：严禁通过 WMI 删除 Windows 服务 (HKLM\SYSTEM\CurrentControlSet\Services)
                            if (sjn.Entry is ServiceEntry)
                            {
                                blocked++;
                                failed++;
                                errors.Add($"防蓝屏安全拦截：禁止删除系统/驱动服务 {dto.Path}");
                                continue;
                            }

                            // 仅允许通过 SafetyGate + 统一 manifest.json 可回滚清理标准 StartupEntry（Run/RunOnce 值或启动目录 .lnk）
                            if (sjn.Entry is StartupEntry se && !se.Disabled)
                            {
                                if (se.IsRegKey)
                                {
                                    var rv = SafetyGate.CheckRegistryValue(se.ParentLongName, se.EntryLongName, allowReal);
                                    if (!rv.Allowed)
                                    {
                                        blocked++;
                                        failed++;
                                        errors.Add($"安全闸门拦截启动项 {se.ParentLongName} => {se.EntryLongName}：{rv.Reason}");
                                        continue;
                                    }

                                    if (!RegBackupService.TryCaptureSingleValue(se.ParentLongName, se.EntryLongName, out var exists, out var snap) || !exists || snap == null)
                                    {
                                        failed++;
                                        errors.Add($"无法备份启动项注册表值，已中止删除：{dto.Path}");
                                        continue;
                                    }

                                    using var key = RegBackupService.OpenKey(se.ParentLongName, writable: true);
                                    if (key != null)
                                    {
                                        key.DeleteValue(se.EntryLongName, throwOnMissingValue: false);
                                        deleted++;
                                        cleanedIds.Add(selId);
                                        manifest.Items.Add(new RollbackTrashService.ManifestEntry
                                        {
                                            Kind = "regValue",
                                            OriginalPath = SafetyGate.NormalizeRegKey(se.ParentLongName),
                                            ValueName = se.EntryLongName,
                                            SavedRegValue = snap
                                        });
                                    }
                                    else
                                    {
                                        failed++;
                                        errors.Add($"无法写入启动项注册表键：{se.ParentLongName}");
                                    }
                                }
                                else
                                {
                                    var pv = SafetyGate.CheckPath(se.FullLongName, allowReal);
                                    if (!pv.Allowed)
                                    {
                                        blocked++;
                                        failed++;
                                        errors.Add($"安全闸门拦截启动快捷方式 {se.FullLongName}：{pv.Reason}");
                                        continue;
                                    }

                                    var moved = RollbackTrashService.MovePathToTrash(se.FullLongName, trashDir, i + 1, out var saved, out var isDir, allowReal);
                                    if (!string.IsNullOrEmpty(saved) && (File.Exists(saved) || Directory.Exists(saved)))
                                    {
                                        manifest.Items.Add(new RollbackTrashService.ManifestEntry
                                        {
                                            Kind = isDir ? "dir" : "file",
                                            OriginalPath = SafetyGate.CanonicalizePath(se.FullLongName),
                                            SavedPath = saved
                                        });
                                    }

                                    if (moved)
                                    {
                                        deleted++;
                                        cleanedIds.Add(selId);
                                    }
                                    else
                                    {
                                        failed++;
                                        errors.Add($"移动启动快捷方式失败：{se.FullLongName}");
                                    }
                                }
                            }
                            else
                            {
                                blocked++;
                                failed++;
                                errors.Add($"计划任务/浏览器扩展/已禁用启动项暂不支持自动回滚，已拦截：{dto.Path}");
                            }
                        }
                        else
                        {
                            // 严禁执行不可回滚的任意外部命令类清理项 (RunProcessJunk)
                            blocked++;
                            failed++;
                            errors.Add($"不支持自动回滚的高危类型已拦截：{dto.Path}");
                        }
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        errors.Add($"{dto.Path}：{ex.Message}");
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

                // 若清单为空则清理空批次目录，避免污染恢复中心
                if (manifest.Items.Count > 0)
                {
                    RollbackTrashService.SaveManifest(manifestPath, manifest);
                }
                else
                {
                    RollbackTrashService.RemoveDirectorySafe(trashDir);
                    trashDir = "";
                    manifestPath = "";
                }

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
                result = (result + " /qn /norestart").Trim();
            return result;
        }

        if (kind == UninstallerType.Msiexec)
        {
            // WiX Burn 引导包（如 Package Cache\{GUID}\vcredist.exe /uninstall）仅认 /quiet，不认 /qn！
            if (silent && !MsiQuietFlagRegex.IsMatch(result))
                result = (result + " /quiet /norestart").Trim();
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
        else if (kind == UninstallerType.InnoSetup && !InnoQuietFlagRegex.IsMatch(result))
        {
            result = (result + " /VERYSILENT /SUPPRESSMSGBOXES /NORESTART").Trim();
        }
        else if (fileName.Equals("update.exe", StringComparison.OrdinalIgnoreCase) &&
                 result.Contains("--uninstall", StringComparison.OrdinalIgnoreCase) &&
                 !SquirrelQuietFlagRegex.IsMatch(result))
        {
            result = (result + " -s").Trim();
        }

        return result;
    }

    private UninstallAppResultDto ExecuteSingleUninstaller(
        string appId,
        ApplicationUninstallerEntry entry,
        bool silent,
        bool allowReal,
        string backupPath,
        IReadOnlyList<ApplicationUninstallerEntry> allSnapshot,
        CancellationToken ct)
    {
        try
        {
            // 1. 严禁放行 BCU SimpleDelete 的 cmd.exe /C del /F /S /Q，强制改走 SafetyGate + 批次回收站可回滚删除！
            if (entry.UninstallerKind == UninstallerType.SimpleDelete)
            {
                var simpleRes = ExecuteSafeSimpleDelete(appId, entry, allowReal, backupPath, allSnapshot);
                AuditLogService.WriteAudit("uninstall", new
                {
                    appId,
                    appName = entry.DisplayName,
                    kind = entry.UninstallerKind.ToString(),
                    silent = false,
                    command = "[SafeSimpleDelete -> RollbackTrash]",
                    ok = simpleRes.Ok,
                    exitCode = simpleRes.ExitCode,
                    backupPath = simpleRes.BackupPath,
                    error = simpleRes.Error
                });
                return simpleRes;
            }

            // 2. 全部卸载器（含 Store / Steam / Oculus / Chocolatey / Scoop 及 MSI / Inno / NSIS / Squirrel 等）
            // 统一经由 ParseUninstallCommand + IsDangerousShellDelete + JobProcessRunner 受控执行，彻底移除 BCU UseShellExecute 裸回退！
            var effectiveSilent = entry.UninstallerKind == UninstallerType.Steam ? false : silent;
            var cmdRaw = (effectiveSilent && entry.QuietUninstallPossible && !string.IsNullOrWhiteSpace(entry.QuietUninstallString))
                ? entry.QuietUninstallString
                : entry.UninstallString;

            if (string.IsNullOrWhiteSpace(cmdRaw))
            {
                var noCmd = new UninstallAppResultDto
                {
                    AppId = appId,
                    AppName = entry.DisplayName,
                    Ok = false,
                    BackupPath = backupPath,
                    Error = "该条目没有可用的卸载命令"
                };
                AuditLogService.WriteAudit("uninstall", new { appId, appName = entry.DisplayName, kind = entry.UninstallerKind.ToString(), ok = false, error = noCmd.Error });
                return noCmd;
            }

            if (!ParseUninstallCommand(cmdRaw, out var exe, out var args))
            {
                var parseErr = new UninstallAppResultDto
                {
                    AppId = appId,
                    AppName = entry.DisplayName,
                    Ok = false,
                    BackupPath = backupPath,
                    Error = "无法安全解析卸载命令行"
                };
                AuditLogService.WriteAudit("uninstall", new { appId, appName = entry.DisplayName, kind = entry.UninstallerKind.ToString(), command = cmdRaw, ok = false, error = parseErr.Error });
                return parseErr;
            }

            // 防护：SteamHelper 绝不允许携带 /silent（避免强杀 Steam 客户端与绕过回滚裸删目录）
            if (entry.UninstallerKind == UninstallerType.Steam &&
                Path.GetFileName(exe).Equals("SteamHelper.exe", StringComparison.OrdinalIgnoreCase))
            {
                args = Regex.Replace(args, @"(^|\s)/s(ilent)?(?=\s|$)", " ", RegexOptions.IgnoreCase).Trim();
            }

            // 防护：拦截任何伪装成 cmd / powershell 粉碎命令（正规 Scoop 经 IsScoopUninstallEntry / IsSafeScoopUninstallArgs 校验后放行）
            var isVerifiedScoop = entry.UninstallerKind == UninstallerType.PowerShell && IsScoopUninstallEntry(entry);
            if (!isVerifiedScoop && IsDangerousShellDelete(exe, args))
            {
                var intercepted = ExecuteSafeSimpleDelete(appId, entry, allowReal, backupPath, allSnapshot);
                AuditLogService.WriteAudit("uninstall", new
                {
                    appId,
                    appName = entry.DisplayName,
                    kind = entry.UninstallerKind.ToString(),
                    silent = false,
                    command = "[InterceptedDangerousShell -> SafeSimpleDelete]",
                    ok = intercepted.Ok,
                    exitCode = intercepted.ExitCode,
                    backupPath = intercepted.BackupPath,
                    error = intercepted.Error
                });
                return intercepted;
            }

            args = BuildUninstallArguments(exe, args, entry.UninstallerKind, effectiveSilent);
            var fullCmdForAudit = string.IsNullOrWhiteSpace(args) ? $"\"{exe}\"" : $"\"{exe}\" {args}";

            var run = JobProcessRunner.RunAndWaitTree(exe, args, TimeSpan.FromMinutes(30), allowElevation: true, cancellationToken: ct);
            UninstallAppResultDto finalRes;
            if (!run.Launched)
            {
                var launchErr = run.Cancelled && run.LastWin32Error == 1223
                    ? "用户取消了 UAC 管理员提权请求"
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
            else
            {
                // MSI / Burn 3010 = 卸载成功但需要重启
                var success = run.ExitCode == 0 || (entry.UninstallerKind == UninstallerType.Msiexec && run.ExitCode == 3010);
                var isHklm = !string.IsNullOrWhiteSpace(entry.RegistryPath) &&
                             entry.RegistryPath.StartsWith("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase);
                var exitErr = success
                    ? ""
                    : (!IsElevated() && isHklm
                        ? $"卸载程序退出码 {run.ExitCode}（该应用为系统级安装，建议以管理员身份运行 OpenUninstall 后重试）"
                        : $"卸载程序退出码 {run.ExitCode}");
                finalRes = new UninstallAppResultDto
                {
                    AppId = appId,
                    AppName = entry.DisplayName,
                    Ok = success,
                    ExitCode = run.ExitCode,
                    BackupPath = backupPath,
                    Error = exitErr
                };
            }

            AuditLogService.WriteAudit("uninstall", new
            {
                appId,
                appName = entry.DisplayName,
                kind = entry.UninstallerKind.ToString(),
                silent = effectiveSilent,
                command = fullCmdForAudit,
                ok = finalRes.Ok,
                exitCode = finalRes.ExitCode,
                timedOut = finalRes.TimedOut,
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
        IReadOnlyList<ApplicationUninstallerEntry> allSnapshot)
    {
        var canon = SafetyGate.CanonicalizePath(entry.InstallLocation);
        if (string.IsNullOrEmpty(canon) || !Directory.Exists(canon))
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
        if (!string.IsNullOrWhiteSpace(entry.RegistryPath) && RegBackupService.KeyExists(entry.RegistryPath))
        {
            var canWriteReg = false;
            try
            {
                using var testReg = RegBackupService.OpenKey(entry.RegistryPath, writable: true);
                canWriteReg = testReg != null;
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
                    Error = "权限不足，无法清理系统级注册表卸载项，已中止目录删除（请以管理员身份运行 OpenUninstall）"
                };
            }
        }

        var trashDir = RollbackTrashService.CreateBatchDir(entry.DisplayName);
        var manifestPath = Path.Combine(trashDir, "manifest.json");
        var manifest = new RollbackTrashService.TrashManifest
        {
            Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            TargetName = entry.DisplayName,
            TrashDir = trashDir
        };

        var ok = RollbackTrashService.MovePathToTrash(canon, trashDir, 1, out var saved, out var isDir, allowReal);
        if (!string.IsNullOrEmpty(saved))
        {
            manifest.Items.Add(new RollbackTrashService.ManifestEntry
            {
                Kind = isDir ? "dir" : "file",
                OriginalPath = canon,
                SavedPath = saved
            });
            RollbackTrashService.SaveManifest(manifestPath, manifest);
        }
        else
        {
            RollbackTrashService.RemoveDirectorySafe(trashDir);
            manifestPath = "";
        }

        var regErr = "";
        if (ok && !string.IsNullOrWhiteSpace(entry.RegistryPath) && RegBackupService.KeyExists(entry.RegistryPath))
        {
            if (!RegBackupService.DeleteKeyTree(entry.RegistryPath, allowReal))
            {
                ok = false;
                regErr = "目录已移入回收站，但删除注册表卸载键失败（可能需要管理员权限）";
            }
        }

        return new UninstallAppResultDto
        {
            AppId = appId,
            AppName = entry.DisplayName,
            Ok = ok,
            ExitCode = ok ? 0 : 1,
            BackupPath = string.IsNullOrEmpty(backupPath) ? manifestPath : backupPath,
            Error = ok ? "" : (!string.IsNullOrEmpty(regErr)
                ? regErr
                : (string.IsNullOrEmpty(manifestPath) ? "目录被占用或无权限，未修改原目录" : "部分文件被占用无法移入回收站（已生成回滚清单）"))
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
            if (SafetyGate.PathHasPrefix(otherRoot, candidateDir))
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
        Action<ProgressEventDto>? onProgress)
    {
        var targetList = targets.ToList();
        if (targetList.Count == 0)
            return new List<JunkItemDto>();

        List<ApplicationUninstallerEntry> allSnapshot;
        lock (_stateLock)
        {
            allSnapshot = _allEntries.ToList();
        }
        if (allSnapshot.Count == 0)
        {
            ListAppsAsync(forceRefresh: false, includeSystem: false, scanDrives: false).GetAwaiter().GetResult();
            lock (_stateLock)
            {
                allSnapshot = _allEntries.ToList();
            }
        }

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
                var regAlive = !string.IsNullOrWhiteSpace(t.RegistryPath) && RegBackupService.KeyExists(t.RegistryPath);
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
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 在 _stateLock 外完成所有磁盘与注册表安全核验（避免扫描期间阻塞 UI 图标/列表查询）
            // 1. 仅当目标确实已被卸载（或注册表卸载项已不存在）且不与其他程序共享时，才将残余 InstallLocation 纳入高置信残留
            foreach (var t in targetList)
            {
                var canon = SafetyGate.CanonicalizePath(t.InstallLocation);
                if (string.IsNullOrEmpty(canon) || !Directory.Exists(canon))
                    continue;

                var isStillInstalled = !targetWasJustUninstalled &&
                    (anyTargetStillInstalled || liveInstallDirs.Any(live => SafetyGate.PathHasPrefix(canon, live) || SafetyGate.PathHasPrefix(live, canon)));
                if (isStillInstalled)
                    continue; // 绝不将尚未卸载的活动安装目录当作残留！

                var v = SafetyGate.CheckPath(canon, allowReal: true);
                if (!v.Allowed)
                    continue;

                if (IsSharedOrAncestorOfInstalledApp(canon, otherInstalledRoots, out var conflictApp))
                {
                    if (seenPaths.Add("dir|" + canon))
                    {
                        var jid = "junk_" + Guid.NewGuid().ToString("N")[..12];
                        var blockedDto = new JunkItemDto
                        {
                            Id = jid,
                            AppId = ComputeEntryId(t),
                            AppName = t.DisplayName,
                            Kind = "dir",
                            KindLabel = "安装目录",
                            Path = canon,
                            Detail = $"与其他已装程序（{conflictApp}）共享或包含其目录，已自动保护",
                            SizeKb = RollbackTrashService.CalcDirectorySizeKb(canon),
                            Confidence = "bad",
                            ConfidenceLabel = "已保护",
                            ConfidenceScore = -10,
                            Reasons = new List<string> { $"包含或共享已安装程序：{conflictApp}" },
                            SafetyAllowed = false,
                            SafetyReason = $"与其他已装程序（{conflictApp}）共享目录",
                            DefaultChecked = false
                        };
                        newJunkDtoById[jid] = blockedDto;
                        dtos.Add(blockedDto);
                    }
                    continue;
                }

                if (seenPaths.Add("dir|" + canon))
                {
                    var jid = "junk_" + Guid.NewGuid().ToString("N")[..12];
                    var dto = new JunkItemDto
                    {
                        Id = jid,
                        AppId = ComputeEntryId(t),
                        AppName = t.DisplayName,
                        Kind = "dir",
                        KindLabel = "安装目录",
                        Path = canon,
                        Detail = "安装目录残留（卸载后未清理）",
                        SizeKb = RollbackTrashService.CalcDirectorySizeKb(canon),
                        Confidence = "veryGood",
                        ConfidenceLabel = "极高置信",
                        ConfidenceScore = 10,
                        Reasons = new List<string> { "已卸载程序的安装目录仍残留在磁盘" },
                        SafetyAllowed = true,
                        SafetyReason = v.Reason,
                        DefaultChecked = true
                    };
                    newJunkDtoById[jid] = dto;
                    dtos.Add(dto);
                }
            }

            // 2. 映射 BCUninstaller 全部深度残留结果（叠加共享目录校验 + 活动程序保护 + COM/服务/厂商根键防护）
            var otherPublishers = new HashSet<string>(
                allSnapshot
                    .Where(e => !targetList.Any(t => ComputeEntryId(t) == ComputeEntryId(e)))
                    .Select(e => (e.Publisher ?? "").Trim())
                    .Where(p => p.Length >= 3),
                StringComparer.OrdinalIgnoreCase);

            foreach (var r in bcuResults)
            {
                var dto = MapJunkDto(r, otherInstalledRoots, otherPublishers, liveInstallDirs, liveRegKeys, anyTargetStillInstalled, out var dedupeKey);
                if (dto == null || !seenPaths.Add(dedupeKey))
                    continue;
                newJunkById[dto.Id] = r;
                newJunkDtoById[dto.Id] = dto;
                dtos.Add(dto);
            }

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
            // 保守处理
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
        var jid = "junk_" + Guid.NewGuid().ToString("N")[..12];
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
            else if (safety.Allowed && isDir && IsSharedOrAncestorOfInstalledApp(canon, otherInstalledRoots, out var conflictApp))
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
            dedupeKey = $"regValue|{path}|{valueName}";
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
            dedupeKey = $"startup|{path}";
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
        // 4) 仅可完全回滚的 dir/file/regKey/regValue 且置信度为 VeryGood/Good 时才默认勾选
        var isClassesKey = (kind is "regKey" or "regValue") && IsClassesRegistryPath(path);
        var defaultChecked = !stillInstalledTarget &&
            !isClassesKey &&
            safety.Allowed &&
            confLevel is ConfidenceLevel.VeryGood or ConfidenceLevel.Good &&
            kind is "dir" or "file" or "regKey" or "regValue";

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

    private static AppItemDto MapAppDto(ApplicationUninstallerEntry e)
    {
        var id = ComputeEntryId(e);
        var isScoop = (e.InstallLocation ?? "").Contains(@"\scoop\apps\", StringComparison.OrdinalIgnoreCase) ||
                      (e.UninstallString ?? "").Contains("scoop uninstall", StringComparison.OrdinalIgnoreCase);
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
                    e.UninstallerKind == UninstallerType.StoreApp || isScoop
            ? "user"
            : "machine";

        var installDate = e.InstallDate.Year > 1990 ? e.InstallDate.ToString("yyyy-MM-dd") : "";
        long sizeKb = e.EstimatedSize.GetKbSize();
        if (sizeKb < 0) sizeKb = 0;

        var (riskLevel, riskReason) = ClassifyAppRisk(e);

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
            QuietPossible = e.UninstallerKind != UninstallerType.Steam && e.QuietUninstallPossible,
            UninstallPossible = e.UninstallPossible,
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
            return ("caution", "Oculus VR 应用卸载过程将自动重启 OVRService 服务并移除对应库目录，请确认未在使用 VR 设备");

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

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
    private readonly Dictionary<string, ApplicationUninstallerEntry> _appsById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IJunkResult> _junkById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JunkItemDto> _junkDtoById = new(StringComparer.Ordinal);
    private readonly IconCacheService _icons = new();
    private List<ApplicationUninstallerEntry> _allEntries = new();
    private Task<List<ApplicationUninstallerEntry>>? _inflightScan;
    private Action<ProgressEventDto>? _activeProgressSink;
    private CancellationTokenSource? _activeUninstallCts;

    private static readonly Regex MsiInstallToUninstallRegex = new(@"(^|\s)[/-][Ii](\s*\{)", RegexOptions.Compiled);
    private static readonly Regex MsiQuietFlagRegex = new(@"(^|\s)[/-](q[nbfr]?|quiet)(\s|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex InnoQuietFlagRegex = new(@"(^|\s)[/-](very)?silent(\s|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex NsisQuietFlagRegex = new(@"(^|\s)/S(\s|$)", RegexOptions.Compiled);
    private static readonly Regex DangerousShellDeleteRegex = new(@"(^|\s)(del|erase|rd|rmdir)(\s|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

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

        var cacheDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenUninstall");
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
            AppVersion = "2.0.0",
            BcuEngineVersion = "6.3 (Apache-2.0)",
            OsVersion = Environment.OSVersion.VersionString,
            SandboxDir = SafetyGate.SandboxDir,
            TrashDir = CorePaths.TrashRootDir,
            BackupDir = CorePaths.BackupRootDir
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
        Task<List<ApplicationUninstallerEntry>> scanTask;
        lock (_stateLock)
        {
            if (onProgress != null)
                _activeProgressSink = onProgress;

            var needScan = forceRefresh || _allEntries.Count == 0 || UninstallToolsGlobalConfig.ScanDrives != scanDrives;
            if (!needScan)
            {
                scanTask = Task.FromResult(_allEntries);
            }
            else if (!forceRefresh && _inflightScan != null && !_inflightScan.IsCompleted && UninstallToolsGlobalConfig.ScanDrives == scanDrives)
            {
                scanTask = _inflightScan;
            }
            else
            {
                UninstallToolsGlobalConfig.ScanDrives = scanDrives;
                _inflightScan = Task.Run(() =>
                {
                    try
                    {
                        var raw = ApplicationUninstallerFactory.GetUninstallerEntries(progress =>
                        {
                            var sink = _activeProgressSink;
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
                            _appsById.Clear();
                            foreach (var e in _allEntries)
                            {
                                var id = ComputeEntryId(e);
                                _appsById[id] = e;
                            }
                        }
                        return list;
                    }
                    finally
                    {
                        lock (_stateLock)
                        {
                            _inflightScan = null;
                        }
                    }
                });
                scanTask = _inflightScan;
            }
        }

        var entries = await scanTask.ConfigureAwait(false);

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
        Action<ProgressEventDto>? onProgress = null)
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
        try
        {
            return await Task.Run(() =>
            {
                var targets = new List<(string Id, ApplicationUninstallerEntry Entry)>();
                List<ApplicationUninstallerEntry> snapshotBefore;
                lock (_stateLock)
                {
                    snapshotBefore = _allEntries.ToList();
                    foreach (var id in appIds.Distinct(StringComparer.Ordinal))
                    {
                        if (_appsById.TryGetValue(id, out var entry))
                            targets.Add((id, entry));
                    }
                }

                var results = new List<UninstallAppResultDto>();
                var succeededEntries = new List<ApplicationUninstallerEntry>();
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

                    // 1. 安全闸门校验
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

                    // 2. 卸载前全类型无损备份注册表（同秒防重名）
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

                        var (bakOk, _, _) = RegBackupService.BackupKey(entry.RegistryPath, backupPath, entry.DisplayName);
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

                    // 3. 执行卸载器
                    onProgress?.Invoke(new ProgressEventDto
                    {
                        Channel = "uninstall",
                        Stage = "running",
                        AppId = id,
                        Message = $"[{i + 1}/{total}] 正在卸载 {entry.DisplayName}…",
                        Current = i,
                        Total = total
                    });

                    var appResult = ExecuteSingleUninstaller(id, entry, silent, allowReal, backupPath, snapshotBefore, cts.Token);
                    results.Add(appResult);
                    if (appResult.Ok)
                        succeededEntries.Add(entry);

                    onProgress?.Invoke(new ProgressEventDto
                    {
                        Channel = "uninstall",
                        Stage = appResult.Ok ? "itemDone" : "itemFailed",
                        AppId = id,
                        Message = appResult.Ok
                            ? $"[{i + 1}/{total}] {entry.DisplayName} 已卸载完成"
                            : $"[{i + 1}/{total}] {entry.DisplayName} 卸载失败：{appResult.Error}",
                        Current = i + 1,
                        Total = total
                    });
                }

                // 4. 卸载结束后刷新内存缓存并自动扫描深度残留（仅针对确认已卸载的程序）
                var detectedJunk = new List<JunkItemDto>();
                if (succeededEntries.Count > 0)
                {
                    onProgress?.Invoke(new ProgressEventDto
                    {
                        Channel = "uninstall",
                        Stage = "refreshing",
                        Message = "正在刷新已装列表…",
                        Current = total,
                        Total = total
                    });
                    ListAppsAsync(forceRefresh: true, includeSystem: false, scanDrives: UninstallToolsGlobalConfig.ScanDrives).GetAwaiter().GetResult();

                    if (autoScanJunk)
                    {
                        onProgress?.Invoke(new ProgressEventDto
                        {
                            Channel = "uninstall",
                            Stage = "scanningJunk",
                            Message = "正在通过 BCUninstaller 深度残留引擎扫描残留项…",
                            Current = total,
                            Total = total
                        });
                        detectedJunk = ScanJunkInternal(succeededEntries, targetWasJustUninstalled: true, onProgress);
                    }
                }

                return new UninstallBatchResultDto
                {
                    Ok = results.All(r => r.Ok),
                    Results = results,
                    DetectedJunk = detectedJunk
                };
            }).ConfigureAwait(false);
        }
        finally
        {
            _activeUninstallCts = null;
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
            return ScanJunkInternal(targets, targetWasJustUninstalled: false, onProgress);
        });
    }

    public Task<List<JunkItemDto>> ScanJunkByNameAsync(
        string appName,
        string publisher = "",
        string installLocation = "",
        Action<ProgressEventDto>? onProgress = null)
    {
        return Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(appName))
                return new List<JunkItemDto>();

            ApplicationUninstallerEntry? existing;
            lock (_stateLock)
            {
                existing = _allEntries.FirstOrDefault(e =>
                    e.DisplayName.Equals(appName.Trim(), StringComparison.OrdinalIgnoreCase));
            }

            var target = existing ?? new ApplicationUninstallerEntry
            {
                DisplayName = appName.Trim(),
                Publisher = publisher.Trim(),
                InstallLocation = installLocation.Trim(),
                IsRegistered = false
            };

            return ScanJunkInternal(new[] { target }, targetWasJustUninstalled: existing == null, onProgress);
        });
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

        try
        {
            return await Task.Run(() =>
            {
                var rawSelected = new List<(string Id, JunkItemDto Dto, IJunkResult? Raw)>();
                lock (_stateLock)
                {
                    foreach (var id in junkIds.Distinct(StringComparer.Ordinal))
                    {
                        if (_junkDtoById.TryGetValue(id, out var dto))
                        {
                            _junkById.TryGetValue(id, out var raw);
                            rawSelected.Add((id, dto, raw));
                        }
                    }
                }

                if (rawSelected.Count == 0)
                    return new CleanJunkResultDto { Ok = true };

                // 去重嵌套路径与嵌套注册表子键：若父目录/父键已选中，则自动裁剪子项避免重复报错或还原冲突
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

                for (var i = 0; i < selected.Count; i++)
                {
                    var (_, dto, raw) = selected[i];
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

                            var movedAll = RollbackTrashService.MovePathToTrash(dto.Path, trashDir, i + 1, out var saved, out var isDir);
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
                            if (bakOk && RegBackupService.DeleteKeyTree(dto.Path, allowReal))
                            {
                                deleted++;
                                manifest.Items.Add(new RollbackTrashService.ManifestEntry
                                {
                                    Kind = "regKey",
                                    OriginalPath = SafetyGate.NormalizeRegKey(dto.Path),
                                    SavedPath = bakFile
                                });
                            }
                            else
                            {
                                failed++;
                                errors.Add($"备份或删除注册表键失败：{dto.Path}");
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

                            var snap = RegBackupService.CaptureSingleValue(dto.Path, dto.ValueName);
                            using var key = RegBackupService.OpenKey(dto.Path, writable: true);
                            if (key != null)
                            {
                                key.DeleteValue(dto.ValueName, throwOnMissingValue: false);
                                deleted++;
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
                        else if (dto.Kind == "startup" && raw != null)
                        {
                            // 防蓝屏红线：严禁通过 WMI 删除 Windows 服务 (HKLM\SYSTEM\CurrentControlSet\Services)
                            if (raw is StartupJunkNode sjn && sjn.Entry is ServiceEntry)
                            {
                                blocked++;
                                failed++;
                                errors.Add($"防蓝屏安全拦截：禁止删除系统/驱动服务 {dto.Path}");
                                continue;
                            }
                            if (!allowReal)
                            {
                                blocked++;
                                failed++;
                                errors.Add($"未开启真实模式：{dto.Path}");
                                continue;
                            }
                            raw.Backup(trashDir);
                            raw.Delete();
                            deleted++;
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

                return new CleanJunkResultDto
                {
                    Ok = failed == 0,
                    Deleted = deleted,
                    Failed = failed,
                    Blocked = blocked,
                    FreedKb = freedKb,
                    TrashDir = trashDir,
                    ManifestPath = manifestPath,
                    Errors = errors
                };
            }).ConfigureAwait(false);
        }
        finally
        {
            _mutationLock.Release();
        }
    }

    private static List<(string Id, JunkItemDto Dto, IJunkResult? Raw)> PruneNestedSelections(
        List<(string Id, JunkItemDto Dto, IJunkResult? Raw)> items)
    {
        var selectedDirs = items
            .Where(x => x.Dto.Kind == "dir" && x.Dto.SafetyAllowed)
            .Select(x => SafetyGate.CanonicalizePath(x.Dto.Path))
            .Where(p => !string.IsNullOrEmpty(p))
            .ToList();

        var selectedRegKeys = items
            .Where(x => x.Dto.Kind == "regKey" && x.Dto.SafetyAllowed)
            .Select(x => SafetyGate.NormalizeRegKey(x.Dto.Path))
            .Where(k => !string.IsNullOrEmpty(k))
            .ToList();

        var pruned = new List<(string Id, JunkItemDto Dto, IJunkResult? Raw)>(items.Count);
        foreach (var item in items)
        {
            if (item.Dto.Kind is "dir" or "file")
            {
                var canon = SafetyGate.CanonicalizePath(item.Dto.Path);
                var coveredByParent = selectedDirs.Any(d =>
                    !d.Equals(canon, StringComparison.OrdinalIgnoreCase) &&
                    SafetyGate.PathHasPrefix(canon, d));
                if (coveredByParent) continue;
            }
            else if (item.Dto.Kind is "regKey" or "regValue")
            {
                var norm = SafetyGate.NormalizeRegKey(item.Dto.Path);
                var coveredByParent = selectedRegKeys.Any(k =>
                    (item.Dto.Kind == "regValue" && SafetyGate.PathHasPrefix(norm, k)) ||
                    (item.Dto.Kind == "regKey" && !k.Equals(norm, StringComparison.OrdinalIgnoreCase) && SafetyGate.PathHasPrefix(norm, k)));
                if (coveredByParent) continue;
            }
            pruned.Add(item);
        }
        return pruned;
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
                return ExecuteSafeSimpleDelete(appId, entry, allowReal, backupPath, allSnapshot);
            }

            // 2. Store / Steam / Oculus / Chocolatey / PowerShell 使用 BCUninstaller 原生辅助器
            if (entry.UninstallerKind is UninstallerType.StoreApp or UninstallerType.Steam or UninstallerType.Oculus or UninstallerType.Chocolatey or UninstallerType.PowerShell)
            {
                using var proc = entry.RunUninstaller(silentIfAvailable: silent, simulate: false);
                if (proc != null)
                {
                    var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(30);
                    while (DateTime.UtcNow < deadline)
                    {
                        if (ct.IsCancellationRequested)
                            return new UninstallAppResultDto { AppId = appId, AppName = entry.DisplayName, Ok = false, BackupPath = backupPath, Error = "用户已跳过等待（卸载器可能仍在后台运行）" };
                        if (proc.WaitForExit(150))
                            return new UninstallAppResultDto { AppId = appId, AppName = entry.DisplayName, Ok = proc.ExitCode == 0, ExitCode = proc.ExitCode, BackupPath = backupPath, Error = proc.ExitCode == 0 ? "" : $"卸载器返回退出码 {proc.ExitCode}" };
                    }
                    return new UninstallAppResultDto { AppId = appId, AppName = entry.DisplayName, Ok = false, TimedOut = true, BackupPath = backupPath, Error = "卸载等待超时（30分钟）" };
                }
                return new UninstallAppResultDto { AppId = appId, AppName = entry.DisplayName, Ok = true, ExitCode = 0, BackupPath = backupPath };
            }

            // 3. 传统桌面卸载器（MSI / WiX Burn / Inno / NSIS / Squirrel / 未知）
            var cmdRaw = (silent && entry.QuietUninstallPossible && !string.IsNullOrWhiteSpace(entry.QuietUninstallString))
                ? entry.QuietUninstallString
                : entry.UninstallString;

            if (string.IsNullOrWhiteSpace(cmdRaw))
            {
                return new UninstallAppResultDto
                {
                    AppId = appId,
                    AppName = entry.DisplayName,
                    Ok = false,
                    BackupPath = backupPath,
                    Error = "该条目没有可用的卸载命令"
                };
            }

            var parsed = ProcessTools.SeparateArgsFromCommand(cmdRaw);
            var exe = parsed.FileName ?? "";
            var args = parsed.Arguments ?? "";

            // 防护：拦截任何伪装成 cmd.exe /C del 或 rmdir 的无保护粉碎命令
            if (exe.EndsWith("cmd.exe", StringComparison.OrdinalIgnoreCase) && DangerousShellDeleteRegex.IsMatch(args))
            {
                return ExecuteSafeSimpleDelete(appId, entry, allowReal, backupPath, allSnapshot);
            }

            var isRealMsiExec = exe.EndsWith("msiexec.exe", StringComparison.OrdinalIgnoreCase) ||
                                exe.Equals("msiexec", StringComparison.OrdinalIgnoreCase);

            if (isRealMsiExec)
            {
                // 确保 /I{GUID} 转为 /X{GUID}，且不重复追加 /q* 参数
                args = MsiInstallToUninstallRegex.Replace(args, "$1/X$2");
                if (silent && !MsiQuietFlagRegex.IsMatch(args))
                    args = (args + " /qn /norestart").Trim();
            }
            else if (entry.UninstallerKind == UninstallerType.Msiexec)
            {
                // WiX Burn 引导包（如 Package Cache\{GUID}\vcredist.exe /uninstall）仅认 /quiet，不认 /qn！
                if (silent && !MsiQuietFlagRegex.IsMatch(args))
                    args = (args + " /quiet /norestart").Trim();
            }
            else if (silent)
            {
                if (entry.UninstallerKind == UninstallerType.Nsis && !NsisQuietFlagRegex.IsMatch(args))
                    args = (args + " /S").Trim();
                else if (entry.UninstallerKind == UninstallerType.InnoSetup && !InnoQuietFlagRegex.IsMatch(args))
                    args = (args + " /VERYSILENT /SUPPRESSMSGBOXES /NORESTART").Trim();
                else if (exe.EndsWith("update.exe", StringComparison.OrdinalIgnoreCase) &&
                         args.Contains("--uninstall", StringComparison.OrdinalIgnoreCase) &&
                         !args.Contains("-s", StringComparison.OrdinalIgnoreCase))
                    args = (args + " -s").Trim();
            }

            var run = JobProcessRunner.RunAndWaitTree(exe, args, TimeSpan.FromMinutes(30), allowElevation: true, cancellationToken: ct);
            if (!run.Launched)
                return new UninstallAppResultDto { AppId = appId, AppName = entry.DisplayName, Ok = false, BackupPath = backupPath, Error = $"卸载程序启动失败（Win32 错误 {run.LastWin32Error}）" };
            if (run.Cancelled)
                return new UninstallAppResultDto { AppId = appId, AppName = entry.DisplayName, Ok = false, BackupPath = backupPath, Error = "已停止等待卸载器（若卸载窗口仍在运行请手动完成）" };
            if (run.TimedOut)
                return new UninstallAppResultDto { AppId = appId, AppName = entry.DisplayName, Ok = false, TimedOut = true, BackupPath = backupPath, Error = "卸载等待超时（30分钟，进程未强杀）" };

            // MSI / Burn 3010 = 卸载成功但需要重启
            var success = run.ExitCode == 0 || (entry.UninstallerKind == UninstallerType.Msiexec && run.ExitCode == 3010);
            return new UninstallAppResultDto
            {
                AppId = appId,
                AppName = entry.DisplayName,
                Ok = success,
                ExitCode = run.ExitCode,
                BackupPath = backupPath,
                Error = success ? "" : $"卸载程序退出码 {run.ExitCode}"
            };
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

        var trashDir = RollbackTrashService.CreateBatchDir(entry.DisplayName);
        var manifestPath = Path.Combine(trashDir, "manifest.json");
        var manifest = new RollbackTrashService.TrashManifest
        {
            Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            TargetName = entry.DisplayName,
            TrashDir = trashDir
        };

        var ok = RollbackTrashService.MovePathToTrash(canon, trashDir, 1, out var saved, out var isDir);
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
        }

        if (ok && !string.IsNullOrWhiteSpace(entry.RegistryPath) && RegBackupService.KeyExists(entry.RegistryPath))
        {
            RegBackupService.DeleteKeyTree(entry.RegistryPath, allowReal);
        }

        return new UninstallAppResultDto
        {
            AppId = appId,
            AppName = entry.DisplayName,
            Ok = ok,
            ExitCode = ok ? 0 : 1,
            BackupPath = string.IsNullOrEmpty(backupPath) ? manifestPath : backupPath,
            Error = ok ? "" : "部分文件被占用无法移入回收站（已生成回滚清单）"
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

    private static bool IsSharedOrAncestorOfInstalledApp(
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
            allSnapshot = ApplicationUninstallerFactory.GetUninstallerEntries(_ => { }).ToList();

        var otherInstalledRoots = CollectOtherInstalledRoots(allSnapshot, targetList);

        // 识别哪些目标程序当前仍然处于已安装状态（防止点击“仅深度扫残留”时误删活动程序目录或注册表卸载键！）
        var liveInstallDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var liveRegKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!targetWasJustUninstalled)
        {
            foreach (var t in targetList)
            {
                var stillRegistered = t.IsRegistered &&
                    (string.IsNullOrWhiteSpace(t.RegistryPath) || RegBackupService.KeyExists(t.RegistryPath));
                if (!stillRegistered) continue;

                var loc = SafetyGate.CanonicalizePath(t.InstallLocation);
                if (!string.IsNullOrEmpty(loc))
                    liveInstallDirs.Add(loc);

                var reg = SafetyGate.NormalizeRegKey(t.RegistryPath);
                if (!string.IsNullOrEmpty(reg))
                    liveRegKeys.Add(reg);
            }
        }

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
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        lock (_stateLock)
        {
            _junkById.Clear();
            _junkDtoById.Clear();

            // 1. 仅当目标确实已被卸载（或注册表卸载项已不存在）且不与其他程序共享时，才将残余 InstallLocation 纳入高置信残留
            foreach (var t in targetList)
            {
                var canon = SafetyGate.CanonicalizePath(t.InstallLocation);
                if (string.IsNullOrEmpty(canon) || !Directory.Exists(canon))
                    continue;

                var isStillInstalled = !targetWasJustUninstalled && liveInstallDirs.Contains(canon);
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
                        _junkDtoById[jid] = blockedDto;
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
                    _junkDtoById[jid] = dto;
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
                var dto = MapJunkDto(r, otherInstalledRoots, otherPublishers, liveInstallDirs, liveRegKeys, out var dedupeKey);
                if (dto == null || !seenPaths.Add(dedupeKey))
                    continue;
                _junkById[dto.Id] = r;
                _junkDtoById[dto.Id] = dto;
                dtos.Add(dto);
            }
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

    private static bool IsLiveComClsidKey(string normRegPath)
    {
        if (!normRegPath.Contains(@"\CLSID\{", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            using var inproc = RegBackupService.OpenKey(normRegPath + @"\InprocServer32", writable: false);
            var dllPath = inproc?.GetValue(null) as string;
            if (!string.IsNullOrWhiteSpace(dllPath))
            {
                var expanded = SafetyGate.CanonicalizePath(dllPath);
                if (!string.IsNullOrEmpty(expanded) && File.Exists(expanded))
                    return true;
            }
            using var localSrv = RegBackupService.OpenKey(normRegPath + @"\LocalServer32", writable: false);
            var exeRaw = localSrv?.GetValue(null) as string;
            if (!string.IsNullOrWhiteSpace(exeRaw))
            {
                var parsed = ProcessTools.SeparateArgsFromCommand(exeRaw);
                var exePath = SafetyGate.CanonicalizePath(parsed.FileName);
                if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                    return true;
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
               normRegPath.StartsWith(@"HKEY_CURRENT_USER\SOFTWARE\CLASSES\", StringComparison.OrdinalIgnoreCase) ||
               normRegPath.StartsWith(@"HKEY_CLASSES_ROOT\", StringComparison.OrdinalIgnoreCase);
    }

    private static JunkItemDto? MapJunkDto(
        IJunkResult r,
        IReadOnlyList<(string RootPath, string AppName)> otherInstalledRoots,
        HashSet<string> otherPublishers,
        HashSet<string> liveInstallDirs,
        HashSet<string> liveRegKeys,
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
        var stillInstalledTarget = liveInstallDirs.Count > 0 || liveRegKeys.Count > 0;

        if (r is FileSystemJunk fsj && fsj.Path != null)
        {
            var canon = SafetyGate.CanonicalizePath(fsj.Path.FullName);
            if (string.IsNullOrEmpty(canon)) return null;
            var isDir = fsj.Path is DirectoryInfo || Directory.Exists(canon);
            if (!isDir && !File.Exists(canon)) return null;

            kind = isDir ? "dir" : "file";
            kindLabel = isDir ? "目录" : (canon.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? "快捷方式" : "文件");
            path = canon;
            sizeKb = isDir
                ? RollbackTrashService.CalcDirectorySizeKb(canon)
                : ((new FileInfo(canon).Length + 1023) / 1024);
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
                safety = new SafetyVerdict(false, "该 COM CLSID 指向的 DLL/EXE 仍存在于磁盘，禁止误删以防破坏系统或关联程序");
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
            else
            {
                kindLabel = "启动项";
                path = sjn.GetDisplayName();
                detail = "启动项（清理后不支持自动回滚，请人工核对）";
                safety = stillInstalledTarget
                    ? new SafetyVerdict(false, "目标程序尚未卸载，已保护其活动启动项")
                    : new SafetyVerdict(true, "manual-only");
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
            QuietUninstallString = e.QuietUninstallString ?? "",
            QuietPossible = e.QuietUninstallPossible,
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

        // 高危硬件/内核驱动（蓝屏、黑屏、断网、输入失灵高发源）
        string[] driverKeywords =
        {
            "Driver", "驱动", "Chipset", "Serial IO", "Management Engine", "ME WMI",
            "Ethernet", "Wi-Fi", "WLAN", "Wireless", "Bluetooth", "Audio Driver",
            "图形驱动", "Graphics", "Display Driver", "PhysX", "ViGEm", "Bus Driver",
            "Virtual Audio", "VBCABLE", "NVMe", "RAID", "ACPI", "Realtek", "Intel(R) Icls",
            "Dynamic Application Loader", "Platform Controllers"
        };
        if (driverKeywords.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase)))
            return ("critical", "硬件/内核驱动程序：卸载或静默批删可能导致蓝屏、黑屏、断网或外设失灵");

        // 本工具自身与 Windows 核心运行环境依赖
        if (name.Contains("Edge WebView2", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Windows Subsystem for Linux", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Windows App Runtime", StringComparison.OrdinalIgnoreCase))
            return ("critical", "Windows 核心运行组件（WebView2/WSL）：卸载会导致 OpenUninstall 及大量现代应用无法启动");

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
        var raw = !string.IsNullOrWhiteSpace(e.RegistryPath)
            ? e.RegistryPath
            : $"{e.UninstallerKind}|{e.DisplayName}|{e.InstallLocation}|{e.UninstallString}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw.ToLowerInvariant()));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }
}

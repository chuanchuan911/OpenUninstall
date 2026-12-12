using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Klocman.Forms.Tools;
using Klocman.IO;
using Klocman.Tools;
using UninstallTools;
using UninstallTools.Factory;
using UninstallTools.Junk;
using UninstallTools.Junk.Confidence;
using UninstallTools.Junk.Containers;
using UninstallTools.Uninstaller;

namespace OpenUninstall.Core;

/// <summary>
/// 融合 BCUninstaller (UninstallTools, Apache-2.0) 内核与 OpenUninstall 安全/回滚引擎的核心编排服务。
/// </summary>
public sealed class BcuEngineService
{
    private readonly object _stateLock = new();
    private readonly Dictionary<string, ApplicationUninstallerEntry> _appsById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IJunkResult> _junkById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JunkItemDto> _junkDtoById = new(StringComparer.Ordinal);
    private readonly IconCacheService _icons = new();
    private List<ApplicationUninstallerEntry> _allEntries = new();
    private Task<List<ApplicationUninstallerEntry>>? _inflightScan;
    private Action<ProgressEventDto>? _activeProgressSink;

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

    public Task<UninstallBatchResultDto> UninstallBatchAsync(
        IReadOnlyList<string> appIds,
        bool silent,
        bool autoScanJunk,
        bool allowReal,
        Action<ProgressEventDto>? onProgress = null)
    {
        return Task.Run(() =>
        {
            var targets = new List<(string Id, ApplicationUninstallerEntry Entry)>();
            lock (_stateLock)
            {
                foreach (var id in appIds)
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

                // 2. 卸载前全类型无损备份注册表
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
                    backupPath = Path.Combine(CorePaths.BackupRootDir, stamp, CorePaths.SanitizeFileName(entry.DisplayName) + ".regbak.json");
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

                // 3. 执行卸载器（标准 Win32/MSI/Inno/NSIS 走 Job Object 子进程树等待，Store/Steam 走 BCU Helper）
                onProgress?.Invoke(new ProgressEventDto
                {
                    Channel = "uninstall",
                    Stage = "running",
                    AppId = id,
                    Message = $"[{i + 1}/{total}] 正在卸载 {entry.DisplayName}…",
                    Current = i,
                    Total = total
                });

                var appResult = ExecuteSingleUninstaller(id, entry, silent, backupPath);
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

            // 4. 卸载结束后自动刷新并扫描残留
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
                    detectedJunk = ScanJunkInternal(succeededEntries, onProgress);
                }
            }

            return new UninstallBatchResultDto
            {
                Ok = results.All(r => r.Ok),
                Results = results,
                DetectedJunk = detectedJunk
            };
        });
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
            return ScanJunkInternal(targets, onProgress);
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

            // 先检查是否匹配现有已安装程序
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

            return ScanJunkInternal(new[] { target }, onProgress);
        });
    }

    public Task<CleanJunkResultDto> CleanJunkAsync(
        IReadOnlyList<string> junkIds,
        string targetName,
        bool allowReal,
        Action<ProgressEventDto>? onProgress = null)
    {
        return Task.Run(() =>
        {
            var selected = new List<(string Id, JunkItemDto Dto, IJunkResult? Raw)>();
            lock (_stateLock)
            {
                foreach (var id in junkIds)
                {
                    if (_junkDtoById.TryGetValue(id, out var dto))
                    {
                        _junkById.TryGetValue(id, out var raw);
                        selected.Add((id, dto, raw));
                    }
                }
            }

            if (selected.Count == 0)
                return new CleanJunkResultDto { Ok = true };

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
                var (id, dto, raw) = selected[i];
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
                    if (dto.Kind is "dir" or "file")
                    {
                        var v = SafetyGate.CheckPath(dto.Path, allowReal);
                        if (!v.Allowed)
                        {
                            blocked++;
                            failed++;
                            errors.Add($"安全拦截 {dto.Path}：{v.Reason}");
                            continue;
                        }

                        if (RollbackTrashService.MovePathToTrash(dto.Path, trashDir, i + 1, out var saved, out var isDir))
                        {
                            deleted++;
                            if (dto.SizeKb > 0) freedKb += dto.SizeKb;
                            if (!string.IsNullOrEmpty(saved))
                            {
                                manifest.Items.Add(new RollbackTrashService.ManifestEntry
                                {
                                    Kind = isDir ? "dir" : "file",
                                    OriginalPath = SafetyGate.CanonicalizePath(dto.Path),
                                    SavedPath = saved
                                });
                            }
                        }
                        else
                        {
                            failed++;
                            errors.Add($"移动失败（文件可能被占用或无权限）：{dto.Path}");
                        }
                    }
                    else if (dto.Kind == "regKey")
                    {
                        var v = SafetyGate.CheckRegistryKey(dto.Path, allowReal);
                        if (!v.Allowed)
                        {
                            blocked++;
                            failed++;
                            errors.Add($"安全拦截 {dto.Path}：{v.Reason}");
                            continue;
                        }

                        var bakFile = Path.Combine(trashDir, $"reg-{i + 1}.regbak.json");
                        var (bakOk, _, _) = RegBackupService.BackupKey(dto.Path, bakFile, dto.AppName);
                        if (bakOk && RegBackupService.DeleteKeyTree(dto.Path))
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
                            errors.Add($"删除注册表键失败：{dto.Path}");
                        }
                    }
                    else if (dto.Kind == "regValue")
                    {
                        var v = SafetyGate.CheckRegistryValue(dto.Path, dto.ValueName, allowReal);
                        if (!v.Allowed)
                        {
                            blocked++;
                            failed++;
                            errors.Add($"安全拦截 {dto.Path} => {dto.ValueName}：{v.Reason}");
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
                    else if (raw != null)
                    {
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
                }
                catch (Exception ex)
                {
                    failed++;
                    errors.Add($"{dto.Path}：{ex.Message}");
                }
            }

            RollbackTrashService.SaveManifest(manifestPath, manifest);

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
        });
    }

    private UninstallAppResultDto ExecuteSingleUninstaller(
        string appId,
        ApplicationUninstallerEntry entry,
        bool silent,
        string backupPath)
    {
        try
        {
            // Store / Steam / PowerShell / SimpleDelete 等非传统 exe 卸载，直接使用 BCUninstaller 的成熟实现
            if (entry.UninstallerKind is UninstallerType.StoreApp or UninstallerType.Steam or UninstallerType.PowerShell)
            {
                using var proc = entry.RunUninstaller(silentIfAvailable: silent, simulate: false);
                if (proc != null)
                {
                    var exited = proc.WaitForExit((int)TimeSpan.FromMinutes(30).TotalMilliseconds);
                    if (!exited)
                        return new UninstallAppResultDto { AppId = appId, AppName = entry.DisplayName, Ok = false, TimedOut = true, BackupPath = backupPath, Error = "卸载等待超时（30分钟）" };
                    return new UninstallAppResultDto { AppId = appId, AppName = entry.DisplayName, Ok = proc.ExitCode == 0, ExitCode = proc.ExitCode, BackupPath = backupPath, Error = proc.ExitCode == 0 ? "" : $"卸载器返回退出码 {proc.ExitCode}" };
                }
                return new UninstallAppResultDto { AppId = appId, AppName = entry.DisplayName, Ok = true, ExitCode = 0, BackupPath = backupPath };
            }

            // 传统桌面卸载器（MSI / Inno / NSIS / Squirrel / 未知）：使用 JobProcessRunner 等待整棵子进程树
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
            var exe = parsed.FileName;
            var args = parsed.Arguments ?? "";

            if (entry.UninstallerKind == UninstallerType.Msiexec)
            {
                // 若 BCU 未自动转为 /X，确保不会误走 /I
                args = System.Text.RegularExpressions.Regex.Replace(args, @"(^|\s)[/-][Ii](\s*\{)", "$1/X$2");
                if (silent && !args.Contains("/qn", StringComparison.OrdinalIgnoreCase) && !args.Contains("/quiet", StringComparison.OrdinalIgnoreCase))
                    args = (args + " /qn /norestart").Trim();
            }
            else if (silent)
            {
                if (entry.UninstallerKind == UninstallerType.Nsis && !args.Contains("/S", StringComparison.Ordinal))
                    args = (args + " /S").Trim();
                else if (entry.UninstallerKind == UninstallerType.InnoSetup && !args.Contains("/verysilent", StringComparison.OrdinalIgnoreCase))
                    args = (args + " /VERYSILENT /SUPPRESSMSGBOXES /NORESTART").Trim();
                else if (exe.EndsWith("update.exe", StringComparison.OrdinalIgnoreCase) &&
                         args.Contains("--uninstall", StringComparison.OrdinalIgnoreCase) &&
                         !args.Contains("-s", StringComparison.OrdinalIgnoreCase))
                    args = (args + " -s").Trim();
            }

            var run = JobProcessRunner.RunAndWaitTree(exe, args, TimeSpan.FromMinutes(30), allowElevation: true);
            if (!run.Launched)
                return new UninstallAppResultDto { AppId = appId, AppName = entry.DisplayName, Ok = false, BackupPath = backupPath, Error = $"卸载程序启动失败（Win32 错误 {run.LastWin32Error}）" };
            if (run.TimedOut)
                return new UninstallAppResultDto { AppId = appId, AppName = entry.DisplayName, Ok = false, TimedOut = true, BackupPath = backupPath, Error = "卸载等待超时（30分钟，进程未强杀）" };

            // MSI 3010 = 卸载成功但需要重启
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

    private List<JunkItemDto> ScanJunkInternal(
        IEnumerable<ApplicationUninstallerEntry> targets,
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

            // 1. 先检查每个目标程序自身的 InstallLocation 是否仍残留（高置信）
            foreach (var t in targetList)
            {
                if (!string.IsNullOrWhiteSpace(t.InstallLocation) && Directory.Exists(t.InstallLocation))
                {
                    var canon = SafetyGate.CanonicalizePath(t.InstallLocation);
                    var v = SafetyGate.CheckPath(canon, allowReal: true);
                    if (v.Allowed && seenPaths.Add("dir|" + canon))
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
                            Reasons = new List<string> { "登记的安装目录仍存在" },
                            SafetyAllowed = true,
                            SafetyReason = v.Reason,
                            DefaultChecked = true
                        };
                        _junkDtoById[jid] = dto;
                        dtos.Add(dto);
                    }
                }
            }

            // 2. 映射 BCUninstaller 全部深度残留结果（文件/目录/注册表键/注册表值/启动项）
            foreach (var r in bcuResults)
            {
                var dto = MapJunkDto(r, out var dedupeKey);
                if (dto == null || !seenPaths.Add(dedupeKey))
                    continue;
                _junkById[dto.Id] = r;
                _junkDtoById[dto.Id] = dto;
                dtos.Add(dto);
            }
        }

        // 按置信度与体积降序排列
        dtos.Sort((a, b) =>
        {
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

    private static JunkItemDto? MapJunkDto(IJunkResult r, out string dedupeKey)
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
            dedupeKey = $"{kind}|{canon}";
        }
        else if (r is RegistryValueJunk rvj)
        {
            kind = "regValue";
            kindLabel = "注册表值";
            path = SafetyGate.NormalizeRegKey(rvj.FullRegKeyPath);
            valueName = rvj.ValueName ?? "";
            safety = SafetyGate.CheckRegistryValue(path, valueName, allowReal: true);
            dedupeKey = $"regValue|{path}|{valueName}";
        }
        else if (r is RegistryKeyJunk rkj)
        {
            kind = "regKey";
            kindLabel = "注册表键";
            path = SafetyGate.NormalizeRegKey(rkj.FullRegKeyPath);
            safety = SafetyGate.CheckRegistryKey(path, allowReal: true);
            dedupeKey = $"regKey|{path}";
        }
        else if (r is StartupJunkNode sjn)
        {
            kind = "startup";
            kindLabel = "启动项";
            path = sjn.GetDisplayName();
            safety = new SafetyVerdict(true, "allow-real");
            dedupeKey = $"startup|{path}";
        }
        else
        {
            kind = "process";
            kindLabel = "辅助清理";
            path = r.GetDisplayName();
            safety = new SafetyVerdict(true, "allow-real");
            dedupeKey = $"process|{path}";
        }

        // 严谨默认勾选策略：仅在安全闸门放行且置信度为 VeryGood/Good 时默认勾选，避免误删
        var defaultChecked = safety.Allowed &&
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

        // 不在列表枚举阶段同步校验 X.509 证书链（避免 200+ 应用触发在线 CRL 耗时数十秒）；改为选中详情按需查询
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
            CertPublisher = "",
            CertValid = null,
            IconUrl = $"https://icons.openuninstall.local/icon?id={Uri.EscapeDataString(id)}"
        };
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

using System.Text.Json;

namespace OpenUninstall.Core;

/// <summary>
/// 独立批次回收站与 manifest.json 一键回滚服务：
/// 文件/目录/注册表键/单注册表值均纳入统一批次清单，安全删除且支持无覆写冲突检测与防软链逃逸的完整还原。
/// </summary>
public static class RollbackTrashService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public sealed class ManifestEntry
    {
        public string Kind { get; set; } = ""; // dir / file / regKey / regValue
        public string OriginalPath { get; set; } = "";
        public string SavedPath { get; set; } = "";
        public string ValueName { get; set; } = "";
        public RegBackupService.RegValueSnapshot? SavedRegValue { get; set; }
    }

    public sealed class TrashManifest
    {
        public int Format { get; set; } = 1;
        public string Created { get; set; } = "";
        public string TargetName { get; set; } = "";
        public string TrashDir { get; set; } = "";
        public List<ManifestEntry> Items { get; set; } = new();
    }

    public static string CreateBatchDir(string targetName)
    {
        var root = CorePaths.TrashRootDir;
        Directory.CreateDirectory(root);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var safe = CorePaths.SanitizeFileName(targetName);
        var candidate = Path.Combine(root, $"{stamp}_{safe}");
        var seq = 1;
        while (Directory.Exists(candidate))
            candidate = Path.Combine(root, $"{stamp}_{safe}_{seq++}");
        Directory.CreateDirectory(candidate);
        return candidate;
    }

    public static long CalcDirectorySizeKb(string dir, long maxBytes = 64L * 1024 * 1024 * 1024, int maxFiles = 50000)
    {
        if (!Directory.Exists(dir) || SafetyGate.IsReparsePoint(dir))
            return 0;

        long totalBytes = 0;
        int visited = 0;
        var stack = new Stack<string>();
        stack.Push(dir);

        while (stack.Count > 0 && totalBytes < maxBytes && visited < maxFiles)
        {
            var current = stack.Pop();
            try
            {
                foreach (var f in Directory.EnumerateFiles(current))
                {
                    visited++;
                    try
                    {
                        if (!SafetyGate.IsReparsePoint(f))
                            totalBytes += new FileInfo(f).Length;
                    }
                    catch { }
                    if (totalBytes >= maxBytes || visited >= maxFiles) break;
                }
                foreach (var sub in Directory.EnumerateDirectories(current))
                {
                    if (!SafetyGate.IsReparsePoint(sub))
                        stack.Push(sub);
                }
            }
            catch
            {
                // 跳过无权限目录
            }
        }

        return totalBytes <= 0 ? 0 : (totalBytes + 1023) / 1024;
    }

    public static bool CopyDirectoryNoFollow(string srcDir, string dstDir, bool overwrite = true)
    {
        if (SafetyGate.IsReparsePoint(srcDir))
            return true;
        if (SafetyGate.IsReparsePoint(dstDir))
            return false;

        var ok = true;
        try
        {
            Directory.CreateDirectory(dstDir);
        }
        catch
        {
            return false;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(srcDir))
            {
                // 不跟随目录内部的文件符号链接
                if (SafetyGate.IsReparsePoint(file))
                    continue;
                var destFile = Path.Combine(dstDir, Path.GetFileName(file));
                try
                {
                    if (SafetyGate.IsReparsePoint(destFile))
                    {
                        ok = false;
                        continue;
                    }
                    if (!overwrite && File.Exists(destFile))
                    {
                        ok = false;
                        continue;
                    }
                    File.Copy(file, destFile, overwrite: overwrite);
                }
                catch
                {
                    ok = false;
                }
            }

            foreach (var sub in Directory.EnumerateDirectories(srcDir))
            {
                if (SafetyGate.IsReparsePoint(sub))
                    continue;
                var destSub = Path.Combine(dstDir, Path.GetFileName(sub));
                if (!CopyDirectoryNoFollow(sub, destSub, overwrite))
                    ok = false;
            }
        }
        catch
        {
            ok = false;
        }

        return ok;
    }

    public static bool RemoveDirectorySafe(string dir)
    {
        if (!Directory.Exists(dir))
            return true;

        // NTFS 符号链接/联接点只解除链接本身，绝不递归删除目标内容
        if (SafetyGate.IsReparsePoint(dir))
        {
            try { Directory.Delete(dir, recursive: false); return true; }
            catch { return false; }
        }

        var ok = true;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                try
                {
                    // 严禁对文件符号链接调用 SetAttributes（会穿透修改目标文件属性）
                    if (!SafetyGate.IsReparsePoint(file))
                        File.SetAttributes(file, FileAttributes.Normal);
                    File.Delete(file);
                }
                catch { ok = false; }
            }
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                if (!RemoveDirectorySafe(sub))
                    ok = false;
            }
            File.SetAttributes(dir, FileAttributes.Normal);
            Directory.Delete(dir, recursive: false);
        }
        catch
        {
            ok = false;
        }
        return ok;
    }

    private const int HResultNotSameDevice = unchecked((int)0x80070011);

    private static bool IsCrossVolumeMoveError(Exception ex, string pathA, string pathB)
    {
        if (ex is IOException ioEx && ioEx.HResult == HResultNotSameDevice)
            return true;

        var realA = SafetyGate.ResolveFinalPath(pathA);
        var realB = SafetyGate.ResolveFinalPath(pathB);
        var rootA = Path.GetPathRoot(string.IsNullOrEmpty(realA) ? pathA : realA);
        var rootB = Path.GetPathRoot(string.IsNullOrEmpty(realB) ? pathB : realB);
        return !string.IsNullOrEmpty(rootA) &&
               !string.IsNullOrEmpty(rootB) &&
               !rootA.Equals(rootB, StringComparison.OrdinalIgnoreCase);
    }

    public static bool MovePathToTrash(
        string srcPath,
        string trashDir,
        int index,
        out string savedPath,
        out bool isDir,
        bool allowReal = true)
    {
        savedPath = string.Empty;
        isDir = false;

        // 纵深防御：底层移动接口强制执行 SafetyGate 校验
        var verdict = SafetyGate.CheckPath(srcPath, allowReal);
        if (!verdict.Allowed)
            return false;

        var canonical = SafetyGate.CanonicalizePath(srcPath);
        if (string.IsNullOrEmpty(canonical))
            return false;

        isDir = Directory.Exists(canonical);
        var isFile = !isDir && File.Exists(canonical);
        if (!isDir && !isFile)
            return false;

        if (SafetyGate.IsVolumeMountPoint(canonical))
            return false;

        var leaf = CorePaths.SanitizeFileName(Path.GetFileName(canonical));
        savedPath = Path.Combine(trashDir, $"{index}_{leaf}");

        // 符号链接 / 联接点（目录或文件）：只解除链接本身，绝不跟随删除目标数据
        if (SafetyGate.IsReparsePoint(canonical))
        {
            savedPath = string.Empty;
            if (isDir)
                return RemoveDirectorySafe(canonical);
            try { File.Delete(canonical); return true; }
            catch { return false; }
        }

        // 同盘原子移动优先；同盘遇占用/权限错误绝不回退为复制+删除（防半截删毁活动目录且无法还原）
        try
        {
            if (isDir)
                Directory.Move(canonical, savedPath);
            else
                File.Move(canonical, savedPath, overwrite: false);
            return true;
        }
        catch (Exception ex) when (IsCrossVolumeMoveError(ex, canonical, trashDir))
        {
            // 仅跨磁盘卷时回退：完整复制到回收站后再删源文件
        }
        catch
        {
            savedPath = string.Empty;
            return false;
        }

        if (isDir)
        {
            var copied = CopyDirectoryNoFollow(canonical, savedPath, overwrite: false);
            if (!copied)
            {
                // 复制失败时清理半成品备份，绝不触碰原目录
                RemoveDirectorySafe(savedPath);
                savedPath = string.Empty;
                return false;
            }
            // 复制已完整落盘：即使后续删除原目录时部分文件被占用，仍保留 savedPath 以便调用方写入 manifest.json 供回滚
            return RemoveDirectorySafe(canonical);
        }

        try
        {
            File.Copy(canonical, savedPath, overwrite: false);
            File.SetAttributes(canonical, FileAttributes.Normal);
            File.Delete(canonical);
            return true;
        }
        catch
        {
            if (!File.Exists(canonical) && File.Exists(savedPath))
                return true;
            try { if (File.Exists(savedPath)) File.Delete(savedPath); } catch { }
            savedPath = string.Empty;
            return false;
        }
    }

    public static void SaveManifest(string manifestPath, TrashManifest manifest)
    {
        var dir = Path.GetDirectoryName(manifestPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var tmp = manifestPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(manifest, JsonOpts));
            File.Move(tmp, manifestPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    public static TrashManifest? ReadManifest(string manifestPath)
    {
        if (!File.Exists(manifestPath)) return null;
        try
        {
            return JsonSerializer.Deserialize<TrashManifest>(File.ReadAllText(manifestPath), JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsValidBatchChild(string? savedPath, string batchRoot, string batchRootReal, out string savedCanon, out string reason)
    {
        savedCanon = SafetyGate.CanonicalizePath(savedPath);
        reason = "";
        if (string.IsNullOrEmpty(batchRoot) || string.IsNullOrEmpty(savedCanon))
        {
            reason = "空备份路径";
            return false;
        }
        if (savedCanon.Equals(batchRoot, StringComparison.OrdinalIgnoreCase) ||
            !SafetyGate.PathHasPrefix(savedCanon, batchRoot))
        {
            reason = "备份源路径不在当前回收站批次目录内";
            return false;
        }
        if (SafetyGate.IsReparsePoint(savedCanon))
        {
            reason = "备份源路径为符号链接/联接点，拒绝信任";
            return false;
        }
        if (!SafetyGate.TryResolveFinalPath(savedCanon, out var realSaved) ||
            string.IsNullOrEmpty(realSaved) ||
            realSaved.Equals(batchRootReal, StringComparison.OrdinalIgnoreCase) ||
            !SafetyGate.PathHasPrefix(realSaved, batchRootReal))
        {
            reason = "备份源真实物理路径逃逸当前回收站批次目录或包含无法解析的重解析点";
            return false;
        }
        return true;
    }

    private static bool IsDirectoryNonEmpty(string dir)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(dir).Any();
        }
        catch
        {
            return true; // 无法枚举时保守视为非空，防覆写
        }
    }

    public static RestoreResultDto RestoreBatch(string manifestPath, bool apply, bool allowReal)
    {
        var manifest = ReadManifest(manifestPath);
        if (manifest == null || manifest.Items == null)
            return new RestoreResultDto { Ok = false, DryRun = !apply, Error = "无法读取或损坏的批次清单 manifest.json" };

        var batchRoot = SafetyGate.CanonicalizePath(Path.GetDirectoryName(manifestPath));
        if (string.IsNullOrEmpty(batchRoot) ||
            !SafetyGate.TryResolveFinalPath(batchRoot, out var batchRootReal) ||
            string.IsNullOrEmpty(batchRootReal))
            return new RestoreResultDto { Ok = false, DryRun = !apply, Error = "无法定位或安全解析批次清单目录" };

        var restored = 0;
        var failed = 0;
        var details = new List<string>();
        var firstError = "";

        void RecordFailure(string msg)
        {
            failed++;
            details.Add(msg);
            if (string.IsNullOrEmpty(firstError))
                firstError = msg;
        }

        foreach (var item in manifest.Items)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.Kind))
            {
                RecordFailure("清单包含空条目或未知类型");
                continue;
            }

            try
            {
                if (item.Kind is "dir" or "file")
                {
                    var v = SafetyGate.CheckPath(item.OriginalPath, allowReal);
                    if (!v.Allowed)
                    {
                        RecordFailure($"安全拦截: {item.OriginalPath} ({v.Reason})");
                        continue;
                    }

                    var origCanon = SafetyGate.CanonicalizePath(item.OriginalPath);
                    if (string.IsNullOrEmpty(origCanon))
                    {
                        RecordFailure($"无效目标路径: {item.OriginalPath}");
                        continue;
                    }

                    if (!IsValidBatchChild(item.SavedPath, batchRoot, batchRootReal, out var savedCanon, out var childErr))
                    {
                        RecordFailure($"安全拦截: {childErr} ({item.SavedPath})");
                        continue;
                    }

                    // 目标路径或其叶节点绝不能为符号链接/联接点，防还原写入穿透至受保护目录
                    if (SafetyGate.IsReparsePoint(origCanon))
                    {
                        RecordFailure($"安全拦截: 还原目标为符号链接/联接点，拒绝写入 ({origCanon})");
                        continue;
                    }

                    if (!SafetyGate.TryResolveFinalPath(origCanon, out var origFinal) || string.IsNullOrEmpty(origFinal))
                    {
                        RecordFailure($"安全拦截: 还原目标包含无法解析的重解析点/符号链接，拒绝写入 ({origCanon})");
                        continue;
                    }
                    var finalVerdict = SafetyGate.CheckPath(origFinal, allowReal);
                    if (!finalVerdict.Allowed)
                    {
                        RecordFailure($"安全拦截: 还原目标真实路径越权 ({finalVerdict.Reason})");
                        continue;
                    }

                    if (item.Kind == "dir")
                    {
                        if (!Directory.Exists(savedCanon))
                        {
                            RecordFailure($"备份目录缺失: {savedCanon}");
                            continue;
                        }
                        if (File.Exists(origCanon))
                        {
                            RecordFailure($"冲突跳过: 原路径已存在同名文件，为防覆写未覆盖（备份仍保留）: {origCanon}");
                            continue;
                        }
                        if (Directory.Exists(origCanon) && IsDirectoryNonEmpty(origCanon))
                        {
                            RecordFailure($"冲突跳过: 目标目录已存在且非空，为防覆写新文件已跳过（备份仍保留）: {origCanon}");
                            continue;
                        }

                        if (!apply)
                        {
                            restored++;
                            details.Add($"[dir] {origCanon}");
                            continue;
                        }

                        var parent = Path.GetDirectoryName(origCanon);
                        if (!string.IsNullOrWhiteSpace(parent))
                            Directory.CreateDirectory(parent);

                        // 若目标恰好是已存在的空目录，先移除空壳再原子移动
                        if (Directory.Exists(origCanon) && !IsDirectoryNonEmpty(origCanon))
                            Directory.Delete(origCanon, recursive: false);

                        bool ok;
                        try
                        {
                            Directory.Move(savedCanon, origCanon);
                            ok = true;
                        }
                        catch (Exception ex) when (IsCrossVolumeMoveError(ex, savedCanon, origCanon))
                        {
                            ok = CopyDirectoryNoFollow(savedCanon, origCanon, overwrite: false);
                            if (ok)
                            {
                                RemoveDirectorySafe(savedCanon);
                            }
                            else
                            {
                                // 跨盘复制半途失败：清理刚写入的半成品目标目录，避免下次还原被非空冲突永久阻塞，备份保留在回收站
                                RemoveDirectorySafe(origCanon);
                            }
                        }
                        catch
                        {
                            ok = false;
                        }

                        if (ok)
                        {
                            restored++;
                            details.Add($"已还原: {origCanon}");
                        }
                        else
                        {
                            RecordFailure($"还原目录失败（备份完整保留于回收站）: {origCanon}");
                        }
                    }
                    else
                    {
                        if (!File.Exists(savedCanon))
                        {
                            RecordFailure($"备份文件缺失: {savedCanon}");
                            continue;
                        }
                        if (File.Exists(origCanon) || Directory.Exists(origCanon))
                        {
                            RecordFailure($"冲突跳过: 原路径已存在新文件/目录，为防覆写已跳过（备份仍保留）: {origCanon}");
                            continue;
                        }

                        if (!apply)
                        {
                            restored++;
                            details.Add($"[file] {origCanon}");
                            continue;
                        }

                        var parent = Path.GetDirectoryName(origCanon);
                        if (!string.IsNullOrWhiteSpace(parent))
                            Directory.CreateDirectory(parent);

                        try
                        {
                            File.Move(savedCanon, origCanon, overwrite: false);
                        }
                        catch (Exception ex) when (IsCrossVolumeMoveError(ex, savedCanon, origCanon))
                        {
                            File.Copy(savedCanon, origCanon, overwrite: false);
                            try { File.Delete(savedCanon); } catch { }
                        }

                        restored++;
                        details.Add($"已还原: {origCanon}");
                    }
                }
                else if (item.Kind == "regKey")
                {
                    if (!IsValidBatchChild(item.SavedPath, batchRoot, batchRootReal, out var savedCanon, out var childErr))
                    {
                        RecordFailure($"安全拦截: {childErr} ({item.SavedPath})");
                        continue;
                    }

                    var bakDoc = RegBackupService.ReadBackupFile(savedCanon);
                    if (bakDoc == null || string.IsNullOrWhiteSpace(bakDoc.RootKey))
                    {
                        RecordFailure($"注册表备份文件损坏或缺失: {savedCanon}");
                        continue;
                    }

                    var expectedKey = SafetyGate.NormalizeRegKey(item.OriginalPath);
                    var actualKey = SafetyGate.NormalizeRegKey(bakDoc.RootKey);
                    if (string.IsNullOrEmpty(expectedKey) || !expectedKey.Equals(actualKey, StringComparison.OrdinalIgnoreCase))
                    {
                        RecordFailure($"安全拦截: 注册表备份 RootKey ({actualKey}) 与清单记录 ({expectedKey}) 不一致");
                        continue;
                    }

                    var res = RegBackupService.RestoreBackup(savedCanon, apply: apply, allowReal: allowReal);
                    if (res.Ok)
                    {
                        restored++;
                        details.Add(apply ? $"已还原注册表: {expectedKey}" : $"[regKey] {expectedKey}");
                    }
                    else
                    {
                        RecordFailure($"失败: {expectedKey} ({res.Error})");
                    }
                }
                else if (item.Kind == "regValue")
                {
                    if (item.SavedRegValue == null)
                    {
                        RecordFailure($"损坏条目: 缺失注册表值快照 ({item.OriginalPath} => {item.ValueName})");
                        continue;
                    }

                    var expectedName = item.ValueName ?? "";
                    var actualName = item.SavedRegValue.Name ?? "";
                    if (!string.Equals(expectedName, actualName, StringComparison.OrdinalIgnoreCase))
                    {
                        RecordFailure($"安全拦截: 注册表值快照名称 ({actualName}) 与清单记录 ({expectedName}) 不一致");
                        continue;
                    }

                    if (!RegBackupService.IsValidValueSnapshot(item.SavedRegValue))
                    {
                        RecordFailure($"损坏条目: 注册表值快照类型或内容非法 ({item.OriginalPath} => {expectedName})");
                        continue;
                    }

                    var v = SafetyGate.CheckRegistryValue(item.OriginalPath, actualName, allowReal);
                    if (!v.Allowed)
                    {
                        RecordFailure($"安全拦截: {item.OriginalPath} => {actualName} ({v.Reason})");
                        continue;
                    }

                    if (!apply)
                    {
                        restored++;
                        details.Add($"[regValue] {item.OriginalPath} => {actualName}");
                        continue;
                    }

                    if (RegBackupService.WriteSingleValue(item.OriginalPath, item.SavedRegValue, allowReal))
                    {
                        restored++;
                        details.Add($"已还原注册表值: {item.OriginalPath} => {actualName}");
                    }
                    else
                    {
                        RecordFailure($"还原注册表值失败: {item.OriginalPath} => {actualName}");
                    }
                }
                else
                {
                    RecordFailure($"不支持的清单条目类型: {item.Kind} ({item.OriginalPath})");
                }
            }
            catch (Exception ex)
            {
                RecordFailure($"异常: {item.OriginalPath} ({ex.Message})");
            }
        }

        return new RestoreResultDto
        {
            Ok = failed == 0,
            DryRun = !apply,
            Restored = restored,
            Failed = failed,
            Error = failed > 0 ? firstError : "",
            Summary = apply
                ? $"批次还原完成：成功 {restored} 项，失败 {failed} 项"
                : $"预演校验：可还原 {restored} 项，冲突/拦截 {failed} 项（目标：{manifest.TargetName}）",
            Details = details
        };
    }

    public static List<RecoveryItemDto> ListAllRecoveryItems()
    {
        var list = new List<RecoveryItemDto>();

        // 1. 残留清理批次
        var trashRoot = CorePaths.TrashRootDir;
        if (Directory.Exists(trashRoot) && !SafetyGate.IsReparsePoint(trashRoot))
        {
            IEnumerable<string> batchDirs;
            try { batchDirs = Directory.EnumerateDirectories(trashRoot).ToList(); }
            catch { batchDirs = Array.Empty<string>(); }

            foreach (var dir in batchDirs)
            {
                try
                {
                    if (SafetyGate.IsReparsePoint(dir)) continue;
                    var mf = Path.Combine(dir, "manifest.json");
                    if (SafetyGate.IsReparsePoint(mf)) continue;
                    var m = ReadManifest(mf);
                    if (m == null || m.Items == null) continue;
                    var sizeKb = CalcDirectorySizeKb(dir);
                    list.Add(new RecoveryItemDto
                    {
                        Id = "batch:" + Path.GetFileName(dir),
                        Kind = "batch",
                        KindLabel = "清理批次",
                        TargetName = m.TargetName,
                        Created = m.Created,
                        Summary = $"{m.Items.Count} 项 · {FormatSize(sizeKb)}",
                        FilePath = mf,
                        ItemCount = m.Items.Count,
                        SizeKb = sizeKb
                    });
                }
                catch
                {
                    // 跳过单个损坏或无权限批次目录
                }
            }
        }

        // 2. 卸载前注册表备份
        var bakRoot = CorePaths.BackupRootDir;
        if (Directory.Exists(bakRoot) && !SafetyGate.IsReparsePoint(bakRoot))
        {
            var stack = new Stack<string>();
            stack.Push(bakRoot);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                try
                {
                    foreach (var sub in Directory.EnumerateDirectories(cur))
                    {
                        if (!SafetyGate.IsReparsePoint(sub))
                            stack.Push(sub);
                    }
                    foreach (var file in Directory.EnumerateFiles(cur, "*.regbak.json"))
                    {
                        try
                        {
                            if (SafetyGate.IsReparsePoint(file)) continue;
                            var doc = RegBackupService.ReadBackupFile(file);
                            if (doc == null || doc.Keys == null) continue;
                            var vals = doc.Keys.Sum(k => k?.Values?.Count ?? 0);
                            list.Add(new RecoveryItemDto
                            {
                                Id = "reg:" + Path.GetFileName(file),
                                Kind = "regBackup",
                                KindLabel = "卸载前注册表备份",
                                TargetName = doc.TargetName,
                                Created = doc.Created,
                                Summary = $"{doc.Keys.Count} 键 / {vals} 值",
                                FilePath = file,
                                ItemCount = doc.Keys.Count,
                                SizeKb = (new FileInfo(file).Length + 1023) / 1024
                            });
                        }
                        catch
                        {
                            // 跳过单个损坏或无权限备份文件
                        }
                    }
                }
                catch
                {
                    // 跳过无权限子目录
                }
            }
        }

        return list.OrderByDescending(x => x.Created, StringComparer.Ordinal).ToList();
    }

    public static string FormatSize(long kb)
    {
        if (kb <= 0) return "0 B";
        if (kb >= 1024 * 1024) return $"{kb / (1024.0 * 1024.0):F2} GB";
        if (kb >= 1024) return $"{kb / 1024.0:F1} MB";
        return $"{kb} KB";
    }
}

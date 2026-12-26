using System.Text.Json;

namespace OpenUninstall.Core;

/// <summary>
/// 独立批次回收站与 manifest.json 一键回滚服务：
/// 文件/目录/注册表键/单注册表值均纳入统一批次清单，安全删除且支持无覆写冲突检测与防软链逃逸的完整还原。
/// </summary>
public static partial class RollbackTrashService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public sealed class ManifestEntry
    {
        public string State { get; set; } = "saved";
        public string PayloadHash { get; set; } = "";
        public string EntryHash { get; set; } = "";
        public string Kind { get; set; } = ""; // dir / file / regKey / regValue
        public string OriginalPath { get; set; } = "";
        public string SavedPath { get; set; } = "";
        public string ValueName { get; set; } = "";
        public RegBackupService.RegValueSnapshot? SavedRegValue { get; set; }
    }

    public sealed class TrashManifest
    {
        public int Format { get; set; } = 1;
        public bool Complete { get; set; }
        public string Created { get; set; } = "";
        public string TargetName { get; set; } = "";
        public string TrashDir { get; set; } = "";
        public List<ManifestEntry> Items { get; set; } = new();
    }

    public static string CreateBatchDir(string targetName)
    {
        var root = CorePaths.TrashRootDir;
        Directory.CreateDirectory(root);
        if (SafetyGate.IsReparsePoint(root) || !SafetyGate.TryResolveFinalPath(root, out var actualRoot)
            || !string.Equals(actualRoot, SafetyGate.CanonicalizePath(root), StringComparison.OrdinalIgnoreCase))
            throw new IOException("无法验证回收站根目录，已停止操作");
        var candidate = Path.Combine(root,
            $"{DateTime.Now:yyyyMMdd-HHmmss}_{CorePaths.SanitizeFileName(targetName)}_{Guid.NewGuid():N}");
        if (Path.Exists(candidate)) throw new IOException("批次目录已存在");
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

    internal static bool CopyDirectoryNoFollow(string srcDir, string dstDir, bool overwrite = false)
    {
        if (SafetyGate.IsReparsePoint(srcDir))
            return false;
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
                    return false;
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
                    return false;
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

    internal static bool RemoveDirectorySafe(string dir)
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

    internal static string PayloadPath(string source, string trashDir, int index) =>
        Path.Combine(trashDir, $"{index}_{CorePaths.SanitizeFileName(Path.GetFileName(source))}");

    public static bool MovePathToTrash(string srcPath, string trashDir, int index,
        out string savedPath, out bool isDir, bool allowReal = true)
        => MoveChecked(srcPath, trashDir, index, out savedPath, out isDir, allowReal, null);

    internal static bool MoveChecked(string srcPath, string trashDir, int index, out string savedPath,
        out bool isDir, bool allowReal, bool? expectDirectory, string? expectedFingerprint = null)
    {
        savedPath = "";
        isDir = false;
        if (!SafetyGate.IsLiteralAbsolutePath(srcPath) || !SafetyGate.IsLiteralAbsolutePath(trashDir) ||
            !SafetyGate.CheckPath(srcPath, allowReal).Allowed)
            return false;
        var source = SafetyGate.CanonicalizePath(srcPath);
        var batch = SafetyGate.CanonicalizePath(trashDir);
        isDir = Directory.Exists(source);
        if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(batch) || !Directory.Exists(batch) ||
            (expectDirectory.HasValue && expectDirectory.Value != isDir) || (!isDir && !File.Exists(source)) ||
            SafetyGate.IsReparsePoint(source) || SafetyGate.IsReparsePoint(batch) ||
            !SafetyGate.TryResolveFinalPath(batch, out var actualBatch) ||
            !batch.Equals(actualBatch, StringComparison.OrdinalIgnoreCase) ||
            SafetyGate.PathHasPrefix(batch, source) || SafetyGate.PathHasPrefix(source, batch))
            return false;
        var destination = PayloadPath(source, batch, index);
        return Transfer(source, destination, isDir, out savedPath, expectedFingerprint: expectedFingerprint);
    }

    public static void SaveManifest(string manifestPath, TrashManifest manifest)
    {
        var dir = Path.GetDirectoryName(manifestPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var tmp = manifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var created = false;
        try
        {
            if (!SafetyGate.IsLiteralAbsolutePath(manifestPath) || Directory.Exists(manifestPath) ||
                string.IsNullOrEmpty(dir) || SafetyGate.IsReparsePoint(dir) || SafetyGate.IsReparsePoint(manifestPath) ||
                !SafetyGate.TryResolveFinalPath(dir, out var physical) ||
                !SafetyGate.CanonicalizePath(dir).Equals(physical, StringComparison.OrdinalIgnoreCase))
                throw new IOException("清单目录无法核实");
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                JsonSerializer.Serialize(stream, manifest, JsonOpts);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, manifestPath, overwrite: true);
            created = false;
        }
        finally
        {
            if (created) File.Delete(tmp);
        }
    }

    public static TrashManifest? ReadManifest(string manifestPath)
    {
        if (!File.Exists(manifestPath)) return null;
        try
        {
            if (!SafetyGate.IsLiteralAbsolutePath(manifestPath) || SafetyGate.IsReparsePoint(manifestPath)) return null;
            using var stream = File.OpenRead(manifestPath);
            using var doc = JsonDocument.Parse(stream);
            RegBackupService.RejectRepeatedFields(doc.RootElement);
            return doc.Deserialize<TrashManifest>(JsonOpts);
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
        if (!SafetyGate.IsLiteralAbsolutePath(savedPath) || string.IsNullOrEmpty(batchRoot) || string.IsNullOrEmpty(savedCanon))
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

    public static RestoreResultDto RestoreBatch(string manifestPath, bool apply, bool allowReal)
    {
        var manifest = ReadManifest(manifestPath);
        if (manifest == null || manifest.Format is not (1 or 2 or 3) || manifest.Items == null || manifest.Items.Count == 0 ||
            SafetyGate.IsReparsePoint(manifestPath))
            return new RestoreResultDto { Ok = false, DryRun = !apply, Error = "无法读取或损坏的批次清单 manifest.json" };

        var batchRoot = SafetyGate.CanonicalizePath(Path.GetDirectoryName(manifestPath));
        if (string.IsNullOrEmpty(batchRoot) ||
            !SafetyGate.TryResolveFinalPath(batchRoot, out var batchRootReal) ||
            string.IsNullOrEmpty(batchRootReal) || !batchRoot.Equals(batchRootReal, StringComparison.OrdinalIgnoreCase))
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

        var persisting = false;
        void RecordState(ManifestEntry item, string state)
        {
            item.State = state;
            persisting = true;
            SaveManifest(manifestPath, manifest);
            persisting = false;
        }

        foreach (var item in manifest.Items)
        {
            if (item != null && (manifest.Format >= 3 || !string.IsNullOrEmpty(item.EntryHash)) &&
                (item.PayloadHash?.Length != 64 || item.EntryHash != Fingerprint.Entry(item)))
            {
                RecordFailure("恢复清单条目校验失败，请人工检查备份");
                continue;
            }
            if (item?.State == "restored")
            {
                details.Add($"已还原，未重复写入: {item.OriginalPath}");
                continue;
            }
            if (item == null || item.State is not ("prepared" or "saved" or "restoring") || string.IsNullOrWhiteSpace(item.Kind))
            {
                RecordFailure("清单包含空条目或未知类型");
                continue;
            }

            try
            {
                if (item.Kind is "dir" or "file")
                {
                    if (!SafetyGate.IsLiteralAbsolutePath(item.OriginalPath))
                    {
                        RecordFailure("无法确定还原目标的字面路径");
                        continue;
                    }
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

                    var directory = item.Kind == "dir";
                    if (item.State == "restoring" && !Path.Exists(savedCanon) &&
                        item.EntryHash == Fingerprint.Entry(item) &&
                        (directory ? Directory.Exists(origCanon) : File.Exists(origCanon)) &&
                        item.PayloadHash == Fingerprint.Tree(origCanon, directory))
                    {
                        // A crash after publication but before checkpointing. Confirm
                        // the exact content, never overwrite an existing destination.
                        if (apply) RecordState(item, "restored");
                        details.Add($"已验证先前还原的内容，无须重复写入: {origCanon}");
                        continue;
                    }
                    if (!(directory ? Directory.Exists(savedCanon) : File.Exists(savedCanon)) ||
                        string.Equals(savedCanon, SafetyGate.CanonicalizePath(manifestPath), StringComparison.OrdinalIgnoreCase) ||
                        (directory && SafetyGate.DirectoryContainsKernelDriver(savedCanon)))
                    {
                        RecordFailure($"备份不完整、缺失或无法安全检查: {savedCanon}");
                        continue;
                    }
                    if (Path.Exists(origCanon) || SafetyGate.PathHasPrefix(batchRootReal, origFinal) ||
                        SafetyGate.PathHasPrefix(origFinal, batchRootReal))
                    {
                        RecordFailure($"冲突跳过: 原路径已存在或与回收站重叠，备份保留: {origCanon}");
                        continue;
                    }
                    var actualHash = Fingerprint.Tree(savedCanon, directory);
                    if ((manifest.Format >= 3 || !string.IsNullOrEmpty(item.PayloadHash)) && item.PayloadHash != actualHash)
                    {
                        RecordFailure($"备份内容校验失败，已保留待核对的副本: {savedCanon}");
                        continue;
                    }
                    if (!apply)
                    {
                        restored++;
                        details.Add($"[{item.Kind}] {origCanon}");
                        continue;
                    }
                    item.PayloadHash = actualHash;
                    item.EntryHash = Fingerprint.Entry(item);
                    RecordState(item, "restoring");
                    Directory.CreateDirectory(Path.GetDirectoryName(origCanon)!);
                    if (!SafetyGate.CheckPath(origCanon, allowReal).Allowed ||
                        !Transfer(savedCanon, origCanon, directory, out var published, expectedFingerprint: actualHash))
                    {
                        RecordFailure($"还原失败或未能完成备份转移，请检查两端文件: {origCanon}");
                        continue;
                    }
                    if (Fingerprint.Tree(published, directory) != item.PayloadHash)
                    {
                        RecordFailure($"转移完成但校验失败，请保留现场并人工检查: {origCanon}");
                        continue;
                    }
                    restored++;
                    details.Add($"已还原: {published}");
                }
                else if (item.Kind == "regKey")
                {
                    if (!IsValidBatchChild(item.SavedPath, batchRoot, batchRootReal, out var savedCanon, out var childErr))
                    {
                        RecordFailure($"安全拦截: {childErr} ({item.SavedPath})");
                        continue;
                    }

                    var expectedKey = SafetyGate.NormalizeRegKey(item.OriginalPath);
                    if (apply) RecordState(item, "restoring");
                    var res = RegBackupService.RestoreBackup(savedCanon, apply, allowReal, expectedKey,
                        manifest.Format >= 2 ? Microsoft.Win32.RegistryView.Registry64 : null,
                        manifest.Format >= 3 || !string.IsNullOrEmpty(item.EntryHash) ? item.PayloadHash : null);
                    if (res.Ok)
                    {
                        restored++;
                        details.Add(apply ? $"已还原注册表: {expectedKey}" : $"[regKey] {expectedKey}");
                    }
                    else
                    {
                        RecordFailure($"失败: {expectedKey} ({res.Error})");
                        continue;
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

                    if (apply) RecordState(item, "restoring");
                    var result = RegBackupService.RestoreSingleValue(item.OriginalPath, item.SavedRegValue, apply, allowReal);
                    if (!result.Ok)
                    {
                        RecordFailure($"注册表值无法还原: {item.OriginalPath} => {actualName} ({result.Error})");
                        continue;
                    }
                    restored++;
                    details.Add($"[regValue] {item.OriginalPath} => {actualName}");
                }
                else
                {
                    RecordFailure($"不支持的清单条目类型: {item.Kind} ({item.OriginalPath})");
                    continue;
                }
                if (apply) RecordState(item, "restored");
            }
            catch (Exception ex)
            {
                RecordFailure($"异常: {item.OriginalPath} ({ex.Message})");
                if (persisting)
                {
                    details.Add("无法更新恢复清单，已中止本批次，请解除占用后重试");
                    break;
                }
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
                        KindLabel = m.Format >= 2 && !m.Complete ? "清理中断，需检查" : "清理批次",
                        TargetName = m.TargetName,
                        Created = m.Created,
                        Summary = $"待还原 {m.Items.Count(x => x?.State != "restored")} / {m.Items.Count} 项 · {FormatSize(sizeKb)}",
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
                                Id = "reg:" + Path.GetRelativePath(bakRoot, file),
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

using System.Text.Json;

namespace OpenUninstall.Core;

/// <summary>
/// 独立批次回收站与 manifest.json 一键回滚服务：
/// 文件/目录/注册表键/单注册表值均纳入统一批次清单，安全删除且支持完整还原。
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
                    try { totalBytes += new FileInfo(f).Length; } catch { }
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

    public static bool CopyDirectoryNoFollow(string srcDir, string dstDir)
    {
        if (SafetyGate.IsReparsePoint(srcDir))
            return true;

        Directory.CreateDirectory(dstDir);
        var ok = true;
        foreach (var file in Directory.EnumerateFiles(srcDir))
        {
            var destFile = Path.Combine(dstDir, Path.GetFileName(file));
            try { File.Copy(file, destFile, overwrite: true); }
            catch { ok = false; }
        }
        foreach (var sub in Directory.EnumerateDirectories(srcDir))
        {
            if (SafetyGate.IsReparsePoint(sub))
                continue;
            var destSub = Path.Combine(dstDir, Path.GetFileName(sub));
            if (!CopyDirectoryNoFollow(sub, destSub))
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

    public static bool MovePathToTrash(string srcPath, string trashDir, int index, out string savedPath, out bool isDir)
    {
        savedPath = string.Empty;
        isDir = Directory.Exists(srcPath);
        var isFile = !isDir && File.Exists(srcPath);
        if (!isDir && !isFile)
            return false;

        var canonical = SafetyGate.CanonicalizePath(srcPath);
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

        // 同盘原子移动优先
        try
        {
            if (isDir)
                Directory.Move(canonical, savedPath);
            else
                File.Move(canonical, savedPath, overwrite: true);
            return true;
        }
        catch
        {
            // 跨盘回退：完整复制到回收站后再删源文件
        }

        if (isDir)
        {
            var copied = CopyDirectoryNoFollow(canonical, savedPath);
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
            File.Copy(canonical, savedPath, overwrite: true);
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
        var tmp = manifestPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(manifest, JsonOpts));
        File.Move(tmp, manifestPath, overwrite: true);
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

    public static RestoreResultDto RestoreBatch(string manifestPath, bool apply, bool allowReal)
    {
        var manifest = ReadManifest(manifestPath);
        if (manifest == null)
            return new RestoreResultDto { Ok = false, DryRun = !apply, Error = "无法读取批次清单 manifest.json" };

        if (!apply)
        {
            return new RestoreResultDto
            {
                Ok = true,
                DryRun = true,
                Restored = manifest.Items.Count,
                Summary = $"预计还原 {manifest.Items.Count} 项（目标：{manifest.TargetName}）",
                Details = manifest.Items.Select(i => $"[{i.Kind}] {i.OriginalPath}{(string.IsNullOrEmpty(i.ValueName) ? "" : " => " + i.ValueName)}").ToList()
            };
        }

        var batchRoot = SafetyGate.CanonicalizePath(Path.GetDirectoryName(manifestPath));
        var restored = 0;
        var failed = 0;
        var details = new List<string>();

        foreach (var item in manifest.Items)
        {
            try
            {
                if (item.Kind is "dir" or "file")
                {
                    var v = SafetyGate.CheckPath(item.OriginalPath, allowReal);
                    if (!v.Allowed)
                    {
                        failed++;
                        details.Add($"安全拦截: {item.OriginalPath} ({v.Reason})");
                        continue;
                    }

                    // 防止被篡改的 manifest.json 指向回收站批次目录以外的源文件
                    var savedCanon = SafetyGate.CanonicalizePath(item.SavedPath);
                    if (string.IsNullOrEmpty(batchRoot) || !SafetyGate.PathHasPrefix(savedCanon, batchRoot))
                    {
                        failed++;
                        details.Add($"安全拦截: 备份源路径不在当前回收站批次目录内 ({item.SavedPath})");
                        continue;
                    }

                    var parent = Path.GetDirectoryName(item.OriginalPath);
                    if (!string.IsNullOrWhiteSpace(parent))
                        Directory.CreateDirectory(parent);

                    bool ok;
                    if (item.Kind == "dir")
                    {
                        if (!Directory.Exists(savedCanon)) { failed++; continue; }
                        try { Directory.Move(savedCanon, item.OriginalPath); ok = true; }
                        catch { ok = CopyDirectoryNoFollow(savedCanon, item.OriginalPath) && RemoveDirectorySafe(savedCanon); }
                    }
                    else
                    {
                        if (!File.Exists(savedCanon)) { failed++; continue; }
                        try { File.Move(savedCanon, item.OriginalPath, overwrite: true); ok = true; }
                        catch
                        {
                            File.Copy(savedCanon, item.OriginalPath, overwrite: true);
                            File.Delete(savedCanon);
                            ok = true;
                        }
                    }

                    if (ok) { restored++; details.Add($"已还原: {item.OriginalPath}"); }
                    else failed++;
                }
                else if (item.Kind == "regKey")
                {
                    var savedCanon = SafetyGate.CanonicalizePath(item.SavedPath);
                    if (string.IsNullOrEmpty(batchRoot) || !SafetyGate.PathHasPrefix(savedCanon, batchRoot))
                    {
                        failed++;
                        details.Add($"安全拦截: 注册表备份文件不在当前批次目录内 ({item.SavedPath})");
                        continue;
                    }
                    var res = RegBackupService.RestoreBackup(savedCanon, apply: true, allowReal: allowReal);
                    if (res.Ok) { restored++; details.Add($"已还原注册表: {item.OriginalPath}"); }
                    else { failed++; details.Add($"失败: {item.OriginalPath} ({res.Error})"); }
                }
                else if (item.Kind == "regValue" && item.SavedRegValue != null)
                {
                    var v = SafetyGate.CheckRegistryValue(item.OriginalPath, item.ValueName, allowReal);
                    if (!v.Allowed) { failed++; continue; }
                    if (RegBackupService.WriteSingleValue(item.OriginalPath, item.SavedRegValue))
                    {
                        restored++;
                        details.Add($"已还原注册表值: {item.OriginalPath} => {item.ValueName}");
                    }
                    else failed++;
                }
            }
            catch (Exception ex)
            {
                failed++;
                details.Add($"异常: {item.OriginalPath} ({ex.Message})");
            }
        }

        return new RestoreResultDto
        {
            Ok = failed == 0,
            DryRun = false,
            Restored = restored,
            Failed = failed,
            Summary = $"批次还原完成：成功 {restored} 项，失败 {failed} 项",
            Details = details
        };
    }

    public static List<RecoveryItemDto> ListAllRecoveryItems()
    {
        var list = new List<RecoveryItemDto>();

        // 1. 残留清理批次
        var trashRoot = CorePaths.TrashRootDir;
        if (Directory.Exists(trashRoot))
        {
            foreach (var dir in Directory.EnumerateDirectories(trashRoot))
            {
                var mf = Path.Combine(dir, "manifest.json");
                var m = ReadManifest(mf);
                if (m == null) continue;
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
        }

        // 2. 卸载前注册表备份
        var bakRoot = CorePaths.BackupRootDir;
        if (Directory.Exists(bakRoot))
        {
            foreach (var file in Directory.EnumerateFiles(bakRoot, "*.regbak.json", SearchOption.AllDirectories))
            {
                var doc = RegBackupService.ReadBackupFile(file);
                if (doc == null) continue;
                var vals = doc.Keys.Sum(k => k.Values.Count);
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

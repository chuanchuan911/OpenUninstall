using System.Text.Json;
using Microsoft.Win32;

namespace OpenUninstall.Core;

/// <summary>
/// 全类型无损注册表备份与恢复服务（JSON 格式，Fail-Closed）：
/// 完整保留 REG_SZ / REG_EXPAND_SZ / REG_MULTI_SZ / 无符号 DWORD / QWORD / REG_BINARY / REG_NONE、
/// 空默认值及特殊字符键名/值名；遇未知类型或无权限子项拒绝判定成功；恢复前全量预校验且强制通过 SafetyGate。
/// </summary>
public static class RegBackupService
{
    private const int MaxDepth = 64;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public sealed class RegValueSnapshot
    {
        public string Name { get; set; } = "";
        public string Kind { get; set; } = "String"; // String / ExpandString / MultiString / DWord / QWord / Binary / None
        public string? StringValue { get; set; }
        public string[]? MultiStringValue { get; set; }
        public ulong? NumericValue { get; set; }
        public string? Base64Value { get; set; }
    }

    public sealed class RegKeySnapshot
    {
        public string RelativePath { get; set; } = "";
        public List<RegValueSnapshot> Values { get; set; } = new();
    }

    public sealed class RegBackupFile
    {
        public int Format { get; set; } = 2;
        public string Tool { get; set; } = "OpenUninstall";
        public string Created { get; set; } = "";
        public string TargetName { get; set; } = "";
        public string RootKey { get; set; } = "";
        public string View { get; set; } = "Registry64";
        public List<RegKeySnapshot> Keys { get; set; } = new();
    }

    private static string GetRegKeyLeafName(string normKey)
    {
        if (string.IsNullOrEmpty(normKey))
            return "registry";
        var idx = normKey.LastIndexOf('\\');
        return idx >= 0 && idx + 1 < normKey.Length ? normKey[(idx + 1)..] : normKey;
    }

    public static bool TrySplitRoot(string fullKey, out RegistryHive hive, out string subPath)
    {
        hive = default;
        subPath = string.Empty;
        var norm = SafetyGate.NormalizeRegKey(fullKey);
        var idx = norm.IndexOf('\\');
        if (idx <= 0 || idx >= norm.Length - 1)
            return false;

        var head = norm[..idx].ToUpperInvariant();
        subPath = norm[(idx + 1)..].Trim('\\');
        if (string.IsNullOrEmpty(subPath))
            return false;

        switch (head)
        {
            case "HKEY_LOCAL_MACHINE": hive = RegistryHive.LocalMachine; return true;
            case "HKEY_CURRENT_USER": hive = RegistryHive.CurrentUser; return true;
            case "HKEY_CLASSES_ROOT": hive = RegistryHive.ClassesRoot; return true;
            case "HKEY_USERS": hive = RegistryHive.Users; return true;
            case "HKEY_CURRENT_CONFIG": hive = RegistryHive.CurrentConfig; return true;
            default: return false;
        }
    }

    public static RegistryKey? OpenKey(string fullKey, bool writable, RegistryView view = RegistryView.Registry64)
    {
        if (!TrySplitRoot(fullKey, out var hive, out var subPath))
            return null;
        using var baseKey = RegistryKey.OpenBaseKey(hive, view);
        return baseKey.OpenSubKey(subPath, writable);
    }

    public static RegistryKey? CreateKey(string fullKey, RegistryView view = RegistryView.Registry64)
    {
        if (!TrySplitRoot(fullKey, out var hive, out var subPath))
            return null;
        using var baseKey = RegistryKey.OpenBaseKey(hive, view);
        return baseKey.CreateSubKey(subPath, writable: true);
    }

    public static bool KeyExists(string fullKey, RegistryView view = RegistryView.Registry64)
    {
        try
        {
            using var k = OpenKey(fullKey, writable: false, view);
            return k != null;
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsAmbiguousHkcrMergedKey(string fullKey, RegistryView view = RegistryView.Registry64)
    {
        if (!TrySplitRoot(fullKey, out var hive, out var subPath) || hive != RegistryHive.ClassesRoot)
            return false;

        var inCu = KeyExists($@"HKEY_CURRENT_USER\SOFTWARE\Classes\{subPath}", view);
        var inLm = KeyExists($@"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\{subPath}", view);
        return inCu && inLm;
    }

    public static bool DeleteKeyTree(string fullKey, bool allowReal = true, RegistryView view = RegistryView.Registry64)
    {
        // 纵深防御：即使直接调用底层删除接口，也必须通过 SafetyGate 永久红线校验
        var verdict = SafetyGate.CheckRegistryKey(fullKey, allowReal);
        if (!verdict.Allowed)
            return false;

        // HKCR 是 HKCU\Software\Classes 与 HKLM\Software\Classes 的合并视图：若同一子键同时存在于两棵根树，拒绝直接删 HKCR 防不对称破坏
        if (IsAmbiguousHkcrMergedKey(fullKey, view))
            return false;

        if (!TrySplitRoot(fullKey, out var hive, out var subPath))
            return false;
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            baseKey.DeleteSubKeyTree(subPath, throwOnMissingSubKey: false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryCaptureSingleValue(
        string fullKey,
        string valueName,
        out bool valueExists,
        out RegValueSnapshot? snapshot,
        RegistryView view = RegistryView.Registry64)
    {
        valueExists = false;
        snapshot = null;
        try
        {
            using var key = OpenKey(fullKey, writable: false, view);
            if (key == null)
                return false;

            var names = key.GetValueNames();
            var targetName = valueName ?? "";
            if (!names.Any(n => string.Equals(n, targetName, StringComparison.OrdinalIgnoreCase)))
                return true; // 键存在但该值已不存在

            valueExists = true;
            var raw = key.GetValue(targetName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (raw == null)
                return false;

            var kind = key.GetValueKind(targetName);
            return TryToSnapshot(targetName, kind, raw, out snapshot);
        }
        catch
        {
            return false;
        }
    }

    public static RegValueSnapshot? CaptureSingleValue(string fullKey, string valueName, RegistryView view = RegistryView.Registry64)
    {
        return TryCaptureSingleValue(fullKey, valueName, out var exists, out var snap, view) && exists
            ? snap
            : null;
    }

    public static bool WriteSingleValue(string fullKey, RegValueSnapshot snap, bool allowReal = true, RegistryView view = RegistryView.Registry64)
    {
        if (snap == null)
            return false;

        var verdict = SafetyGate.CheckRegistryValue(fullKey, snap.Name, allowReal);
        if (!verdict.Allowed)
            return false;

        if (!TryPrepareSnapshotValue(snap, out var kind, out var nativeVal))
            return false;

        try
        {
            using var key = CreateKey(fullKey, view);
            if (key == null) return false;
            key.SetValue(snap.Name ?? "", nativeVal, kind);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryToSnapshot(string name, RegistryValueKind kind, object val, out RegValueSnapshot? snap)
    {
        snap = null;
        var candidate = new RegValueSnapshot { Name = name ?? "", Kind = kind.ToString() };
        switch (kind)
        {
            case RegistryValueKind.String:
            case RegistryValueKind.ExpandString:
                if (val is not string sVal) return false;
                candidate.StringValue = sVal;
                snap = candidate;
                return true;

            case RegistryValueKind.MultiString:
                if (val is not string[] arr) return false;
                candidate.MultiStringValue = arr;
                snap = candidate;
                return true;

            case RegistryValueKind.DWord:
                if (val is int i32)
                    candidate.NumericValue = unchecked((uint)i32);
                else if (val is uint u32)
                    candidate.NumericValue = u32;
                else
                    return false; // 拒绝非标准长度/损坏 DWORD，保持 Fail-Closed
                snap = candidate;
                return true;

            case RegistryValueKind.QWord:
                if (val is long i64)
                    candidate.NumericValue = unchecked((ulong)i64);
                else if (val is ulong u64)
                    candidate.NumericValue = u64;
                else
                    return false;
                snap = candidate;
                return true;

            case RegistryValueKind.Binary:
            case RegistryValueKind.None:
                if (val is not byte[] bytes) return false;
                candidate.Base64Value = Convert.ToBase64String(bytes);
                snap = candidate;
                return true;

            case RegistryValueKind.Unknown:
            default:
                // 未知或特殊内核类型（如 REG_LINK / REG_RESOURCE_LIST）拒绝伪装为 Binary，保持 Fail-Closed
                return false;
        }
    }

    public static bool IsValidValueSnapshot(RegValueSnapshot? snap)
    {
        return TryPrepareSnapshotValue(snap, out _, out _);
    }

    private static bool TryPrepareSnapshotValue(RegValueSnapshot? snap, out RegistryValueKind kind, out object nativeVal)
    {
        kind = RegistryValueKind.Unknown;
        nativeVal = "";
        if (snap == null || string.IsNullOrWhiteSpace(snap.Kind))
            return false;
        if (snap.Name != null && snap.Name.Contains('\0'))
            return false;

        if (!Enum.TryParse<RegistryValueKind>(snap.Kind, ignoreCase: true, out kind) ||
            kind == RegistryValueKind.Unknown)
            return false;

        switch (kind)
        {
            case RegistryValueKind.String:
            case RegistryValueKind.ExpandString:
                if (snap.StringValue is null)
                    return false;
                nativeVal = snap.StringValue;
                return true;

            case RegistryValueKind.MultiString:
                if (snap.MultiStringValue is null || snap.MultiStringValue.Any(s => s is null))
                    return false;
                nativeVal = snap.MultiStringValue;
                return true;

            case RegistryValueKind.DWord:
                if (snap.NumericValue is null || snap.NumericValue.Value > uint.MaxValue)
                    return false;
                nativeVal = unchecked((int)(uint)snap.NumericValue.Value);
                return true;

            case RegistryValueKind.QWord:
                if (snap.NumericValue is null)
                    return false;
                nativeVal = unchecked((long)snap.NumericValue.Value);
                return true;

            case RegistryValueKind.Binary:
            case RegistryValueKind.None:
                if (snap.Base64Value is null)
                    return false;
                try
                {
                    nativeVal = snap.Base64Value.Length == 0
                        ? Array.Empty<byte>()
                        : Convert.FromBase64String(snap.Base64Value);
                    return true;
                }
                catch
                {
                    return false;
                }

            default:
                return false;
        }
    }

    private static void BackupRecursive(RegistryKey key, string relPath, int depth, List<RegKeySnapshot> output, ref int skippedCount)
    {
        if (depth > MaxDepth)
        {
            skippedCount++;
            return;
        }

        var ks = new RegKeySnapshot { RelativePath = relPath };
        string[] valueNames;
        try
        {
            valueNames = key.GetValueNames();
        }
        catch
        {
            skippedCount++;
            return;
        }

        foreach (var vName in valueNames)
        {
            try
            {
                var raw = key.GetValue(vName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (raw == null)
                {
                    skippedCount++;
                    continue;
                }
                var kind = key.GetValueKind(vName);
                if (TryToSnapshot(vName, kind, raw, out var snap) && snap != null)
                    ks.Values.Add(snap);
                else
                    skippedCount++;
            }
            catch
            {
                skippedCount++;
            }
        }
        output.Add(ks);

        string[] subNames;
        try
        {
            subNames = key.GetSubKeyNames();
        }
        catch
        {
            skippedCount++;
            return;
        }

        foreach (var subName in subNames)
        {
            try
            {
                using var sub = key.OpenSubKey(subName, writable: false);
                if (sub != null)
                    BackupRecursive(sub, relPath + "\\" + subName, depth + 1, output, ref skippedCount);
                else
                    skippedCount++;
            }
            catch
            {
                skippedCount++;
            }
        }
    }

    public static (bool Ok, int Keys, int Values) BackupKey(
        string fullKey,
        string filePath,
        string targetName = "",
        RegistryView view = RegistryView.Registry64)
    {
        var norm = SafetyGate.NormalizeRegKey(fullKey);
        if (string.IsNullOrEmpty(norm))
            return (false, 0, 0);

        RegistryKey? root;
        try
        {
            root = OpenKey(norm, writable: false, view);
        }
        catch
        {
            return (false, 0, 0);
        }

        using (root)
        {
            if (root == null)
                return (false, 0, 0);

            var doc = new RegBackupFile
            {
                Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                TargetName = string.IsNullOrWhiteSpace(targetName) ? GetRegKeyLeafName(norm) : targetName,
                RootKey = norm,
                View = view.ToString()
            };

            var skipped = 0;
            BackupRecursive(root, "", 0, doc.Keys, ref skipped);
            // 严格无损 Fail-Closed：若有子键/值无权限读取、遇不支持的值类型或超过深度截断，则拒绝判定备份成功！
            if (skipped > 0)
                return (false, doc.Keys.Count, doc.Keys.Sum(k => k.Values.Count));

            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            // 原子写入（唯一 .tmp 落盘再替换，防并发碰撞或断电损坏 JSON）
            var tmpFile = filePath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try
            {
                File.WriteAllText(tmpFile, JsonSerializer.Serialize(doc, JsonOpts));
                File.Move(tmpFile, filePath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
            }

            var valCount = doc.Keys.Sum(k => k.Values.Count);
            return (true, doc.Keys.Count, valCount);
        }
    }

    public static RegBackupFile? ReadBackupFile(string filePath)
    {
        if (!File.Exists(filePath)) return null;
        try
        {
            return JsonSerializer.Deserialize<RegBackupFile>(File.ReadAllText(filePath), JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    private static bool TryParseView(string? viewName, out RegistryView view)
    {
        if (string.IsNullOrWhiteSpace(viewName) ||
            string.Equals(viewName, "Registry64", StringComparison.OrdinalIgnoreCase))
        {
            view = RegistryView.Registry64;
            return true;
        }
        if (string.Equals(viewName, "Registry32", StringComparison.OrdinalIgnoreCase))
        {
            view = RegistryView.Registry32;
            return true;
        }
        view = RegistryView.Registry64;
        return false;
    }

    public static RestoreResultDto RestoreBackup(string filePath, bool apply, bool allowReal)
    {
        var doc = ReadBackupFile(filePath);
        if (doc == null || string.IsNullOrWhiteSpace(doc.RootKey) || doc.Keys == null || doc.Keys.Count == 0)
            return new RestoreResultDto { Ok = false, DryRun = !apply, Error = "无法解析、为空或损坏的注册表备份文件" };

        if (!TryParseView(doc.View, out var view))
            return new RestoreResultDto { Ok = false, DryRun = !apply, Error = $"注册表备份文件包含非法视图声明：{doc.View}" };

        var rootNorm = SafetyGate.NormalizeRegKey(doc.RootKey);
        var rootVerdict = SafetyGate.CheckRegistryKey(rootNorm, allowReal);
        if (!rootVerdict.Allowed)
            return new RestoreResultDto { Ok = false, DryRun = !apply, Error = "安全闸门拒绝：" + rootVerdict.Reason };

        // 写前全量预校验（Fail-Closed）：确保没有任何条目逃逸 RootKey、触碰受保护键或含损坏值快照
        var prepared = new List<(string FullPath, List<(string Name, RegistryValueKind Kind, object Val)> Values)>(doc.Keys.Count);
        foreach (var kSnap in doc.Keys)
        {
            if (kSnap == null || kSnap.RelativePath == null || kSnap.Values == null)
                return new RestoreResultDto { Ok = false, DryRun = !apply, Error = "注册表备份文件结构损坏（包含空键或空值列表）" };

            if (kSnap.RelativePath.Contains('\0'))
                return new RestoreResultDto { Ok = false, DryRun = !apply, Error = "非法相对子键路径（包含空字符）" };

            if (kSnap.RelativePath.Length > 0 && !kSnap.RelativePath.StartsWith('\\'))
                return new RestoreResultDto { Ok = false, DryRun = !apply, Error = $"非法相对子键路径（缺少前导反斜杠）：{kSnap.RelativePath}" };

            if (kSnap.RelativePath.Contains("..", StringComparison.Ordinal))
                return new RestoreResultDto { Ok = false, DryRun = !apply, Error = $"非法相对子键路径（包含相对跳转）：{kSnap.RelativePath}" };

            var fullPath = SafetyGate.NormalizeRegKey(rootNorm + kSnap.RelativePath);
            if (!SafetyGate.PathHasPrefix(fullPath, rootNorm))
                return new RestoreResultDto { Ok = false, DryRun = !apply, Error = $"安全拦截：子键路径逃逸备份根键 ({fullPath})" };

            var subVerdict = SafetyGate.CheckRegistryKey(fullPath, allowReal);
            if (!subVerdict.Allowed)
                return new RestoreResultDto { Ok = false, DryRun = !apply, Error = $"安全闸门拒绝子键 {fullPath}：{subVerdict.Reason}" };

            var vals = new List<(string Name, RegistryValueKind Kind, object Val)>(kSnap.Values.Count);
            foreach (var vSnap in kSnap.Values)
            {
                if (!TryPrepareSnapshotValue(vSnap, out var kind, out var nativeVal))
                    return new RestoreResultDto { Ok = false, DryRun = !apply, Error = $"备份值快照损坏或类型不支持：{fullPath} => {vSnap?.Name}" };
                vals.Add((vSnap!.Name ?? "", kind, nativeVal));
            }
            prepared.Add((fullPath, vals));
        }

        var totalVals = prepared.Sum(k => k.Values.Count);
        if (!apply)
        {
            return new RestoreResultDto
            {
                Ok = true,
                DryRun = true,
                Restored = prepared.Count,
                Summary = $"预计恢复 {prepared.Count} 个键 / {totalVals} 个值至 {rootNorm}",
                Details = prepared.Take(20).Select(k => k.FullPath).ToList()
            };
        }

        var restored = 0;
        var failed = 0;
        var details = new List<string>();

        foreach (var (fullPath, values) in prepared)
        {
            try
            {
                using var reg = CreateKey(fullPath, view);
                if (reg == null)
                {
                    failed++;
                    details.Add($"无法创建注册表键：{fullPath}");
                    continue;
                }
                foreach (var (name, kind, nativeVal) in values)
                    reg.SetValue(name, nativeVal, kind);
                restored++;
            }
            catch (Exception ex)
            {
                failed++;
                details.Add($"写入失败 {fullPath}：{ex.Message}");
            }
        }

        return new RestoreResultDto
        {
            Ok = failed == 0,
            DryRun = false,
            Restored = restored,
            Failed = failed,
            Error = failed > 0 ? $"有 {failed} 个键恢复失败" : "",
            Summary = $"已恢复 {restored} 个键（共 {totalVals} 个值），失败 {failed} 个",
            Details = details
        };
    }
}

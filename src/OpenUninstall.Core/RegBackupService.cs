using System.Text.Json;
using Microsoft.Win32;

namespace OpenUninstall.Core;

/// <summary>
/// 全类型无损注册表备份与恢复服务（JSON 格式）：
/// 完整保留 REG_SZ / REG_EXPAND_SZ / REG_MULTI_SZ / 无符号 DWORD / QWORD / REG_BINARY 及特殊字符值名，
/// 且恢复操作强制通过 SafetyGate。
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
        public List<RegKeySnapshot> Keys { get; set; } = new();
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
        subPath = norm[(idx + 1)..].TrimEnd('\\');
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

    public static bool KeyExists(string fullKey)
    {
        using var k = OpenKey(fullKey, writable: false);
        return k != null;
    }

    public static bool DeleteKeyTree(string fullKey, bool allowReal = true)
    {
        // 纵深防御：即使直接调用底层删除接口，也必须通过 SafetyGate 永久红线校验
        var verdict = SafetyGate.CheckRegistryKey(fullKey, allowReal);
        if (!verdict.Allowed)
            return false;

        if (!TrySplitRoot(fullKey, out var hive, out var subPath))
            return false;
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            baseKey.DeleteSubKeyTree(subPath, throwOnMissingSubKey: false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static RegValueSnapshot? CaptureSingleValue(string fullKey, string valueName)
    {
        using var key = OpenKey(fullKey, writable: false);
        if (key == null) return null;
        var val = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (val == null) return null;
        return ToSnapshot(valueName, key.GetValueKind(valueName), val);
    }

    public static bool WriteSingleValue(string fullKey, RegValueSnapshot snap)
    {
        using var key = CreateKey(fullKey);
        if (key == null) return false;
        ApplySnapshot(key, snap);
        return true;
    }

    private static RegValueSnapshot ToSnapshot(string name, RegistryValueKind kind, object val)
    {
        var snap = new RegValueSnapshot { Name = name, Kind = kind.ToString() };
        switch (kind)
        {
            case RegistryValueKind.String:
            case RegistryValueKind.ExpandString:
                snap.StringValue = val?.ToString() ?? "";
                break;
            case RegistryValueKind.MultiString:
                snap.MultiStringValue = val as string[] ?? Array.Empty<string>();
                break;
            case RegistryValueKind.DWord:
                snap.NumericValue = val is int i32 ? unchecked((uint)i32) : Convert.ToUInt32(val);
                break;
            case RegistryValueKind.QWord:
                snap.NumericValue = val is long i64 ? unchecked((ulong)i64) : Convert.ToUInt64(val);
                break;
            case RegistryValueKind.Binary:
            case RegistryValueKind.None:
            default:
                if (val is byte[] bytes)
                    snap.Base64Value = Convert.ToBase64String(bytes);
                break;
        }
        return snap;
    }

    private static void ApplySnapshot(RegistryKey key, RegValueSnapshot snap)
    {
        if (!Enum.TryParse<RegistryValueKind>(snap.Kind, ignoreCase: true, out var kind))
            kind = RegistryValueKind.String;

        switch (kind)
        {
            case RegistryValueKind.String:
            case RegistryValueKind.ExpandString:
                key.SetValue(snap.Name, snap.StringValue ?? "", kind);
                break;
            case RegistryValueKind.MultiString:
                key.SetValue(snap.Name, snap.MultiStringValue ?? Array.Empty<string>(), RegistryValueKind.MultiString);
                break;
            case RegistryValueKind.DWord:
                key.SetValue(snap.Name, unchecked((int)(uint)(snap.NumericValue ?? 0)), RegistryValueKind.DWord);
                break;
            case RegistryValueKind.QWord:
                key.SetValue(snap.Name, unchecked((long)(snap.NumericValue ?? 0)), RegistryValueKind.QWord);
                break;
            case RegistryValueKind.Binary:
            case RegistryValueKind.None:
            default:
                var bytes = string.IsNullOrEmpty(snap.Base64Value)
                    ? Array.Empty<byte>()
                    : Convert.FromBase64String(snap.Base64Value);
                var safeKind = kind == RegistryValueKind.None ? RegistryValueKind.None : RegistryValueKind.Binary;
                key.SetValue(snap.Name, bytes, safeKind);
                break;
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
        foreach (var vName in key.GetValueNames())
        {
            try
            {
                var raw = key.GetValue(vName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (raw == null) continue;
                ks.Values.Add(ToSnapshot(vName, key.GetValueKind(vName), raw));
            }
            catch
            {
                skippedCount++;
            }
        }
        output.Add(ks);

        foreach (var subName in key.GetSubKeyNames())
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

    public static (bool Ok, int Keys, int Values) BackupKey(string fullKey, string filePath, string targetName = "")
    {
        var norm = SafetyGate.NormalizeRegKey(fullKey);
        using var root = OpenKey(norm, writable: false);
        if (root == null)
            return (false, 0, 0);

        var doc = new RegBackupFile
        {
            Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            TargetName = string.IsNullOrWhiteSpace(targetName) ? Path.GetFileName(norm) : targetName,
            RootKey = norm
        };

        var skipped = 0;
        BackupRecursive(root, "", 0, doc.Keys, ref skipped);
        // 严格无损原则：若有子键/值无权限读取或超过深度截断，则拒绝判定备份成功，防止删掉无法完整还原的注册表树！
        if (skipped > 0)
            return (false, doc.Keys.Count, doc.Keys.Sum(k => k.Values.Count));

        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        // 原子写入（先落盘 .tmp 再替换，防断电/崩溃产生半截损坏 JSON）
        var tmpFile = filePath + ".tmp";
        File.WriteAllText(tmpFile, JsonSerializer.Serialize(doc, JsonOpts));
        File.Move(tmpFile, filePath, overwrite: true);

        var valCount = doc.Keys.Sum(k => k.Values.Count);
        return (true, doc.Keys.Count, valCount);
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

    public static RestoreResultDto RestoreBackup(string filePath, bool apply, bool allowReal)
    {
        var doc = ReadBackupFile(filePath);
        if (doc == null || string.IsNullOrWhiteSpace(doc.RootKey))
            return new RestoreResultDto { Ok = false, DryRun = !apply, Error = "无法解析注册表备份文件" };

        var totalVals = doc.Keys.Sum(k => k.Values.Count);
        if (!apply)
        {
            return new RestoreResultDto
            {
                Ok = true,
                DryRun = true,
                Restored = doc.Keys.Count,
                Summary = $"预计恢复 {doc.Keys.Count} 个键 / {totalVals} 个值至 {doc.RootKey}",
                Details = doc.Keys.Take(20).Select(k => doc.RootKey + k.RelativePath).ToList()
            };
        }

        var verdict = SafetyGate.CheckRegistryKey(doc.RootKey, allowReal);
        if (!verdict.Allowed)
            return new RestoreResultDto { Ok = false, DryRun = false, Error = "安全闸门拒绝：" + verdict.Reason };

        var restored = 0;
        var failed = 0;
        foreach (var kSnap in doc.Keys)
        {
            var fullPath = doc.RootKey + kSnap.RelativePath;
            var subVerdict = SafetyGate.CheckRegistryKey(fullPath, allowReal);
            if (!subVerdict.Allowed)
            {
                failed++;
                continue;
            }
            try
            {
                using var reg = CreateKey(fullPath);
                if (reg == null)
                {
                    failed++;
                    continue;
                }
                foreach (var vSnap in kSnap.Values)
                    ApplySnapshot(reg, vSnap);
                restored++;
            }
            catch
            {
                failed++;
            }
        }

        return new RestoreResultDto
        {
            Ok = failed == 0,
            DryRun = false,
            Restored = restored,
            Failed = failed,
            Summary = $"已恢复 {restored} 个键（共 {totalVals} 个值），失败 {failed} 个"
        };
    }
}

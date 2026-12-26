using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace OpenUninstall.Core;

/// <summary>
/// 格式 2 注册表快照。备份只接受可以无损还原的物理键，恢复只补缺，冲突或不可读时整次拒绝。
/// </summary>
public static class RegBackupService
{
    private const int MaxDepth = 64;
    private const int MaxValueName = 16383;
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public sealed class RegValueSnapshot
    {
        [JsonRequired] public string Name { get; set; } = "";
        [JsonRequired] public string Kind { get; set; } = "String";
        public string? StringValue { get; set; }
        public string[]? MultiStringValue { get; set; }
        public ulong? NumericValue { get; set; }
        public string? Base64Value { get; set; }

        // 仅用于本次捕获后的删除核对。不从外部清单反序列化删除授权。
        internal (string Key, RegistryView View, RawValue Value)? Origin { get; set; }
    }

    public sealed class RegKeySnapshot
    {
        [JsonRequired] public string RelativePath { get; set; } = "";
        [JsonRequired] public List<RegValueSnapshot> Values { get; set; } = new();
    }

    public sealed class RegBackupFile
    {
        [JsonRequired] public int Format { get; set; } = 2;
        public string Tool { get; set; } = "OpenUninstall";
        public string Created { get; set; } = "";
        public string TargetName { get; set; } = "";
        [JsonRequired] public string RootKey { get; set; } = "";
        [JsonRequired] public string View { get; set; } = "Registry64";
        [JsonRequired] public List<RegKeySnapshot> Keys { get; set; } = new();
        public string? ContentHash { get; set; }
    }

    private static bool ValidView(RegistryView view) =>
        view is RegistryView.Registry32 or RegistryView.Registry64;

    public static bool TrySplitRoot(string fullKey, out RegistryHive hive, out string subPath)
    {
        hive = default;
        subPath = string.Empty;
        var norm = SafetyGate.NormalizeRegKey(fullKey);
        var idx = norm.IndexOf('\\');
        if (idx <= 0 || idx >= norm.Length - 1)
            return false;

        subPath = norm[(idx + 1)..];
        switch (norm[..idx])
        {
            case "HKEY_LOCAL_MACHINE": hive = RegistryHive.LocalMachine; return true;
            case "HKEY_CURRENT_USER": hive = RegistryHive.CurrentUser; return true;
            case "HKEY_CLASSES_ROOT": hive = RegistryHive.ClassesRoot; return true;
            case "HKEY_USERS": hive = RegistryHive.Users; return true;
            case "HKEY_CURRENT_CONFIG": hive = RegistryHive.CurrentConfig; return true;
            default: return false;
        }
    }

    // 不让 NormalizeRegKey 的折叠/去尾改变实际目标。斜杠 '/' 是合法的注册表键名字符。
    private static bool ValidPath(string fullKey, bool allowMerged = false)
    {
        if (!TrySplitRoot(fullKey, out var hive, out var path) ||
            (!allowMerged && hive == RegistryHive.ClassesRoot) ||
            fullKey[0] == '\\' || fullKey != fullKey.Trim() ||
            fullKey[(fullKey.IndexOf('\\') + 1)..] != path)
            return false;
        try { _ = Utf16.GetByteCount(path); }
        catch (EncoderFallbackException) { return false; }
        return path.Split('\\').All(p => p.Length is > 0 and <= 255 && p != "." && p == p.TrimEnd());
    }

    public static RegistryKey? OpenKey(string fullKey, bool writable, RegistryView view = RegistryView.Registry64)
    {
        if (!ValidView(view) || !ValidPath(fullKey, allowMerged: !writable) ||
            !TrySplitRoot(fullKey, out var hive, out var subPath))
            return null;
        using var baseKey = RegistryKey.OpenBaseKey(hive, view);
        return baseKey.OpenSubKey(subPath, writable);
    }

    public static RegistryKey? CreateKey(string fullKey, RegistryView view = RegistryView.Registry64)
    {
        if (!ValidView(view) || !ValidPath(fullKey) || !TrySplitRoot(fullKey, out var hive, out var subPath))
            return null;
        using var baseKey = RegistryKey.OpenBaseKey(hive, view);
        return baseKey.CreateSubKey(subPath, writable: true);
    }

    public static bool KeyExists(string fullKey, RegistryView view = RegistryView.Registry64) =>
        TryKeyExists(fullKey, out var exists, view) && exists;

    internal static bool TryKeyExists(string fullKey, out bool exists, RegistryView view = RegistryView.Registry64)
    {
        exists = false;
        if (!ValidView(view) || !ValidPath(fullKey, allowMerged: true) ||
            !TrySplitRoot(fullKey, out var hive, out var path))
            return false;
        try
        {
            using var key = OpenNative(hive, path, view);
            exists = key != null;
            return true;
        }
        catch { return false; }
    }

    internal static bool IsAmbiguousHkcrMergedKey(string fullKey, RegistryView view = RegistryView.Registry64)
    {
        if (!TrySplitRoot(fullKey, out var hive, out var path) || hive != RegistryHive.ClassesRoot)
            return false;

        return !TryKeyExists($@"HKEY_CURRENT_USER\SOFTWARE\Classes\{path}", out var cu, view) ||
               !TryKeyExists($@"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\{path}", out var lm, view) ||
               (cu && lm);
    }

    internal static bool DeleteKeyTree(string fullKey, bool allowReal = true, RegistryView view = RegistryView.Registry64) =>
        DeleteTree(fullKey, allowReal, view, null);

    internal static bool DeleteBackedUpKey(string fullKey, string backupPath, bool allowReal) =>
        DeleteBackedUpKey(fullKey, backupPath, allowReal, RegistryView.Registry64);

    internal static bool DeleteBackedUpKey(string fullKey, string backupPath, bool allowReal, RegistryView view)
    {
        try
        {
            using var file = File.OpenRead(backupPath);
            var doc = ReadDocument(file);
            var plan = Validate(doc, allowReal, out var savedView);
            if (savedView != view || !string.Equals(SafetyGate.NormalizeRegKey(doc.RootKey),
                    SafetyGate.NormalizeRegKey(fullKey), StringComparison.OrdinalIgnoreCase))
                return false;
            return DeleteTree(fullKey, allowReal, view,
                plan.ToDictionary(k => k.FullPath, StringComparer.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    private static bool DeleteTree(string fullKey, bool allowReal, RegistryView view,
        Dictionary<string, KeyPlan>? expected)
    {
        if (!ValidView(view) || !ValidPath(fullKey) || !SafetyGate.CheckRegistryKey(fullKey, allowReal).Allowed ||
            !TrySplitRoot(fullKey, out var hive, out var path))
            return false;
        try
        {
            using var transaction = BeginTransaction();
            var prefix = SafetyGate.NormalizeRegKey(fullKey)[..^path.Length];
            var ordered = new List<(string Path, KeyPlan? Expected)>();
            Inspect(path, 0);
            if (expected != null && expected.Count != 0) return false;
            foreach (var item in ordered)
            {
                // 再次核对即将删除的叶键；任何失败都回滚之前已暂存的子键删除。
                using var handle = OpenNative(hive, item.Path, view, transaction) ?? throw new IOException();
                if (ReadInfo(handle).Keys != 0) return false;
                if (item.Expected != null) VerifyValues(handle, item.Expected);
                Check(RegDeleteKeyTransactedW((int)hive, item.Path, (int)view, 0, transaction, 0));
            }
            return ordered.Count == 0 || CommitTransaction(transaction);

            void Inspect(string subPath, int depth)
            {
                var keyPath = prefix + subPath;
                if (depth > MaxDepth || !ValidPath(keyPath) || !SafetyGate.CheckRegistryKey(keyPath, allowReal).Allowed)
                    throw new InvalidDataException();
                using var handle = OpenNative(hive, subPath, view, transaction);
                if (handle == null)
                {
                    // 只有无备份的旧接口对明确不存在的根键保持幂等。
                    if (depth == 0 && expected == null) return;
                    throw new IOException();
                }
                KeyPlan? saved = null;
                if (expected != null)
                {
                    if (!expected.Remove(keyPath, out saved)) throw new InvalidDataException();
                    VerifyValues(handle, saved);
                }
                using var key = RegistryKey.FromHandle(handle, view);
                var children = key.GetSubKeyNames();
                if (children.Length != ReadInfo(handle).Keys) throw new IOException();
                foreach (var child in children)
                    Inspect(subPath + "\\" + child, depth + 1);
                ordered.Add((subPath, saved));
            }
        }
        catch { return false; }
    }

    private static void VerifyValues(SafeRegistryHandle handle, KeyPlan expected)
    {
        if (ReadInfo(handle).Values != expected.Values.Count) throw new InvalidDataException();
        foreach (var value in expected.Values)
            if (ReadRaw(handle, value.Name) is not { } actual || !actual.Matches(value))
                throw new InvalidDataException();
    }

    public static bool TryCaptureSingleValue(
        string fullKey, string valueName, out bool valueExists, out RegValueSnapshot? snapshot,
        RegistryView view = RegistryView.Registry64)
    {
        valueExists = false;
        snapshot = null;
        valueName ??= "";
        if (!ValidView(view) || !ValidPath(fullKey) || !ValidName(valueName) ||
            !TrySplitRoot(fullKey, out var hive, out var path))
            return false;
        try
        {
            using var key = OpenNative(hive, path, view);
            if (key == null) return false;
            var raw = ReadRaw(key, valueName);
            if (raw == null) return true;
            valueExists = true;
            snapshot = Capture(raw);
            snapshot.Origin = (SafetyGate.NormalizeRegKey(fullKey), view, raw);
            return true;
        }
        catch { return false; }
    }

    public static RegValueSnapshot? CaptureSingleValue(string fullKey, string valueName, RegistryView view = RegistryView.Registry64)
    {
        return TryCaptureSingleValue(fullKey, valueName, out var exists, out var snap, view) && exists
            ? snap
            : null;
    }

    internal static bool DeleteCapturedValue(string fullKey, RegValueSnapshot snapshot, bool allowReal)
    {
        try
        {
            var value = Prepare(snapshot);
            if (!ValidPath(fullKey) || snapshot.Origin is not { } origin || !ValidView(origin.View) ||
                !string.Equals(origin.Key, SafetyGate.NormalizeRegKey(fullKey), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(origin.Value.Name, value.Name, StringComparison.OrdinalIgnoreCase) ||
                !origin.Value.Matches(value) ||
                !TrySplitRoot(fullKey, out var hive, out var path))
                return false;
            CheckValueGate(fullKey, value.Name, allowReal);
            using var transaction = BeginTransaction();
            using var key = OpenNative(hive, path, origin.View, transaction, SetValue);
            if (key == null || ReadRaw(key, value.Name) is not { } current || !current.Matches(value))
                return false;
            Check(RegDeleteValueW(key, value.Name));
            return ReadRaw(key, value.Name) == null && CommitTransaction(transaction);
        }
        catch { return false; }
    }

    public static bool WriteSingleValue(string fullKey, RegValueSnapshot snap, bool allowReal = true, RegistryView view = RegistryView.Registry64) =>
        RestoreSingleValue(fullKey, snap, apply: true, allowReal, view).Ok;

    // 直接检查原始类型、长度和字节，避免 GetValue 对畸形数字、缺终止符字符串等的隐式转换。
    internal sealed record RawValue(string Name, int Type, byte[] Data)
    {
        public bool Matches(RawValue other) => Type == other.Type && Data.AsSpan().SequenceEqual(other.Data);
    }

    private static RawValue? ReadRaw(SafeRegistryHandle key, string name)
    {
        var length = 0;
        var status = RegQueryValueExW(key, name, 0, out var type, null, ref length);
        if (status == FileNotFound) return null;
        Check(status);
        var bytes = new byte[length];
        Check(RegQueryValueExW(key, name, 0, out var actual, bytes, ref length));
        if (type != actual || length != bytes.Length)
            throw new IOException("读取期间注册表值发生变化");
        return new RawValue(name, type, bytes);
    }

    private static RegValueSnapshot Capture(RawValue raw)
    {
        var kind = raw.Type == 0 ? RegistryValueKind.None : (RegistryValueKind)raw.Type;
        var snap = new RegValueSnapshot { Name = raw.Name, Kind = kind.ToString() };
        var bytes = raw.Data;
        switch (kind)
        {
            case RegistryValueKind.String:
            case RegistryValueKind.ExpandString:
                snap.StringValue = Utf16.GetString(bytes)[..^1];
                break;
            case RegistryValueKind.MultiString:
                var text = Utf16.GetString(bytes);
                snap.MultiStringValue = text.Length == 1 ? [] : text[..^2].Split('\0');
                break;
            case RegistryValueKind.DWord when bytes.Length == 4:
                snap.NumericValue = BitConverter.ToUInt32(bytes);
                break;
            case RegistryValueKind.QWord when bytes.Length == 8:
                snap.NumericValue = BitConverter.ToUInt64(bytes);
                break;
            case RegistryValueKind.Binary:
            case RegistryValueKind.None:
                snap.Base64Value = Convert.ToBase64String(bytes);
                break;
            default:
                throw new InvalidDataException("不支持或损坏的注册表值");
        }
        if (!raw.Matches(Prepare(snap)))
            throw new InvalidDataException("注册表值无法无损还原");
        return snap;
    }

    private static bool ValidName(string? name) => name != null && name.Length <= MaxValueName && !name.Contains('\0');

    public static bool IsValidValueSnapshot(RegValueSnapshot? snap)
    {
        try { _ = Prepare(snap); return true; }
        catch { return false; }
    }

    private static RawValue Prepare(RegValueSnapshot? snap)
    {
        if (snap == null || !ValidName(snap.Name) ||
            !Enum.TryParse<RegistryValueKind>(snap.Kind, true, out var kind) ||
            !string.Equals(kind.ToString(), snap.Kind, StringComparison.OrdinalIgnoreCase) ||
            (snap.StringValue != null ? 1 : 0) + (snap.MultiStringValue != null ? 1 : 0) +
            (snap.NumericValue != null ? 1 : 0) + (snap.Base64Value != null ? 1 : 0) != 1)
            throw new InvalidDataException("注册表值快照损坏");
        _ = Utf16.GetByteCount(snap.Name);

        byte[] bytes = kind switch
        {
            RegistryValueKind.String or RegistryValueKind.ExpandString
                when snap.StringValue is { } s && !s.Contains('\0') => Utf16.GetBytes(s + '\0'),
            RegistryValueKind.MultiString
                when snap.MultiStringValue is { } a && a.All(v => v != null && !v.Contains('\0')) =>
                    Utf16.GetBytes(a.Length == 0 ? "\0" : string.Join('\0', a) + "\0\0"),
            RegistryValueKind.DWord when snap.NumericValue is <= uint.MaxValue =>
                BitConverter.GetBytes((uint)snap.NumericValue.Value),
            RegistryValueKind.QWord when snap.NumericValue.HasValue => BitConverter.GetBytes(snap.NumericValue.Value),
            RegistryValueKind.Binary or RegistryValueKind.None when snap.Base64Value is { } b =>
                Convert.FromBase64String(b),
            _ => throw new InvalidDataException("注册表值类型或内容非法")
        };
        if (snap.Base64Value != null && Convert.ToBase64String(bytes) != snap.Base64Value)
            throw new InvalidDataException("注册表二进制值编码损坏");
        return new RawValue(snap.Name, kind == RegistryValueKind.None ? 0 : (int)kind, bytes);
    }

    private static void BackupRecursive(RegistryKey key, string relPath, int depth, List<RegKeySnapshot> output)
    {
        if (depth > MaxDepth) throw new InvalidDataException("注册表树超过备份深度");
        var before = ReadInfo(key.Handle);
        var entry = new RegKeySnapshot { RelativePath = relPath };
        foreach (var name in key.GetValueNames())
            entry.Values.Add(Capture(ReadRaw(key.Handle, name) ?? throw new IOException()));
        output.Add(entry);

        var children = key.GetSubKeyNames();
        foreach (var child in children)
        {
            using var sub = key.OpenSubKey(child) ?? throw new IOException();
            BackupRecursive(sub, relPath + "\\" + child, depth + 1, output);
        }
        if (before.Keys != children.Length || before.Values != entry.Values.Count || before != ReadInfo(key.Handle))
            throw new IOException("枚举不完整或备份期间注册表发生变化");
    }

    private static (int Keys, int Values, long Changed) ReadInfo(SafeRegistryHandle key)
    {
        Check(RegQueryInfoKeyW(key, 0, 0, 0, out var keys, 0, 0, out var values, 0, 0, 0, out var changed));
        return (keys, values, changed);
    }

    public static (bool Ok, int Keys, int Values) BackupKey(
        string fullKey, string filePath, string targetName = "", RegistryView view = RegistryView.Registry64)
    {
        var doc = new RegBackupFile { Format = 3 };
        string? temporary = null;
        try
        {
            if (!SafetyGate.IsLiteralAbsolutePath(filePath) || !ValidView(view) || !ValidPath(fullKey) || !SafetyGate.CheckRegistryKey(fullKey, true).Allowed)
                return (false, 0, 0);
            using var root = OpenKey(fullKey, writable: false, view);
            if (root == null) return (false, 0, 0);
            doc.RootKey = SafetyGate.NormalizeRegKey(fullKey);
            doc.View = view.ToString();
            doc.Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            doc.TargetName = string.IsNullOrWhiteSpace(targetName)
                ? doc.RootKey[(doc.RootKey.LastIndexOf('\\') + 1)..] : targetName;
            BackupRecursive(root, "", 0, doc.Keys);
            doc.ContentHash = Fingerprint.RegistryBackup(doc);
            var count = doc.Keys.Sum(k => k.Values.Count);

            // 在同目录独占创建，刷盘并用恢复端验证，再发布。已有文件只允许调用者另选名称。
            var path = Path.GetFullPath(filePath);
            var dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            if (SafetyGate.IsReparsePoint(dir) || !SafetyGate.TryResolveFinalPath(dir, out var actual) ||
                !string.Equals(actual, SafetyGate.CanonicalizePath(dir), StringComparison.OrdinalIgnoreCase))
                return (false, 0, 0);
            var candidate = Path.Combine(dir, $"{Guid.NewGuid():N}.tmp");
            using (var stream = new FileStream(candidate, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                temporary = candidate;
                JsonSerializer.Serialize(stream, doc, JsonOpts);
                stream.Flush(flushToDisk: true);
                stream.Position = 0;
                var saved = ReadDocument(stream);
                var savedKeys = Validate(saved, true, out var savedView);
                if (saved.RootKey != doc.RootKey || savedView != view || savedKeys.Count != doc.Keys.Count)
                    throw new InvalidDataException();
                for (var i = 0; i < savedKeys.Count; i++)
                {
                    var original = doc.Keys[i];
                    var savedKey = savedKeys[i];
                    if (savedKey.FullPath != doc.RootKey + original.RelativePath ||
                        savedKey.Values.Count != original.Values.Count)
                        throw new InvalidDataException();
                    for (var j = 0; j < original.Values.Count; j++)
                    {
                        var value = Prepare(original.Values[j]);
                        if (value.Name != savedKey.Values[j].Name || !value.Matches(savedKey.Values[j]))
                            throw new InvalidDataException();
                    }
                }
            }
            File.Move(temporary, path, overwrite: false);
            temporary = null;
            return (true, doc.Keys.Count, count);
        }
        catch { return (false, doc.Keys.Count, doc.Keys.Sum(k => k.Values.Count)); }
        finally
        {
            if (temporary != null)
                try { File.Delete(temporary); } catch { }
        }
    }

    private static RegBackupFile ReadDocument(Stream input)
    {
        using var json = JsonDocument.Parse(input);
        RejectRepeatedFields(json.RootElement);
        return json.Deserialize<RegBackupFile>(JsonOpts) ?? throw new InvalidDataException();
    }

    internal static void RejectRepeatedFields(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in element.EnumerateObject())
            {
                if (!fields.Add(field.Name)) throw new InvalidDataException("重复的快照字段");
                RejectRepeatedFields(field.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray()) RejectRepeatedFields(child);
        }
    }

    public static RegBackupFile? ReadBackupFile(string filePath)
    {
        try
        {
            using var file = File.OpenRead(filePath);
            var doc = ReadDocument(file);
            _ = Validate(doc, true, out _);
            return doc;
        }
        catch { return null; }
    }

    private sealed record KeyPlan(string FullPath, List<RawValue> Values);

    private static List<KeyPlan> Validate(RegBackupFile doc, bool allowReal, out RegistryView view)
    {
        if ((doc.Format == 3 || doc.ContentHash != null) && doc.ContentHash != Fingerprint.RegistryBackup(doc))
            throw new InvalidDataException("注册表备份校验失败，无法确认数据完整性");
        if (doc.Format is not (2 or 3) || doc.Tool != "OpenUninstall" || doc.Created == null || doc.TargetName == null ||
            doc.Keys == null || doc.Keys.Count == 0)
            throw new InvalidDataException("注册表备份格式错误或内容为空");
        if (!ValidPath(doc.RootKey))
            throw new InvalidDataException("注册表备份根键非法或来自 HKCR 合并视图");
        if (!Enum.TryParse(doc.View, true, out view) || !ValidView(view) ||
            !string.Equals(doc.View, view.ToString(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("注册表备份缺少有效的 32 位或 64 位视图声明");

        var root = SafetyGate.NormalizeRegKey(doc.RootKey);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var plan = new List<KeyPlan>(doc.Keys.Count);
        foreach (var entry in doc.Keys)
        {
            if (entry?.RelativePath is not { } rel || entry.Values == null ||
                (rel.Length > 0 && !rel.StartsWith('\\')) || rel.Count(c => c == '\\') > MaxDepth ||
                !paths.Add(rel) || !ValidPath(root + rel))
                throw new InvalidDataException("非法或重复的注册表子键");

            var fullPath = root + rel;
            var gate = SafetyGate.CheckRegistryKey(fullPath, allowReal);
            if (!gate.Allowed) throw new InvalidDataException("安全闸门拒绝：" + gate.Reason);
            var values = new List<RawValue>(entry.Values.Count);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var snapshot in entry.Values)
            {
                var raw = Prepare(snapshot);
                if (!names.Add(raw.Name)) throw new InvalidDataException("重复的注册表值");
                CheckValueGate(fullPath, raw.Name, allowReal);
                values.Add(raw);
            }
            plan.Add(new KeyPlan(fullPath, values));
        }
        if (!paths.Contains("") || paths.Any(p => p.Length > 0 && !paths.Contains(p[..p.LastIndexOf('\\')])))
            throw new InvalidDataException("快照缺少根键或父键");
        return plan;
    }

    private static void CheckValueGate(string fullKey, string name, bool allowReal)
    {
        var gate = SafetyGate.CheckRegistryValue(fullKey, name, allowReal);
        if (!gate.Allowed) throw new InvalidDataException("安全闸门拒绝：" + gate.Reason);
    }

    public static RestoreResultDto RestoreBackup(string filePath, bool apply, bool allowReal)
        => RestoreBackup(filePath, apply, allowReal, null, null, null);

    internal static RestoreResultDto RestoreBackup(string filePath, bool apply, bool allowReal,
        string? expectedRoot, RegistryView? expectedView, string? expectedContent)
    {
        try
        {
            using var file = File.OpenRead(filePath);
            var doc = ReadDocument(file);
            var plan = Validate(doc, allowReal, out var view);
            if (expectedRoot != null && (string.IsNullOrWhiteSpace(expectedRoot) ||
                !SafetyGate.NormalizeRegKey(doc.RootKey).Equals(SafetyGate.NormalizeRegKey(expectedRoot),
                    StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("注册表备份 RootKey 与清单记录不一致");
            if ((expectedView != null && expectedView != view) ||
                (expectedContent != null && expectedContent != Fingerprint.RegistryBackup(doc)))
                throw new InvalidDataException("注册表备份视图或内容与清单记录不一致");
            return Restore(plan, apply, view);
        }
        catch (Exception ex) { return Failure(apply, ex); }
    }

    internal static string ObserveRegistration(string fullKey)
    {
        using var root = OpenKey(fullKey, false) ?? throw new IOException("卸载注册表项不可读取");
        var before = ReadInfo(root.Handle);
        var values = new[] { "DisplayName", "DisplayVersion", "Publisher", "InstallLocation",
            "UninstallString", "QuietUninstallString", "SystemComponent", "NoRemove" }
            .Select(name => ReadRaw(root.Handle, name)).ToArray();
        if (before != ReadInfo(root.Handle)) throw new IOException("卸载注册表项正在变化");
        return Fingerprint.Json(new { before.Changed, values });
    }

    internal static string ObserveKey(string fullKey, string? expectedComServer = null)
    {
        using var root = OpenKey(fullKey, false) ?? throw new IOException("无法读取注册表项");
        var keys = new List<RegKeySnapshot>();
        BackupRecursive(root, "", 0, keys);
        if (expectedComServer != null)
        {
            // Check the very snapshot we hash, not a separate registry read.
            var server = keys.Count == 1 ? keys[0].Values.FirstOrDefault(v => v.Name.Length == 0) : null;
            var value = server?.StringValue?.Trim().Trim('"');
            if (server?.Kind == nameof(RegistryValueKind.ExpandString) && value != null)
                value = Environment.ExpandEnvironmentVariables(value);
            if (!SafetyGate.IsLiteralAbsolutePath(value) || !SafetyGate.IsLiteralAbsolutePath(expectedComServer) ||
                !string.Equals(SafetyGate.CanonicalizePath(value), SafetyGate.CanonicalizePath(expectedComServer),
                    StringComparison.OrdinalIgnoreCase))
                throw new IOException("COM 目标或注册表层级已经变化");
        }
        return Fingerprint.Json(keys);
    }

    internal static RestoreResultDto RestoreSingleValue(
        string fullKey, RegValueSnapshot snap, bool apply, bool allowReal, RegistryView view = RegistryView.Registry64)
    {
        try
        {
            if (!ValidView(view) || !ValidPath(fullKey))
                throw new InvalidDataException("非法注册表键、HKCR 合并视图或未指定的视图");
            var raw = Prepare(snap);
            CheckValueGate(fullKey, raw.Name, allowReal);
            return Restore([new KeyPlan(fullKey, [raw])], apply, view);
        }
        catch (Exception ex) { return Failure(apply, ex); }
    }

    private static RestoreResultDto Failure(bool apply, Exception ex) => new()
    {
        DryRun = !apply,
        Failed = 1,
        Error = ex switch
        {
            InvalidDataException => ex.Message,
            Win32Exception e => $"注册表读取、写入或事务失败（系统错误 {e.NativeErrorCode}）",
            _ => "无法读取或验证注册表备份，未执行还原"
        }
    };

    private static RestoreResultDto Restore(List<KeyPlan> plan, bool apply, RegistryView view)
    {
        using var transaction = BeginTransaction();
        // 预演只开句柄，不创建键、不设置值。执行也先对全部目标完成同一检查。
        foreach (var item in plan)
            RestoreKey(item, view, transaction, write: false);
        if (apply)
        {
            foreach (var item in plan)
                RestoreKey(item, view, transaction, write: true);
            // 新键可能继承限制性权限。提交前重新打开所有目标核对最终内容。
            foreach (var item in plan)
            {
                if (!TrySplitRoot(item.FullPath, out var hive, out var path)) throw new InvalidDataException();
                using var key = OpenNative(hive, path, view, transaction) ?? throw new IOException();
                foreach (var value in item.Values)
                    if (MissingOrConflict(key, value)) throw new IOException();
            }
            if (!CommitTransaction(transaction)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        return new RestoreResultDto
        {
            Ok = true,
            DryRun = !apply,
            Restored = plan.Count,
            Summary = $"{(apply ? "已还原" : "可还原")} {plan.Count} 个键 / {plan.Sum(p => p.Values.Count)} 个值（含相同项）",
            Details = plan.Take(20).Select(p => p.FullPath).ToList()
        };
    }

    private static void RestoreKey(KeyPlan item, RegistryView view, SafeFileHandle transaction, bool write)
    {
        if (!TrySplitRoot(item.FullPath, out var hive, out var path))
            throw new InvalidDataException("非法注册表键");
        using var current = OpenNative(hive, path, view, transaction);
        if (current == null && !write)
        {
            // 缺失路径的最近已存在父键必须允许新建子键。
            var parent = path;
            for (var slash = parent.LastIndexOf('\\'); slash >= 0; slash = parent.LastIndexOf('\\'))
            {
                parent = parent[..slash];
                using var ancestor = OpenNative(hive, parent, view, transaction, CreateSubKey);
                if (ancestor == null) continue;
                CheckChildAccess(ancestor, view);
                return;
            }
            throw new InvalidDataException("找不到可写的注册表父键");
        }
        var pending = new List<RawValue>();
        foreach (var value in item.Values)
            if (current == null || MissingOrConflict(current, value))
                pending.Add(value);
        if (current != null && pending.Count == 0) return;

        // 在实际写句柄上重新比较，拒绝预检之后出现的值。已有相同值无需写权限。
        using var target = current != null
            ? OpenNative(hive, path, view, transaction, SetValue) ?? throw new IOException()
            : CreateNative(hive, path, view, transaction);
        if (!write) return;
        foreach (var value in pending)
        {
            if (!MissingOrConflict(target, value)) continue;
            Check(RegSetValueExW(target, value.Name, 0, value.Type, value.Data, value.Data.Length));
            if (MissingOrConflict(target, value)) throw new IOException();
        }
    }

    // 父键本身允许创建，并不代表新键允许查询/设置值。预演不创建临时键。
    private static void CheckChildAccess(SafeRegistryHandle handle, RegistryView view)
    {
        using var parent = RegistryKey.FromHandle(handle, view);
        var acl = parent.GetAccessControl(AccessControlSections.Access);
        foreach (RegistryAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Deny ||
                !rule.InheritanceFlags.HasFlag(InheritanceFlags.ContainerInherit) ||
                (rule.RegistryRights & (RegistryRights.ReadKey | RegistryRights.SetValue)) == 0)
                continue;
            using var identity = WindowsIdentity.GetCurrent();
            if (rule.IdentityReference.Equals(identity.User) || identity.Groups?.Contains(rule.IdentityReference) == true)
                throw new InvalidDataException("子键将继承拒绝读取或写入注册表的权限");
        }
    }

    private static bool MissingOrConflict(SafeRegistryHandle key, RawValue value)
    {
        var current = ReadRaw(key, value.Name);
        if (current == null) return true;
        if (!current.Matches(value))
            throw new InvalidDataException("注册表值冲突，已保留现有值，未还原任何项目");
        return false;
    }

    // 只把明确的“找不到”当作缺失。RegistryKey.OpenSubKey 的 null 无法表达其余错误。
    private const int FileNotFound = 2, PathNotFound = 3;
    private const int ReadKey = 0x20019, SetValue = 0x0002, CreateSubKey = 0x0004;

    private static void Check(int status)
    {
        if (status != 0) throw new Win32Exception(status);
    }

    private static SafeRegistryHandle? OpenNative(RegistryHive hive, string path, RegistryView view,
        SafeFileHandle? transaction = null, int extraAccess = 0)
    {
        var access = ReadKey | (int)view | extraAccess;
        var status = transaction == null
            ? RegOpenKeyExW((int)hive, path, 0, access, out var key)
            : RegOpenKeyTransactedW((int)hive, path, 0, access, out key, transaction, 0);
        if (status == 0) return key;
        key?.Dispose();
        if (status is FileNotFound or PathNotFound) return null;
        throw new Win32Exception(status);
    }

    private static SafeRegistryHandle CreateNative(RegistryHive hive, string path, RegistryView view, SafeFileHandle transaction)
    {
        Check(RegCreateKeyTransactedW((int)hive, path, 0, 0, 0, ReadKey | SetValue | (int)view, 0,
            out var key, out _, transaction, 0));
        return key;
    }

    // 最后一个事务句柄关闭且未提交时，KTM 自动回滚。禁止退回到普通逐项写入。
    private static SafeFileHandle BeginTransaction()
    {
        var transaction = CreateTransaction(0, 0, 0, 0, 0, 0, 0);
        if (!transaction.IsInvalid) return transaction;
        var error = Marshal.GetLastWin32Error();
        transaction.Dispose();
        throw new Win32Exception(error);
    }

    [DllImport("KtmW32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateTransaction(nint attributes, nint id, int options, int isolation,
        int flags, int timeout, nint description);

    [DllImport("KtmW32.dll", SetLastError = true)]
    private static extern bool CommitTransaction(SafeFileHandle transaction);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegOpenKeyExW(nint hive, string path, int options, int access, out SafeRegistryHandle key);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegOpenKeyTransactedW(nint hive, string path, int options, int access,
        out SafeRegistryHandle key, SafeFileHandle transaction, nint extended);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegCreateKeyTransactedW(nint hive, string path, int reserved, nint keyClass,
        int options, int access, nint attributes, out SafeRegistryHandle key, out int disposition,
        SafeFileHandle transaction, nint extended);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegDeleteKeyTransactedW(nint hive, string path, int view, int reserved,
        SafeFileHandle transaction, nint extended);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegQueryValueExW(SafeRegistryHandle key, string name, int reserved,
        out int type, [Out] byte[]? data, ref int size);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegSetValueExW(SafeRegistryHandle key, string name, int reserved,
        int type, byte[] data, int size);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegDeleteValueW(SafeRegistryHandle key, string name);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int RegQueryInfoKeyW(SafeRegistryHandle key, nint keyClass, nint classSize, nint reserved,
        out int keys, nint maxKey, nint maxClass, out int values, nint maxName, nint maxData, nint descriptor, out long changed);
}

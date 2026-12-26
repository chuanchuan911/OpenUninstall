using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using OpenUninstall.Core;

namespace OpenUninstall.Host;

internal sealed class HostPolicy
{
    public const string PackageOrigin = "https://app.local";
    public const string IconsOrigin = "https://icons.openuninstall.local";
    private readonly string _origin;
    public string EntryUrl { get; }
    public bool Development => _origin != PackageOrigin;
    public bool ReadOnly { get; }

    public HostPolicy(StartupOptions options, string? devUrl, bool debug, bool elevated)
    {
        _origin = PackageOrigin;
        if (debug && !elevated && !options.Automation && !string.IsNullOrWhiteSpace(devUrl))
        {
            if (!Uri.TryCreate(devUrl, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https") || !uri.IsLoopback ||
                uri.UserInfo.Length != 0 || uri.PathAndQuery != "/" || uri.Fragment.Length != 0)
                throw new ArgumentException("OU_DEV_URL 仅接受本机回环 HTTP(S) 源");
            _origin = uri.GetLeftPart(UriPartial.Authority);
        }
        EntryUrl = _origin + "/index.html" + options.QueryString;
        ReadOnly = Development || options.Automation;
    }

    public bool IsEntry(string? source) => string.Equals(source, EntryUrl, StringComparison.Ordinal);

    public bool NavigationSucceeded(bool success, int status, string? source) =>
        success && (status == 0 || status is >= 200 and < 300) && IsEntry(source);

    public bool AllowsResource(string url) => url.StartsWith(_origin + "/", StringComparison.Ordinal);

    public static bool TryGetIconId(string method, string url, out string id)
    {
        id = "";
        const string prefix = IconsOrigin + "/icon?id=";
        if (method != "GET" || !url.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var candidate = url[prefix.Length..];
        if (candidate.Length is 0 or > 128 || !candidate.All(char.IsAsciiHexDigit)) return false;
        id = candidate;
        return true;
    }

    public static bool IsWrite(string method) =>
        method is "apps.uninstallBatch" or "junk.clean" or "recovery.restore";

    public bool AllowsMethod(string method) =>
        !ReadOnly || method is "system.status" or "system.setThemeMode" or "apps.list" or
            "apps.getCert" or "recovery.list" ||
        (Development && method is "window.close" or "window.startDrag" or "window.minimize" or "window.toggleMaximize");

    public static string RequiredString(JsonElement element, string name, int maxLength = 1024)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var property) ||
            property.ValueKind != JsonValueKind.String || property.GetString() is not { } value ||
            string.IsNullOrWhiteSpace(value) || value.Length > maxLength || value.Contains('\0'))
            throw new ArgumentException($"无效的参数 {name}");
        return value;
    }

    public static bool RequiredBoolean(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var property) ||
            property.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ArgumentException($"参数 {name} 必须是布尔值");
        return property.GetBoolean();
    }

    public static void RequireObject(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("请求必须为 JSON 对象");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!keys.Add(property.Name))
                throw new ArgumentException("请求包含重复字段");
    }

    public static List<string> ReadIds(JsonElement parameters, string name)
    {
        if (!parameters.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array ||
            array.GetArrayLength() == 0)
            throw new ArgumentException($"请选择有效的 {name}");
        var unique = new HashSet<string>(StringComparer.Ordinal);
        var ids = new List<string>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } id ||
                string.IsNullOrWhiteSpace(id) || id.Length > 256 || id.Trim() != id ||
                id.Any(char.IsControl) || !unique.Add(id))
                throw new ArgumentException($"无效或重复的 {name}");
            ids.Add(id);
        }
        return ids;
    }

    public static IReadOnlyDictionary<string, string> ReadPlanTokens(JsonElement parameters, IReadOnlyList<string> ids)
    {
        const string error = "卸载计划不完整或已变化，请刷新应用列表后重新确认";
        if (ids.Count == 0 || !parameters.TryGetProperty("planTokens", out var tokens) ||
            tokens.ValueKind != JsonValueKind.Object)
            throw new ArgumentException(error);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var token in tokens.EnumerateObject())
        {
            if (token.Value.ValueKind != JsonValueKind.String || token.Value.GetString() is not { } value ||
                string.IsNullOrWhiteSpace(value) || !result.TryAdd(token.Name, value))
                throw new ArgumentException(error);
        }
        if (ids.Count != result.Count || ids.Any(id => !result.ContainsKey(id)))
            throw new ArgumentException(error);
        return result;
    }

    public static string ValidateRecoveryPath(string file, string kind, string trashRoot, string backupRoot)
    {
        var root = kind switch
        {
            "batch" when string.Equals(Path.GetFileName(file), "manifest.json", StringComparison.OrdinalIgnoreCase) => trashRoot,
            "regBackup" when file.EndsWith(".regbak.json", StringComparison.OrdinalIgnoreCase) => backupRoot,
            _ => throw new ArgumentException("恢复类型与文件不匹配")
        };
        if (Environment.ExpandEnvironmentVariables(file) != file ||
            !LocalResourcePath.TryValidate(file, out var path) || !File.Exists(path) ||
            !LocalResourcePath.TryValidate(root, out var directory) ||
            !path.StartsWith(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("恢复文件不在指定的本地备份目录内");
        return path;
    }
}

// 每个窗口只保留最近一次成功预演；刷新列表、预演其他项目或尝试执行都会使旧确认失效。
internal sealed class RecoveryGate
{
    private (string Kind, string Path, string Hash)? _preview;
    private int _generation;

    public void Reset()
    {
        _preview = null;
        _generation++;
    }

    public async Task<RestoreResultDto> RestoreAsync(string kind, string path, bool apply,
        Func<bool, Task<RestoreResultDto>> restore)
    {
        var previous = _preview;
        Reset();
        var generation = _generation;
        const string stale = "恢复文件或列表已经变化，请重新预演后确认";
        using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                   64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(input));
            if (apply && previous != (kind, path, hash))
                throw new InvalidOperationException(stale);
            var preview = await restore(false);
            if (!preview.DryRun || !preview.Ok || preview.Busy || preview.Failed != 0)
                return preview;
            if (generation != _generation) throw new InvalidOperationException(stale);
            if (!apply)
            {
                _preview = (kind, path, hash);
                return preview;
            }
        }
        // 解除读取锁后由引擎再次校验；批次还原过程中必须允许原子更新 manifest.json。
        return await restore(true);
    }
}

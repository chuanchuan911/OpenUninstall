using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using UninstallTools;

namespace OpenUninstall.Core;

/// <summary>
/// 结构化本地操作审计与崩溃日志服务（JSONL，跨进程线程安全，绝不因日志写入失败中断业务）：
/// 仅保留诊断所需的操作类型、状态及计数，不记录命令行、文件路径和原始业务错误。
/// </summary>
public static class AuditLogService
{
    private const string AuditMutexName = @"Local\OpenUninstall.AuditLogLock";
    private static readonly object InProcLock = new();
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static string AuditFilePath => Path.Combine(CorePaths.LogsDir, "audit.jsonl");
    public static string CrashFilePath => Path.Combine(CorePaths.LogsDir, "crash.log");

    private static string SafeLabel(string value) =>
        Regex.IsMatch(value, @"\A[A-Za-z][A-Za-z0-9_]{0,63}\z") ? value : "unknown";

    private static Dictionary<string, JsonElement> AuditFields(object payload)
    {
        // 白名单同时限制名称和类型，避免新增的嵌套错误、计划令牌等随 DTO 自动落盘。
        var fields = new Dictionary<string, JsonElement>();
        var data = JsonSerializer.SerializeToElement(payload, JsonOpts);
        if (data.ValueKind != JsonValueKind.Object) return fields;
        foreach (var field in data.EnumerateObject())
        {
            var value = field.Value;
            var keep = field.Name switch
            {
                "ok" or "apply" or "silent" or "timedOut" or "cancelled" or "executionUncertain" =>
                    value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "requested" or "restored" or "deleted" or "failed" or "blocked" or "freedKb" or "exitCode" =>
                    value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
                "kind" => value.ValueKind == JsonValueKind.String &&
                    (value.GetString() is "batch" or "regBackup" || Enum.IsDefined(typeof(UninstallerType), value.GetString()!)),
                "appId" => value.ValueKind == JsonValueKind.String && value.GetString() is { Length: 16 } id && id.All(char.IsAsciiHexDigit),
                _ => false
            };
            if (keep) fields[field.Name] = value;
        }
        return fields;
    }

    public static void WriteAudit(string action, object payload)
    {
        try
        {
            var record = new
            {
                timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                pid = Environment.ProcessId,
                elevated = BcuEngineService.IsElevated(),
                action = SafeLabel(action),
                data = AuditFields(payload)
            };
            var line = JsonSerializer.Serialize(record, JsonOpts) + Environment.NewLine;
            AppendLineLocked(AuditFilePath, line);
        }
        catch
        {
            // 审计日志失败绝不可反向阻断或崩溃核心逻辑
        }
    }

    public static void WriteCrash(string source, Exception? ex)
    {
        try
        {
            // 只保留简短的普通诊断短语。路径、参数、凭据、换行和带源码路径的堆栈不得写入。
            var message = ex?.Message ?? "";
            if (!Regex.IsMatch(message, @"\A[\p{L} ]{1,80}\z") ||
                Regex.IsMatch(message, "token|pass(word|wd)?|secret|bearer|credential|cookie|authorization|api ?key|密码|密钥|令牌",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                message = "[redacted]";
            var trace = ex == null ? "" : new StackTrace(ex, false).ToString();
            var entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [PID {Environment.ProcessId}] [{SafeLabel(source)}] {ex?.GetType().FullName} (0x{ex?.HResult:X8}): {message}{Environment.NewLine}{trace}{Environment.NewLine}{new string('-', 72)}{Environment.NewLine}";
            AppendLineLocked(CrashFilePath, entry);
        }
        catch
        {
            // ignore
        }
    }

    public static List<string> ReadRecentAuditLines(int maxLines = 50)
    {
        try
        {
            var path = AuditFilePath;
            if (maxLines <= 0 || !File.Exists(path) || !IsLocalLog(path)) return [];
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (!IsSingleLink(file)) return [];
            using var reader = new StreamReader(file, Encoding.UTF8);
            var lines = new Queue<string>();
            while (reader.ReadLine() is { } line)
            {
                if (lines.Count == maxLines) lines.Dequeue();
                lines.Enqueue(line);
            }
            return lines.ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    private static bool IsLocalLog(string path) =>
        !SafetyGate.IsReparsePoint(path) && SafetyGate.TryResolveFinalPath(path, out var actual)
        && actual.Equals(SafetyGate.CanonicalizePath(path), StringComparison.OrdinalIgnoreCase);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfo
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle file, int infoClass, out FileStandardInfo info, int size);

    // 路径检查无法分辨硬链接。写入或读取前，校验实际打开的句柄。
    private static bool IsSingleLink(FileStream file) =>
        GetFileInformationByHandleEx(file.SafeFileHandle, 1 /* FileStandardInfo */, out var info, Marshal.SizeOf<FileStandardInfo>())
        && info.NumberOfLinks == 1 && info.DeletePending == 0 && info.Directory == 0 && IsLocalLog(file.Name);

    private static void AppendLineLocked(string path, string content)
    {
        lock (InProcLock)
        {
            Mutex? mutex = null;
            var acquired = false;
            try
            {
                mutex = new Mutex(false, AuditMutexName);
                try
                {
                    acquired = mutex.WaitOne(TimeSpan.FromSeconds(2));
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }

                if (!acquired || !IsLocalLog(path)) return;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                if (!IsSingleLink(file)) return;
                using var writer = new StreamWriter(file, Encoding.UTF8);
                writer.Write(content);
            }
            finally
            {
                if (acquired && mutex != null)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
                mutex?.Dispose();
            }
        }
    }
}

using System.Text;
using System.Text.Json;

namespace OpenUninstall.Core;

/// <summary>
/// 结构化本地操作审计与崩溃日志服务（JSONL，跨进程线程安全，绝不因日志写入失败中断业务）：
/// 将每一次卸载、残留清理、批次还原及未捕获异常完整记录至 %LOCALAPPDATA%\OpenUninstall\logs\audit.jsonl。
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

    public static void WriteAudit(string action, object payload)
    {
        try
        {
            var dir = CorePaths.LogsDir;
            Directory.CreateDirectory(dir);
            var record = new
            {
                timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                pid = Environment.ProcessId,
                elevated = BcuEngineService.IsElevated(),
                action,
                data = payload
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
            var dir = CorePaths.LogsDir;
            Directory.CreateDirectory(dir);
            var entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [PID {Environment.ProcessId}] [{source}] {ex?.GetType().FullName}: {ex?.Message}{Environment.NewLine}{ex?.StackTrace}{Environment.NewLine}{new string('-', 72)}{Environment.NewLine}";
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
            if (!File.Exists(path)) return new List<string>();
            var lines = File.ReadAllLines(path, Encoding.UTF8);
            return lines.Length <= maxLines
                ? lines.ToList()
                : lines.Skip(lines.Length - maxLines).ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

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

                File.AppendAllText(path, content, Encoding.UTF8);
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

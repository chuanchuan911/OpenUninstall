using System.Text.Json.Serialization;

namespace OpenUninstall.Core;

public sealed record AppItemDto
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Publisher { get; init; } = "";
    public string Version { get; init; } = "";
    public string InstallDate { get; init; } = "";
    public long SizeKb { get; init; }
    public string Source { get; init; } = "Win32";         // Win32 / Store / Steam / Scoop / Chocolatey / Oculus / Orphan
    public string UninstallerKind { get; init; } = "未知"; // MSI / Inno / NSIS / Squirrel / StoreApp / Steam / SimpleDelete / 未知
    public string Architecture { get; init; } = "未知";    // 64位 / 32位 / 未知
    public string Scope { get; init; } = "machine";        // machine / user
    public string InstallLocation { get; init; } = "";
    public string RegistryPath { get; init; } = "";
    public string UninstallString { get; init; } = "";
    public string QuietUninstallString { get; init; } = "";
    public bool QuietPossible { get; init; }
    public bool UninstallPossible { get; init; }
    public bool IsProtected { get; init; }
    public bool IsOrphaned { get; init; }
    public bool HasStartups { get; init; }
    public bool IsValid { get; init; }
    public string RiskLevel { get; init; } = "normal";      // normal / caution / critical
    public string RiskReason { get; init; } = "";
    public string CertPublisher { get; init; } = "";
    public bool? CertValid { get; init; }
    public string IconUrl { get; init; } = "";
}

public sealed record JunkItemDto
{
    public required string Id { get; init; }
    public string AppId { get; init; } = "";
    public string AppName { get; init; } = "";
    public required string Kind { get; init; }          // dir / file / regKey / regValue / startup / process
    public required string KindLabel { get; init; }     // 目录 / 文件 / 注册表键 / 注册表值 / 启动项 / 命令
    public required string Path { get; init; }
    public string ValueName { get; init; } = "";
    public string Detail { get; init; } = "";
    public long SizeKb { get; init; }
    public required string Confidence { get; init; }    // veryGood / good / questionable / bad
    public required string ConfidenceLabel { get; init; }
    public int ConfidenceScore { get; init; }
    public List<string> Reasons { get; init; } = new();
    public bool SafetyAllowed { get; init; }
    public string SafetyReason { get; init; } = "";
    public bool DefaultChecked { get; init; }
}

public sealed record SafetyVerdict(bool Allowed, string Reason);

public sealed record UninstallAppResultDto
{
    public required string AppId { get; init; }
    public required string AppName { get; init; }
    public bool Ok { get; init; }
    public bool TimedOut { get; init; }
    public int ExitCode { get; init; }
    public string BackupPath { get; init; } = "";
    public string Error { get; init; } = "";
}

public sealed record UninstallBatchResultDto
{
    public bool Ok { get; init; }
    public List<UninstallAppResultDto> Results { get; init; } = new();
    public List<JunkItemDto> DetectedJunk { get; init; } = new();
}

public sealed record CleanJunkResultDto
{
    public bool Ok { get; init; }
    public int Deleted { get; init; }
    public int Failed { get; init; }
    public int Blocked { get; init; }
    public long FreedKb { get; init; }
    public string TrashDir { get; init; } = "";
    public string ManifestPath { get; init; } = "";
    public List<string> CleanedIds { get; init; } = new();
    public List<string> Errors { get; init; } = new();
}

public sealed record RecoveryItemDto
{
    public required string Id { get; init; }
    public required string Kind { get; init; }          // batch / regBackup
    public required string KindLabel { get; init; }
    public required string TargetName { get; init; }
    public required string Created { get; init; }
    public required string Summary { get; init; }
    public required string FilePath { get; init; }
    public int ItemCount { get; init; }
    public long SizeKb { get; init; }
}

public sealed record RestoreResultDto
{
    public bool Ok { get; init; }
    public bool DryRun { get; init; }
    public int Restored { get; init; }
    public int Failed { get; init; }
    public string Summary { get; init; } = "";
    public string Error { get; init; } = "";
    public List<string> Details { get; init; } = new();
}

public sealed record ProgressEventDto
{
    public required string Channel { get; init; }       // scanApps / uninstall / scanJunk / cleanJunk
    public required string Stage { get; init; }
    public string Message { get; init; } = "";
    public int Current { get; init; }
    public int Total { get; init; }
    public string? AppId { get; init; }
}

public sealed record SystemStatusDto
{
    public bool IsElevated { get; init; }
    public string AppVersion { get; init; } = "2.0.0";
    public string BcuEngineVersion { get; init; } = "6.3 (Apache-2.0)";
    public string OsVersion { get; init; } = "";
    public string SandboxDir { get; init; } = "";
    public string TrashDir { get; init; } = "";
    public string BackupDir { get; init; } = "";
    public string LogsDir { get; init; } = "";
}

public static class CorePaths
{
    public static string BaseDataDir
    {
        get
        {
            var custom = Environment.GetEnvironmentVariable("OU_DATA_ROOT");
            if (!string.IsNullOrWhiteSpace(custom))
                return Path.GetFullPath(custom);
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OpenUninstall");
        }
    }

    public static string TrashRootDir
    {
        get
        {
            var custom = Environment.GetEnvironmentVariable("OU_TRASH_ROOT");
            return !string.IsNullOrWhiteSpace(custom)
                ? Path.GetFullPath(custom)
                : Path.Combine(BaseDataDir, "trash");
        }
    }

    public static string BackupRootDir
    {
        get
        {
            var custom = Environment.GetEnvironmentVariable("OU_BACKUP_ROOT");
            return !string.IsNullOrWhiteSpace(custom)
                ? Path.GetFullPath(custom)
                : Path.Combine(BaseDataDir, "backups");
        }
    }

    public static string LogsDir
    {
        get
        {
            var custom = Environment.GetEnvironmentVariable("OU_LOGS_ROOT");
            return !string.IsNullOrWhiteSpace(custom)
                ? Path.GetFullPath(custom)
                : Path.Combine(BaseDataDir, "logs");
        }
    }

    private static readonly HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "item";
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray();
        var cleaned = new string(chars).Trim().TrimEnd('.', ' ');
        if (cleaned.Length > 60) cleaned = cleaned[..60].TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(cleaned)) return "item";
        // 避免 Windows 保留设备名（如 CON / NUL / AUX / COM1，含 CON.regbak.json 也会被 Win32 当作设备句柄）
        var stem = cleaned.Split('.')[0];
        if (WindowsReservedDeviceNames.Contains(stem))
            cleaned = "_" + cleaned;
        return cleaned;
    }
}

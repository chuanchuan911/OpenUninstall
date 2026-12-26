using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using UninstallTools;
using UninstallTools.Uninstaller;

namespace OpenUninstall.Core;

public sealed partial class BcuEngineService
{
    // An equality check for a previously reviewed operation, not a permission.
    // Recompute from the fresh entry. Never execute command text from the UI.
    internal static UninstallPlanDto BuildPlan(ApplicationUninstallerEntry entry, bool requestSilent, bool elevated,
        bool scanDrives = false, bool ownershipComplete = true)
    {
        try { return ResolvePlan(entry, requestSilent, elevated, scanDrives, ownershipComplete); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or UnauthorizedAccessException
            or IOException or NotSupportedException or System.ComponentModel.Win32Exception or RegexMatchTimeoutException)
        {
            return new UninstallPlanDto { ModeLabel = "已保护", Reason = "卸载信息不可读或不完整，请重新扫描" };
        }
    }

    internal static bool IsGlobalScoop(ApplicationUninstallerEntry entry) =>
        entry.UninstallerKind == UninstallerType.PowerShell && IsScoopUninstallEntry(entry) &&
        (entry.RatingId ?? "").EndsWith(" (global)", StringComparison.Ordinal);

    private static UninstallPlanDto ResolvePlan(ApplicationUninstallerEntry entry, bool requestSilent, bool elevated,
        bool scanDrives, bool ownershipComplete)
    {
        var registry = !string.IsNullOrWhiteSpace(entry.RegistryPath);
        var kind = entry.UninstallerKind;
        var (risk, riskReason) = ClassifyAppRisk(entry);
        var critical = risk == "critical" || entry.IsProtected;
        var steam = kind == UninstallerType.Steam;
        var silent = requestSilent && !critical && !steam && kind != UninstallerType.SimpleDelete;
        var admin = !elevated && (registry
            ? SafetyGate.NormalizeRegKey(entry.RegistryPath).StartsWith(@"HKEY_LOCAL_MACHINE\", StringComparison.OrdinalIgnoreCase)
            : kind != UninstallerType.StoreApp && !steam && (!IsScoopUninstallEntry(entry) || IsGlobalScoop(entry)));

        UninstallPlanDto Denied(string reason) => new() { Reason = reason, ModeLabel = "已保护", NeedsAdminHint = admin };
        if (kind == UninstallerType.Oculus)
            return Denied("请在 Meta Quest 官方客户端内卸载。此工具不能回滚对游戏库的直接删除。");
        if (entry.IsProtected || entry.SystemComponent || (critical && kind == UninstallerType.StoreApp))
            return Denied(string.IsNullOrEmpty(riskReason) ? "系统组件受保护" : riskReason);

        var useTrash = kind == UninstallerType.SimpleDelete;
        var exe = "";
        var args = "";
        if (!useTrash)
        {
            var command = silent && entry.QuietUninstallPossible && !string.IsNullOrWhiteSpace(entry.QuietUninstallString)
                ? entry.QuietUninstallString : entry.UninstallString;
            if (string.IsNullOrWhiteSpace(command))
                return Denied("没有可用的卸载命令");
            if (command.Any(c => c is '\r' or '\n' or '\0') || !ParseUninstallCommand(command, out exe, out args))
                return Denied("无法安全解析卸载命令");
            var file = Path.GetFileName(exe);
            if (exe.Any(char.IsControl) || args.Any(ch => ch is '\0' or '\r' or '\n'))
                return Denied("命令展开后出现非法控制字符");
            if (kind is UninstallerType.Steam or UninstallerType.StoreApp or UninstallerType.Chocolatey &&
                !UninstallManager.MatchesProviderCommand(entry, command))
                return Denied("卸载命令与当前来源标识不一致，请重新扫描");
            var scoop = kind == UninstallerType.PowerShell && IsScoopUninstallEntry(entry);
            useTrash = !scoop && IsDangerousShellDelete(exe, args);
            if (scoop && !UninstallManager.MatchesProviderCommand(entry, command))
                return Denied("无法核实 Scoop 包、来源或安装范围");
            if (critical && (string.Equals(entry.QuietUninstallString?.Trim(), command.Trim(), StringComparison.OrdinalIgnoreCase) ||
                Regex.IsMatch(args, @"(?:^|\s)""?(?:/|--?)(?:s|silent|verysilent|q[nbrf]?[+!\-]?|quiet|passive|y|yes|noninteractive|unattended|assumeyes)""?(?=\s|$|[=:])",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
                return Denied("高危组件登记的卸载命令已包含静默参数，请直接使用厂商交互卸载程序");
            if (useTrash && !ShellTargetsExactDirectory(exe, args, entry.InstallLocation))
                return Denied("无法核实脚本只移除整个安装目录，已停止回收");
            if (!useTrash)
            {
                if (!scoop && (IsPowerShellExecutable(exe) ||
                    file.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase) || file.Equals("cmd", StringComparison.OrdinalIgnoreCase) ||
                    file.Equals("wscript.exe", StringComparison.OrdinalIgnoreCase) || file.Equals("cscript.exe", StringComparison.OrdinalIgnoreCase) ||
                    Path.GetExtension(file).ToLowerInvariant() is ".ps1" or ".vbs" or ".bat" or ".cmd"))
                    return Denied("无法确认脚本卸载范围，请使用官方卸载程序");
                if (!Path.IsPathFullyQualified(exe))
                {
                    var basename = Path.GetFileNameWithoutExtension(file);
                    if (!string.Equals(file, exe, StringComparison.Ordinal) ||
                        (Path.GetExtension(file).Length != 0 && !file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
                        return Denied("卸载程序路径不明确");
                    if (scoop && basename.Equals("powershell", StringComparison.OrdinalIgnoreCase))
                        exe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                    else if (basename.Equals("msiexec", StringComparison.OrdinalIgnoreCase) ||
                             basename.Equals("rundll32", StringComparison.OrdinalIgnoreCase) ||
                             basename.Equals("sdbinst", StringComparison.OrdinalIgnoreCase))
                        exe = Path.Combine(Environment.SystemDirectory, basename + ".exe");
                    else
                        return Denied("无法确定卸载程序的绝对路径");
                }
                if (exe.Length < 3 || !char.IsAsciiLetter(exe[0]) || exe[1] != ':' || exe.IndexOf(':', 2) >= 0)
                    return Denied("仅允许本地卸载程序");
                if (!SafetyGate.IsLiteralAbsolutePath(exe))
                    return Denied("卸载程序路径存在无法核实的变量");
                if (!ParseUninstallCommand(entry.UninstallString, out var standardExe, out var standardArgs))
                    return Denied("无法核对标准卸载目标");
                if (Regex.IsMatch(args, @"(?:^|\s)""?(?:[/-](?:force|prompt)restart|REBOOT=(?!ReallySuppress\b)\S+)",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    return Denied("已拒绝会触发系统重启的卸载命令");
                args = BuildUninstallArguments(exe, args, kind, silent);
                if (file.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase) ||
                    file.Equals("msiexec", StringComparison.OrdinalIgnoreCase))
                {
                    if (!MsiCommandIdentity.TryRead(entry, entry.UninstallString, out var product) ||
                        !MsiCommandIdentity.TryRead(entry, $"\"{exe}\" {args}", out var selected) || product != selected ||
                        !Regex.IsMatch(args, @"(?:^|\s)[/\-](?:X(?=\s*""?\{)|uninstall(?=\s))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                        return Denied("MSI 卸载命令、系统程序或产品编号不一致");
                }
                else if (!string.Equals(command, entry.UninstallString, StringComparison.Ordinal) &&
                         !string.Equals(standardExe, exe, StringComparison.OrdinalIgnoreCase))
                    return Denied("静默命令变更了卸载程序，无法核对目标");
                else if (kind == UninstallerType.Msiexec)
                {
                    if (!IsBundleRemoval(standardArgs) || !IsBundleRemoval(args))
                        return Denied("无法确认安装包引导程序会执行卸载");
                }
            }
        }

        string display;
        var treeObservation = "";
        if (useTrash)
        {
            if (!ownershipComplete) return Denied("部分软件来源未能完整读取，无法核实目录是否被共用");
            if (critical) return Denied("高危组件禁止通过移除目录卸载");
            var location = SafetyGate.CanonicalizePath(entry.InstallLocation);
            if (string.IsNullOrEmpty(location) || !SafetyGate.IsLiteralAbsolutePath(entry.InstallLocation)) return Denied("无有效安装目录，不能安全回收");
            if (Directory.Exists(location))
            {
                var verdict = SafetyGate.CheckPath(location, allowReal: true);
                if (!verdict.Allowed) return Denied(verdict.Reason);
                treeObservation = Fingerprint.Tree(location, true);
            }
            else if (registry || entry.IsRegistered || entry.IsOrphaned)
                return Denied("无法读取安装目录，请重新扫描");
            exe = args = "";
            silent = false;
            display = $"[移入可还原的批次回收站] {location}";
        }
        else
        {
            display = string.IsNullOrWhiteSpace(args) ? $"\"{exe}\"" : $"\"{exe}\" {args}";
        }

        var registration = registry ? RegBackupService.ObserveRegistration(entry.RegistryPath) : "";
        var fileVersion = "";
        if (!useTrash)
        {
            if (!SafetyGate.IsLocalExecutablePath(exe)) return Denied("卸载程序路径不安全或不可用");
            if (File.Exists(exe)) fileVersion = ExecutableObservation.Preview(exe);
            else if (entry.IsRegistered || entry.IsOrphaned)
                return Denied("登记的卸载程序缺失或不可访问，请核实安装状态");
        }
        var data = JsonSerializer.SerializeToUtf8Bytes(new
        {
            id = ComputeEntryId(entry), entry.DisplayName, entry.DisplayVersion, entry.Publisher,
            kind, entry.InstallLocation, entry.RegistryPath, entry.UninstallString, registration, fileVersion,
            entry.QuietUninstallString, risk, useTrash, treeObservation, silent, exe, args, elevated, scanDrives
        });
        return new UninstallPlanDto
        {
            Allowed = true, UseTrash = useTrash, TreeObservation = treeObservation, Silent = silent, Executable = exe, Arguments = args, Command = display,
            ExecutableObservation = fileVersion,
            ModeLabel = useTrash ? "回收站接管" : steam ? "Steam 官方交互" :
                critical ? "高危组件，仅允许交互" : silent ? "请求静默卸载" : "标准卸载",
            NeedsAdminHint = admin, WillBackupReg = registry, Token = Convert.ToHexString(SHA256.HashData(data))
        };
    }

    private static bool IsBundleRemoval(string args) =>
        Regex.IsMatch(args, @"(?:^|\s)[/-]uninstall(?=\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) &&
        !Regex.IsMatch(args, @"(?:^|\s)""?[/-](?:install|repair|modify|layout|update|package)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool ShellTargetsExactDirectory(string exe, string args, string? installLocation)
    {
        if (!SafetyGate.IsLiteralAbsolutePath(installLocation)) return false;
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
        var ps = IsPowerShellExecutable(exe);
        var trimmed = args.Trim();
        if (ps)
        {
            var command = Regex.Match(trimmed, @"^(?:-(?:NoProfile|NonInteractive|NoLogo)\s+)*-Command\s+(?<cmd>.+)$", options);
            if (!command.Success) return false;
            trimmed = command.Groups["cmd"].Value.Trim();
            if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"') trimmed = trimmed[1..^1].Trim();
        }
        // Recognise only a complete, recursive directory operation. A glob, a single
        // file or an extra command must never be widened to a whole-directory move.
        var removal = ps
            ? Regex.Match(trimmed, @"^Remove-Item\s+(?<pre>(?:-(?:Force|Recurse|LiteralPath|Path)\s+)*)(?:'(?<dir>[^']+)'|""(?<dir>[^""]+)""|(?<dir>[^\s'""]+))(?<post>(?:\s+-(?:Force|Recurse))*)$", options)
            : Regex.Match(trimmed, @"^(?:/d\s+)?/c\s+(?:rd|rmdir)\s+(?<pre>(?:/[sq]\s+)*)(?:""(?<dir>[^""]+)""|(?<dir>[^\s""]+))(?<post>(?:\s+/[sq])*)$", options);
        if (!removal.Success) return false;
        var flags = removal.Groups["pre"].Value + " " + removal.Groups["post"].Value;
        var dir = removal.Groups["dir"].Value;
        return flags.Contains(ps ? "-Recurse" : "/s", StringComparison.OrdinalIgnoreCase) &&
            dir.IndexOfAny(['*', '?', '%', '$', '&', '|', '^', ';', (char)96, '[', ']']) < 0 &&
            SafetyGate.IsLiteralAbsolutePath(dir) &&
            string.Equals(SafetyGate.CanonicalizePath(dir), SafetyGate.CanonicalizePath(installLocation), StringComparison.OrdinalIgnoreCase);
    }

    internal static bool MatchesConfirmedPlan(UninstallPlanDto plan, string? token) =>
        plan.Allowed && !string.IsNullOrEmpty(token) && string.Equals(plan.Token, token, StringComparison.Ordinal);
}

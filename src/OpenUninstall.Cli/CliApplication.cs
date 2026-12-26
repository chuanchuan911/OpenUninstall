using System.Text.Json;
using OpenUninstall.Core;

namespace OpenUninstall.Cli;

internal sealed class CliApplication(TextWriter output, TextWriter error)
{
    private const string Version = "OpenUninstall 2.0.1 (BCUninstaller 6.3 Engine)";
    private const string Usage = """
        OpenUninstall 2.0.1 CLI (BCUninstaller 6.3 Engine)
          oucli version [--json]
          oucli list [--search <kw>] [--verbose] [--json]
          oucli uninstall (--target <name> | --id <id> | --target <name> --id <id>) [--silent|--interactive] [--force-critical] [--apply --allow-real] [--json]
          oucli residue --target <name> [--json]
          oucli clean --target <name> [--select <完整路径>]... [--apply --allow-real] [--json]
          oucli restore --in <manifest.json | *.regbak.json> [--apply --allow-real] [--json]
          oucli history [--json]
        默认只预演。真实执行须同时传入 --apply --allow-real。高危卸载还须 --force-critical --interactive。
        --select 可重复，仅清理本次扫描中唯一匹配且安全的文件、目录或注册表键，不追加默认项。
        """;

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private void Json(object data) => output.WriteLine(JsonSerializer.Serialize(data, JsonOptions));

    private int Fail(bool json, string message, int code)
    {
        if (json) Json(new { ok = false, error = message });
        else error.WriteLine($"错误：{message}");
        return code;
    }

    public async Task<int> RunAsync(string[] args)
    {
        CliOptions options;
        try
        {
            options = CliOptions.Parse(args);
        }
        catch (ArgumentException ex)
        {
            var json = args.Contains("--json");
            if (!json) error.WriteLine(Usage);
            return Fail(json, ex.Message, 2);
        }

        try
        {
            if (options.Command == "help")
            {
                if (options.Json) Json(new { ok = true, usage = Usage });
                else output.WriteLine(Usage);
                return 0;
            }
            if (options.Command == "version")
            {
                if (options.Json) Json(new { ok = true, version = Version });
                else output.WriteLine(Version);
                return 0;
            }

            if (options.Apply && !options.AllowReal)
                return Fail(options.Json, "拒绝：真实执行须同时传入 --apply --allow-real", 3);

            var engine = new BcuEngineService();
            switch (options.Command)
            {
                case "list":
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    string lastStage = "";
                    var apps = await engine.ListAppsAsync(forceRefresh: true, onProgress: ev =>
                    {
                        if (options.Verbose && ev.Message != lastStage)
                        {
                            lastStage = ev.Message;
                            error.WriteLine($"[{sw.ElapsedMilliseconds,6}ms] {ev.Stage}: {ev.Message} ({ev.Current}/{ev.Total})");
                        }
                    });
                    if (options.Search is { } search)
                        apps = apps.Where(a => a.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                            || a.Publisher.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();

                    if (options.Json) Json(new { ok = true, count = apps.Count, items = apps });
                    else
                    {
                        foreach (var a in apps)
                            output.WriteLine($"{a.Name,-42} {a.Source,-8} {a.UninstallerKind,-12} {RollbackTrashService.FormatSize(a.SizeKb),10}  {a.Id}");
                        output.WriteLine($"共 {apps.Count} 项");
                    }
                    return 0;
                }
                case "uninstall":
                {
                    var apps = await engine.ListAppsAsync(forceRefresh: true);
                    return await UninstallAsync(options, apps, async (id, tokens) =>
                    {
                        var work = engine.UninstallBatchAsync([id], options.Silent, autoScanJunk: false,
                            allowReal: options.AllowReal, allowCritical: options.ForceCritical, planTokens: tokens);
                        void Cancel(object? sender, ConsoleCancelEventArgs e)
                        {
                            e.Cancel = true;
                            engine.CancelActiveUninstallWait();
                        }
                        Console.CancelKeyPress += Cancel;
                        try { return await work; }
                        finally { Console.CancelKeyPress -= Cancel; }
                    });
                }
                case "residue":
                case "clean":
                    return await ScanOrCleanAsync(engine, options);
                case "restore":
                {
                    var path = options.InFile!;
                    var kind = Path.GetFileName(path).Equals("manifest.json", StringComparison.OrdinalIgnoreCase)
                        ? "batch" : "regBackup";
                    var result = await engine.RestoreRecoveryAsync(path, kind, options.Apply, options.AllowReal);
                    if (options.Json) Json(result);
                    else output.WriteLine(result.Ok ? result.Summary : $"失败：{result.Error}");
                    return result.Busy ? 4 : result.Ok ? 0 : result.Restored > 0 ? 1 : FailureCode(result.Error);
                }
                case "history":
                {
                    var items = RollbackTrashService.ListAllRecoveryItems();
                    if (options.Json) Json(new { ok = true, count = items.Count, items });
                    else
                        foreach (var it in items)
                            output.WriteLine($"{it.Created}  [{it.KindLabel}]  {it.TargetName}  ({it.Summary})  {it.FilePath}");
                    return 0;
                }
                default:
                    return Fail(options.Json, "未知命令", 2);
            }
        }
        catch (Exception ex)
        {
            return Fail(options.Json, ex.Message, 1);
        }
    }

    internal async Task<int> UninstallAsync(CliOptions options, IReadOnlyList<AppItemDto> apps,
        Func<string, IReadOnlyDictionary<string, string>, Task<UninstallBatchResultDto>> execute)
    {
        var matches = apps.Where(a => options.Id != null
            ? a.Id.Equals(options.Id, StringComparison.Ordinal)
            : a.Name.Equals(options.Target, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
            return Fail(options.Json, "找不到指定的程序", 1);
        if (matches.Count > 1)
        {
            var message = options.Id == null ? "程序同名，拒绝自动选择。请用 --id 指定唯一目标" : "程序 ID 不唯一，拒绝卸载";
            var candidates = matches.Select(a => new { a.Id, a.Name, a.Version, a.Publisher, a.Scope, a.Architecture }).ToList();
            if (options.Json) Json(new { ok = false, error = message, candidates });
            else
            {
                error.WriteLine(message);
                foreach (var a in candidates)
                    error.WriteLine($"{a.Id}  {a.Name}  {a.Version}  {a.Publisher}  {a.Scope}  {a.Architecture}");
            }
            return 3;
        }

        var app = matches[0];
        if (string.IsNullOrWhiteSpace(app.Id) || apps.Count(a => a.Id == app.Id) != 1)
            return Fail(options.Json, "程序 ID 无效或不唯一，拒绝卸载", 3);
        if (options.Target != null && !app.Name.Equals(options.Target, StringComparison.OrdinalIgnoreCase))
            return Fail(options.Json, "--id 与 --target 不匹配，拒绝卸载", 3);

        var plan = options.Silent ? app.SilentPlan : app.StandardPlan;
        var critical = app.IsProtected || app.RiskLevel.Equals("critical", StringComparison.OrdinalIgnoreCase);
        string? refusal = null;
        if (!plan.Allowed || string.IsNullOrWhiteSpace(plan.Token))
            refusal = string.IsNullOrWhiteSpace(plan.Reason) ? "没有可验证的卸载计划" : plan.Reason;
        else if (app.IsProtected)
            refusal = "系统受保护组件禁止卸载";
        else if (options.ForceCritical && options.Silent)
            refusal = "--force-critical 必须搭配 --interactive";
        else if (critical && !options.ForceCritical)
            refusal = $"高危或受保护组件（{app.RiskReason}），须显式传入 --force-critical --interactive";
        else if (!critical && app.RiskLevel is not ("normal" or "caution"))
            refusal = "无法识别风险级别";
        else if (!string.IsNullOrWhiteSpace(app.RegistryPath))
        {
            var verdict = SafetyGate.CheckRegistryKey(app.RegistryPath, allowReal: true);
            if (!verdict.Allowed) refusal = verdict.Reason;
        }

        if (!options.Apply)
        {
            if (options.Json)
                Json(new
                {
                    ok = refusal == null, dryRun = true, app.Id, target = app.Name, kind = app.UninstallerKind, app.Source,
                    app.RiskLevel, app.RiskReason, app.IsProtected, plan.Command, plan.ModeLabel,
                    allowed = refusal == null, reason = refusal ?? plan.Reason, plan.WillBackupReg, plan.NeedsAdminHint, error = refusal
                });
            else
            {
                output.WriteLine($"dry-run: {app.Name} ({app.Id} / {app.Source} / {app.UninstallerKind} / 风险 {app.RiskLevel}) {app.RiskReason}");
                output.WriteLine($"{plan.ModeLabel}  {plan.Command}");
                output.WriteLine($"备份注册表 {plan.WillBackupReg}  可能需要管理员权限 {plan.NeedsAdminHint}");
                if (refusal != null) error.WriteLine($"拒绝：{refusal}");
            }
            return refusal == null ? 0 : 3;
        }
        if (refusal != null)
            return Fail(options.Json, $"拒绝：{refusal}", 3);

        var result = await execute(app.Id, new Dictionary<string, string>(StringComparer.Ordinal) { [app.Id] = plan.Token });
        var item = result.Results.Count == 1 ? result.Results[0] : null;
        if (item is { TimedOut: true } or { ExecutionUncertain: true })
            item = item with { Ok = false, ExitCode = -1 };
        var ok = result.Ok && item is { Ok: true } && item.AppId == app.Id;
        var messageText = string.IsNullOrWhiteSpace(item?.Error) ? "无法确认指定程序的卸载结果" : item.Error;
        var pendingReboot = ok && item?.ExitCode == 3010;
        if (options.Json) Json(new { ok, dryRun = false, pendingReboot, result = item, error = ok ? null : messageText });
        else if (pendingReboot) output.WriteLine($"{app.Name} 需要重启后核实卸载结果（备份：{item?.BackupPath}）");
        else output.WriteLine(ok ? $"已卸载 {app.Name}（备份：{item?.BackupPath}）" : $"失败：{messageText}");
        return ok ? 0 : FailureCode(messageText);
    }

    private async Task<int> ScanOrCleanAsync(BcuEngineService engine, CliOptions options)
    {
        var target = options.Target!.Trim();
        if (options.Command == "clean")
        {
            // 按名称的残留扫描也会选中第一个活动条目。没有匹配项时仍允许查找已卸载程序的残留。
            var apps = await engine.ListAppsAsync(forceRefresh: true, includeSystem: true);
            if (apps.Count(a => a.Name.Equals(target, StringComparison.OrdinalIgnoreCase)) > 1)
                return Fail(options.Json, "程序同名，拒绝按名称自动清理", 3);
        }

        var junk = await engine.ScanJunkByNameAsync(target);
        if (options.Command == "residue")
        {
            if (options.Json) Json(new { ok = true, count = junk.Count, items = junk });
            else
            {
                foreach (var j in junk)
                    output.WriteLine($"[{j.KindLabel}] [{j.ConfidenceLabel}] {RollbackTrashService.FormatSize(j.SizeKb),10}  {j.Path}");
                output.WriteLine($"共发现 {junk.Count} 项残留");
            }
            return 0;
        }

        return await CleanAsync(options, junk, ids => engine.CleanJunkAsync(ids, target, options.AllowReal));
    }

    internal async Task<int> CleanAsync(CliOptions options, IReadOnlyList<JunkItemDto> junk,
        Func<IReadOnlyList<string>, Task<CleanJunkResultDto>> execute)
    {
        var selected = new List<JunkItemDto>();
        var conflicts = new List<string>();
        if (options.Selections.Count == 0)
            selected.AddRange(junk.Where(j => j.DefaultChecked && j.SafetyAllowed));
        else
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var byPath = junk.ToLookup(j => j.Path, StringComparer.OrdinalIgnoreCase);
            foreach (var path in options.Selections)
            {
                var matches = byPath[path].Take(2).ToArray();
                if (!seen.Add(path)) conflicts.Add($"重复选择：{path}");
                else if (matches.Length == 0) conflicts.Add($"本次扫描没有该路径：{path}");
                else if (matches.Length != 1) conflicts.Add($"路径匹配多个条目：{path}");
                else if (matches[0].Kind is not ("dir" or "file" or "regKey"))
                    conflicts.Add($"不支持选择该类型：{path}");
                else if (!matches[0].SafetyAllowed) conflicts.Add($"已保护：{path}（{matches[0].SafetyReason}）");
                else selected.Add(matches[0]);
            }
        }

        var byId = junk.ToLookup(j => j.Id, StringComparer.Ordinal);
        foreach (var item in selected)
            if (string.IsNullOrWhiteSpace(item.Id) || byId[item.Id].Count() != 1)
                conflicts.Add($"条目 ID 无效或不唯一：{item.Path}");

        var selectedIds = selected.Select(j => j.Id).ToList();
        if (!options.Apply || conflicts.Count > 0)
        {
            if (options.Json)
                Json(new
                {
                    ok = conflicts.Count == 0, dryRun = !options.Apply, total = junk.Count, selectedSafe = selected.Count,
                    selectedIds, selectedItems = selected, conflicts, items = junk, error = conflicts.FirstOrDefault()
                });
            else
            {
                output.WriteLine($"{(options.Apply ? "拒绝执行" : "dry-run")}: 共 {junk.Count} 项，匹配 {selected.Count} 项，冲突 {conflicts.Count} 项");
                foreach (var item in selected) output.WriteLine($"[{item.KindLabel}] {item.Path}");
                foreach (var conflict in conflicts) error.WriteLine(conflict);
            }
            return conflicts.Count == 0 ? 0 : 3;
        }

        var result = await execute(selectedIds);
        if (options.Json) Json(result);
        else
        {
            output.WriteLine($"已清理 {result.Deleted} 项，失败 {result.Failed} 项，拦截 {result.Blocked} 项，清单：{result.ManifestPath}");
            foreach (var message in result.Errors) error.WriteLine(message);
        }
        if (result.Blocked > 0 && result.Deleted == 0) return 3;
        return result.Ok ? 0 : result.Deleted > 0 ? 1 : FailureCode(result.Errors.FirstOrDefault() ?? "");
    }

    private static int FailureCode(string message)
    {
        if (message.StartsWith("另一个 OpenUninstall / oucli", StringComparison.Ordinal)
            || message.StartsWith("当前已有卸载", StringComparison.Ordinal))
            return 4;
        return message.StartsWith("安全拦截", StringComparison.Ordinal) || message.StartsWith("安全闸门拒绝", StringComparison.Ordinal)
            || message.StartsWith("无效或非法的恢复文件路径", StringComparison.Ordinal)
            || message.StartsWith("未启用真实操作模式", StringComparison.Ordinal) ? 3 : 1;
    }
}

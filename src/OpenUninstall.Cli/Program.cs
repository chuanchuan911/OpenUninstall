using System.Text;
using System.Text.Json;
using OpenUninstall.Core;

Console.OutputEncoding = Encoding.UTF8;

var jsonOpts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

if (args.Length == 0)
{
    PrintUsage();
    return 2;
}

var cmd = args[0].ToLowerInvariant();
string target = "", search = "", inFile = "";
bool asJson = false, apply = false, allowReal = false, silent = true, verbose = false, forceCritical = false;

for (var i = 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--json": asJson = true; break;
        case "--verbose": verbose = true; break;
        case "--apply": apply = true; break;
        case "--allow-real": allowReal = true; break;
        case "--force-critical": forceCritical = true; break;
        case "--silent": silent = true; break;
        case "--interactive": silent = false; break;
        case "--target" when i + 1 < args.Length: target = args[++i]; break;
        case "--search" when i + 1 < args.Length: search = args[++i]; break;
        case "--in" when i + 1 < args.Length: inFile = args[++i]; break;
        case "--help":
        case "-h":
            PrintUsage();
            return 0;
    }
}

var engine = new BcuEngineService();

try
{
    switch (cmd)
    {
        case "version":
            Console.WriteLine("OpenUninstall 2.0.1 (BCUninstaller 6.3 Engine)");
            return 0;

        case "list":
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string lastStage = "";
            var apps = await engine.ListAppsAsync(forceRefresh: true, onProgress: ev =>
            {
                if (verbose && ev.Message != lastStage)
                {
                    lastStage = ev.Message;
                    Console.Error.WriteLine($"[{sw.ElapsedMilliseconds,6}ms] {ev.Stage}: {ev.Message} ({ev.Current}/{ev.Total})");
                }
            });
            if (!string.IsNullOrWhiteSpace(search))
            {
                apps = apps.Where(a =>
                    a.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                    a.Publisher.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();
            }
            if (asJson)
                Console.WriteLine(JsonSerializer.Serialize(new { ok = true, count = apps.Count, items = apps }, jsonOpts));
            else
            {
                foreach (var a in apps)
                    Console.WriteLine($"{a.Name,-42} {a.Source,-8} {a.UninstallerKind,-12} {RollbackTrashService.FormatSize(a.SizeKb),10}");
                Console.WriteLine($"共 {apps.Count} 项");
            }
            return 0;
        }

        case "uninstall":
        {
            if (string.IsNullOrWhiteSpace(target))
                return Fail("缺少 --target", 2);

            var apps = await engine.ListAppsAsync(forceRefresh: true);
            var app = apps.FirstOrDefault(a => a.Name.Equals(target, StringComparison.OrdinalIgnoreCase));
            if (app == null)
                return Fail($"找不到程序：{target}", 1);

            if ((app.IsProtected || app.RiskLevel == "critical") && !forceCritical)
                return Fail($"拒绝：高危硬件驱动或系统受保护组件（{app.RiskReason}），如确认风险请显式传入 --force-critical --interactive", 3);

            if (!string.IsNullOrWhiteSpace(app.RegistryPath))
            {
                var v = SafetyGate.CheckRegistryKey(app.RegistryPath, allowReal);
                if (!v.Allowed)
                    return Fail($"拒绝：{v.Reason}", 3);
            }
            else if (!allowReal)
                return Fail("拒绝：未启用 --allow-real", 3);

            if (!apply)
            {
                if (asJson)
                    Console.WriteLine(JsonSerializer.Serialize(new { ok = true, dryRun = true, target = app.Name, kind = app.UninstallerKind, source = app.Source, riskLevel = app.RiskLevel }, jsonOpts));
                else
                    Console.WriteLine($"dry-run: {app.Name} ({app.Source} / {app.UninstallerKind} / 风险:{app.RiskLevel})");
                return 0;
            }

            var res = await engine.UninstallBatchAsync(new[] { app.Id }, silent, autoScanJunk: false, allowReal, allowCritical: forceCritical);
            var item = res.Results.FirstOrDefault();
            if (asJson)
                Console.WriteLine(JsonSerializer.Serialize(new { ok = res.Ok, dryRun = false, result = item }, jsonOpts));
            else
                Console.WriteLine(res.Ok ? $"已卸载 {app.Name}（备份：{item?.BackupPath}）" : $"失败：{item?.Error}");
            return res.Ok ? 0 : 1;
        }

        case "residue":
        {
            if (string.IsNullOrWhiteSpace(target))
                return Fail("缺少 --target", 2);

            var junk = await engine.ScanJunkByNameAsync(target);
            if (asJson)
                Console.WriteLine(JsonSerializer.Serialize(new { ok = true, count = junk.Count, items = junk }, jsonOpts));
            else
            {
                foreach (var j in junk)
                    Console.WriteLine($"[{j.KindLabel}] [{j.ConfidenceLabel}] {RollbackTrashService.FormatSize(j.SizeKb),10}  {j.Path}");
                Console.WriteLine($"共发现 {junk.Count} 项残留");
            }
            return 0;
        }

        case "clean":
        {
            if (string.IsNullOrWhiteSpace(target))
                return Fail("缺少 --target", 2);

            var junk = await engine.ScanJunkByNameAsync(target);
            var safeIds = junk.Where(j => j.DefaultChecked && j.SafetyAllowed).Select(j => j.Id).ToList();

            if (!apply)
            {
                if (asJson)
                    Console.WriteLine(JsonSerializer.Serialize(new { ok = true, dryRun = true, total = junk.Count, selectedSafe = safeIds.Count, items = junk }, jsonOpts));
                else
                    Console.WriteLine($"dry-run: 共 {junk.Count} 项，其中安全高置信 {safeIds.Count} 项");
                return 0;
            }

            var res = await engine.CleanJunkAsync(safeIds, target, allowReal);
            if (asJson)
                Console.WriteLine(JsonSerializer.Serialize(res, jsonOpts));
            else
                Console.WriteLine($"已清理 {res.Deleted} 项，失败 {res.Failed} 项，清单：{res.ManifestPath}");
            return res.Blocked > 0 && res.Deleted == 0 ? 3 : (res.Ok ? 0 : 1);
        }

        case "restore":
        {
            if (string.IsNullOrWhiteSpace(inFile))
                return Fail("缺少 --in", 2);

            using var crossLock = BcuEngineService.TryAcquireCrossProcessMutationLock(0);
            if (crossLock == null)
                return Fail("另一个 OpenUninstall / oucli 进程正在执行卸载、清理或还原任务，请等待完成后重试", 4);

            var isBatch = Path.GetFileName(inFile).Equals("manifest.json", StringComparison.OrdinalIgnoreCase);
            var res = isBatch
                ? RollbackTrashService.RestoreBatch(inFile, apply, allowReal)
                : RegBackupService.RestoreBackup(inFile, apply, allowReal);

            AuditLogService.WriteAudit("restore", new
            {
                kind = isBatch ? "batch" : "regBackup",
                filePath = inFile,
                apply,
                ok = res.Ok,
                restored = res.Restored,
                failed = res.Failed,
                summary = res.Summary,
                error = res.Error
            });

            if (asJson)
                Console.WriteLine(JsonSerializer.Serialize(res, jsonOpts));
            else
                Console.WriteLine(res.Ok ? res.Summary : $"失败：{res.Error}");

            if (!res.Ok && (res.Error.Contains("拒绝") || res.Error.Contains("安全拦截") || res.Error.Contains("allow-real")))
                return 3;
            return res.Ok ? 0 : 1;
        }

        case "history":
        {
            var items = RollbackTrashService.ListAllRecoveryItems();
            if (asJson)
                Console.WriteLine(JsonSerializer.Serialize(new { ok = true, count = items.Count, items }, jsonOpts));
            else
            {
                foreach (var it in items)
                    Console.WriteLine($"{it.Created}  [{it.KindLabel}]  {it.TargetName}  ({it.Summary})  {it.FilePath}");
            }
            return 0;
        }

        default:
            PrintUsage();
            return 2;
    }
}
catch (Exception ex)
{
    return Fail(ex.Message, 1);
}

int Fail(string msg, int code)
{
    if (asJson)
        Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error = msg }, jsonOpts));
    else
        Console.Error.WriteLine("错误: " + msg);
    return code;
}

static void PrintUsage()
{
    Console.WriteLine("OpenUninstall 2.0.1 CLI (BCUninstaller 6.3 Engine)");
    Console.WriteLine("  oucli list [--search <kw>] [--json]");
    Console.WriteLine("  oucli uninstall --target <name> [--apply] [--allow-real] [--silent|--interactive] [--json]");
    Console.WriteLine("  oucli residue --target <name> [--json]");
    Console.WriteLine("  oucli clean --target <name> [--apply] [--allow-real] [--json]");
    Console.WriteLine("  oucli restore --in <manifest.json | *.regbak.json> [--apply] [--allow-real] [--json]");
    Console.WriteLine("  oucli history [--json]");
}

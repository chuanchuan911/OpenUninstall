using UninstallTools;
using UninstallTools.Junk;
using UninstallTools.Junk.Containers;
using UninstallTools.Startup.Normal;

namespace OpenUninstall.Core;

public sealed partial class BcuEngineService
{
    internal sealed class LiveOwnership
    {
        private readonly List<(string RootPath, string AppName)> _roots;
        private readonly HashSet<string> _registry;
        private readonly HashSet<string> _publishers;
        private readonly HashSet<string> _names;
        private readonly HashSet<string> _ids;
        private readonly HashSet<string> _providerIds;

        public LiveOwnership(IReadOnlyList<ApplicationUninstallerEntry> inventory)
        {
            _roots = CollectOtherInstalledRoots(inventory, Array.Empty<ApplicationUninstallerEntry>());
            _registry = inventory.Select(e => SafetyGate.NormalizeRegKey(e.RegistryPath)).Where(s => s.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            _publishers = inventory.Select(e => (e.Publisher ?? "").Trim()).Where(s => s.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            _names = inventory.SelectMany(e => new[] { e.DisplayName?.Trim(), e.DisplayNameTrimmed?.Trim() })
                .OfType<string>().Where(s => s.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _ids = inventory.Select(ComputeEntryId).ToHashSet(StringComparer.Ordinal);
            _providerIds = inventory.Select(ProviderIdentity).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        public string? Reject(JunkItemDto item, IJunkResult? raw, bool allowReal)
        {
            if (!item.SafetyAllowed)
                return string.IsNullOrWhiteSpace(item.SafetyReason) ? "扫描结果已标为受保护" : item.SafetyReason;
            if (raw?.Application is { } parent && ProviderIdentity(parent) is { } provider && _providerIds.Contains(provider))
                return "同一来源的软件包仍存在，已停止清理";
            if (_ids.Contains(item.AppId) || _names.Contains(item.AppName.Trim()))
                return "发现仍在安装的同名应用，已暂停清理，请重新扫描";

            var kind = item.Kind;
            var path = item.Path;
            var valueName = item.ValueName;
            if (kind == "startup")
            {
                if (raw is not StartupJunkNode { Entry: StartupEntry { Disabled: false } entry, Application: { } app })
                    return "不支持回滚的启动项";
                if (IsSharedOrAncestorOfInstalledApp(SafetyGate.CanonicalizePath(app.InstallLocation), _roots, out var owner))
                    return $"启动程序的安装位置与在用软件 {owner} 重叠";
                kind = entry.IsRegKey ? "regValue" : "file";
                path = entry.IsRegKey ? entry.ParentLongName : entry.FullLongName;
                valueName = entry.EntryLongName;
            }
            if (kind is "dir" or "file")
            {
                var verdict = SafetyGate.CheckPath(path, allowReal);
                if (!verdict.Allowed) return verdict.Reason;
                var canon = SafetyGate.CanonicalizePath(path);
                if (SafetyGate.IsReparsePoint(canon) || !(kind == "dir" ? Directory.Exists(canon) : File.Exists(canon)))
                    return "原对象已缺失、变为链接或类型变化";
                if (IsSharedOrAncestorOfInstalledApp(canon, _roots, out var owner))
                    return $"路径与在用软件 {owner} 重叠";
            }
            else if (kind is "regKey" or "regValue")
            {
                var verdict = kind == "regValue" ? SafetyGate.CheckRegistryValue(path, valueName, allowReal)
                    : SafetyGate.CheckRegistryKey(path, allowReal);
                if (!verdict.Allowed) return verdict.Reason;
                var key = SafetyGate.NormalizeRegKey(path);
                if (_registry.Any(reg => SafetyGate.PathHasPrefix(key, reg) ||
                    (kind == "regKey" && SafetyGate.PathHasPrefix(reg, key))))
                    return "注册表项与在用软件重叠";
                if (IsClassesRegistryPath(key) && IsLiveComClsidKey(key)) return "COM 组件仍在使用或无法核实";
                if (kind == "regKey" && IsSharedVendorRootRegistryKey(key, _publishers, out var reason)) return reason;
            }
            else return "不支持可恢复清理";
            if (item.Kind == "startup" && item.Observation.Length > 0 &&
                Observe(item, raw).Observation != item.Observation)
                return "启动项的命令、归属或内容已变化";
            return null;
        }
    }
}

using UninstallTools.Junk;
using UninstallTools.Junk.Containers;
using UninstallTools.Startup.Normal;

namespace OpenUninstall.Core;

public sealed partial class BcuEngineService
{
    internal static JunkItemDto MergeEvidence(JunkItemDto first, JunkItemDto next)
    {
        var sameApp = first.AppId == next.AppId;
        // A risk veto can downgrade a high numerical score (notably startup items).
        static int Rank(string level) => level switch { "veryGood" => 3, "good" => 2, "questionable" => 1, _ => 0 };
        var weakest = (Rank(next.Confidence), next.ConfidenceScore).CompareTo(
            (Rank(first.Confidence), first.ConfidenceScore)) < 0 ? next : first;
        var allowed = first.SafetyAllowed && next.SafetyAllowed && sameApp;
        return first with
        {
            SafetyAllowed = allowed,
            SafetyReason = !sameApp ? "多个应用同时指向此项，无法证明独占归属" :
                !first.SafetyAllowed ? first.SafetyReason : next.SafetyReason,
            Confidence = weakest.Confidence,
            ConfidenceLabel = weakest.ConfidenceLabel,
            ConfidenceScore = weakest.ConfidenceScore,
            Reasons = first.Reasons.Concat(next.Reasons).Distinct().ToList(),
            DefaultChecked = allowed && first.DefaultChecked && next.DefaultChecked
        };
    }

    private static JunkItemDto Protected(JunkItemDto item, string reason) => item with
    {
        DefaultChecked = false, SafetyAllowed = false, SafetyReason = reason, Observation = ""
    };

    private static (string Kind, string Path, string Value) Physical(JunkItemDto item, IJunkResult? raw)
    {
        if (item.Kind == "startup" && raw is StartupJunkNode { Entry: StartupEntry entry })
            return entry.IsRegKey
                ? ("regValue", SafetyGate.NormalizeRegKey(entry.ParentLongName), entry.EntryLongName)
                : ("file", entry.FullLongName, "");
        return (item.Kind, item.Path, item.ValueName);
    }

    internal static JunkItemDto Observe(JunkItemDto item, IJunkResult? raw)
    {
        if (!item.SafetyAllowed) return item with { DefaultChecked = false };
        var (kind, path, name) = Physical(item, raw);
        try
        {
            var observed = item.Kind == "startup" ? ObserveStartup(raw) : kind switch
            {
                "file" or "dir" when SafetyGate.IsLiteralAbsolutePath(path) => Fingerprint.Tree(path, kind == "dir"),
                "regKey" => RegBackupService.ObserveKey(path, (raw as RegistryKeyJunk)?.ExpectedComServer),
                "regValue" when RegBackupService.CaptureSingleValue(path, name) is { } value => Fingerprint.Json(value),
                _ => ""
            };
            if (observed.Length != 0) return item with { Observation = observed };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or System.ComponentModel.Win32Exception or ArgumentException or NotSupportedException)
        {
            return Protected(item, "无法读取完整内容，已阻止清理");
        }
        return Protected(item, "未能确认扫描对象，请重新扫描");
    }

    // A checked parent must not silently erase a child that was unchecked,
    // is protected, or belongs to another application. Compare actual startup
    // file/value locations, not their decorated labels.
    internal static bool ContainsCandidate(JunkItemDto parent, JunkItemDto child, IJunkResult? raw)
    {
        if (parent.Id == child.Id || parent.Kind is not ("dir" or "regKey")) return false;
        var (kind, path, _) = Physical(child, raw);
        if (parent.Kind == "dir" && kind is "dir" or "file")
            return SafetyGate.PathHasPrefix(path, parent.Path);
        if (parent.Kind == "regKey" && kind is "regKey" or "regValue")
            return SafetyGate.PathHasPrefix(SafetyGate.NormalizeRegKey(path), SafetyGate.NormalizeRegKey(parent.Path));
        return false;
    }

    private static void ProtectContainers(List<JunkItemDto> items, Dictionary<string, IJunkResult> raw)
    {
        for (var i = 0; i < items.Count; ++i)
        {
            var parent = items[i];
            if (!parent.SafetyAllowed || parent.Kind is not ("dir" or "regKey")) continue;
            foreach (var child in items)
            {
                if (!ContainsCandidate(parent, child, raw.GetValueOrDefault(child.Id))) continue;
                if (!child.SafetyAllowed || parent.AppId != child.AppId)
                {
                    items[i] = Protected(parent, "包含已保护的子项或属于其他应用的内容");
                    break;
                }
                if (!child.DefaultChecked) items[i] = parent with { DefaultChecked = false };
            }
        }
    }
}

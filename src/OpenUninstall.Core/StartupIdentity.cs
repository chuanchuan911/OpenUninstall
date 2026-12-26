using Microsoft.Win32;
using UninstallTools.Junk;
using UninstallTools.Junk.Containers;
using UninstallTools.Startup.Normal;

namespace OpenUninstall.Core;

public sealed partial class BcuEngineService
{
    // Never authorize an old startup record by fingerprinting a replacement.
    // The recovery journal expects exactly the ordinary physical file/value fingerprint.
    private static string ObserveStartup(IJunkResult? raw)
    {
        if (raw is not StartupJunkNode { Entry: StartupEntry { Disabled: false } entry, Application: { } app } ||
            !SafetyGate.IsLiteralAbsolutePath(app.InstallLocation) || !SafetyGate.IsLiteralAbsolutePath(entry.CommandFilePath))
            return "";

        var root = SafetyGate.CanonicalizePath(app.InstallLocation);
        var exe = SafetyGate.CanonicalizePath(entry.CommandFilePath);
        if (root.Length == 0 || exe.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            !SafetyGate.PathHasPrefix(exe, root) || !SafetyGate.CheckPath(entry.CommandFilePath, allowReal: true).Allowed)
            return "";

        if (entry.IsRegKey)
        {
            var value = RegBackupService.CaptureSingleValue(entry.ParentLongName, entry.EntryLongName);
            return value?.StringValue is { } text && Enum.TryParse<RegistryValueKind>(value.Kind, out var kind) &&
                   entry.MatchesRegistryValue(kind, text) ? Fingerprint.Json(value) : "";
        }

        if (!SafetyGate.IsLiteralAbsolutePath(entry.FullLongName)) return "";
        using var locked = File.Open(entry.FullLongName, FileMode.Open, FileAccess.Read, FileShare.Read);
        return entry.StillExists() ? Fingerprint.Tree(entry.FullLongName, false) : "";
    }
}

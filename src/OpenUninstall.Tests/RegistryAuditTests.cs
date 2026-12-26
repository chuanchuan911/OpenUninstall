using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using OpenUninstall.Core;
using Xunit;
using static OpenUninstall.Core.RegBackupService;

namespace OpenUninstall.Tests;

public sealed class RegistryAuditTests : IDisposable
{
    private readonly string _id = "RegistryAudit_" + Guid.NewGuid().ToString("N");
    private readonly string _dir;
    private string SubKey => @"Software\OpenUninstall\" + _id;
    private string Root => @"HKEY_CURRENT_USER\" + SubKey;
    private string FilePath => Path.Combine(_dir, "test.regbak.json");

    public RegistryAuditTests()
    {
        _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), _id)).FullName;
    }

    public void Dispose()
    {
        try { Registry.CurrentUser.DeleteSubKeyTree(SubKey, throwOnMissingSubKey: false); }
        finally { Directory.Delete(_dir, recursive: true); }
    }

    private static RegValueSnapshot Str(string text, string name = "Item") =>
        new() { Name = name, Kind = "String", StringValue = text };

    private JsonObject Snapshot()
    {
        var doc = new RegBackupFile
        {
            RootKey = Root,
            Keys =
            [
                new() { Values = [Str("first")] },
                new() { RelativePath = @"\Child", Values = [Str("old")] }
            ]
        };
        return JsonSerializer.SerializeToNode(doc, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        })!.AsObject();
    }

    private void Save(JsonObject doc) => File.WriteAllText(FilePath, doc.ToJsonString());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LateConflictRejectsWholeTreeAndPreservesNewValue(bool apply)
    {
        Save(Snapshot());
        using var child = Registry.CurrentUser.CreateSubKey(SubKey + @"\Child");
        child.SetValue("ITEM", "new");
        var result = RestoreBackup(FilePath, apply, false);
        using var root = Registry.CurrentUser.OpenSubKey(SubKey)!;
        Assert.Equal("new", child.GetValue("Item"));
        Assert.Null(root.GetValue("Item"));
        Assert.False(result.Ok);
        Assert.Equal(!apply, result.DryRun);
        Assert.Equal(0, result.Restored);
        Assert.True(result.Failed > 0);
        Assert.Contains("冲突", result.Error);
    }

    [Fact]
    public void SingleValueDoesNotReplaceTypeOrContent()
    {
        using var root = Registry.CurrentUser.CreateSubKey(SubKey);
        root.SetValue("", "new");
        Assert.False(WriteSingleValue(Root, Str("old", ""), false));
        Assert.Equal("new", root.GetValue(""));
        root.SetValue("Item", "old", RegistryValueKind.ExpandString);
        Assert.False(WriteSingleValue(Root, Str("old"), false));
        Assert.Equal(RegistryValueKind.ExpandString, root.GetValueKind("Item"));
    }

    [Theory]
    [InlineData("missing-view")]
    [InlineData("null-view")]
    [InlineData("blank-view")]
    [InlineData("wrong-format")]
    [InlineData("missing-format")]
    [InlineData("missing-root-entry")]
    [InlineData("missing-parent")]
    [InlineData("missing-relative-path")]
    [InlineData("missing-values")]
    [InlineData("duplicate-path")]
    [InlineData("duplicate-name")]
    [InlineData("missing-name")]
    [InlineData("missing-kind")]
    [InlineData("numeric-kind")]
    [InlineData("extra-payload")]
    [InlineData("empty-segment")]
    [InlineData("unsafe-normalization")]
    [InlineData("overlong-name")]
    [InlineData("overlong-segment")]
    public void InvalidSnapshotRejectedBeforeAnyWrite(string problem)
    {
        var doc = Snapshot();
        var keys = doc["keys"]!.AsArray();
        var child = keys[1]!.AsObject();
        var values = child["values"]!.AsArray();
        var value = values[0]!.AsObject();
        switch (problem)
        {
            case "missing-view": doc.Remove("view"); break;
            case "null-view": doc["view"] = null; break;
            case "blank-view": doc["view"] = " "; break;
            case "wrong-format": doc["format"] = 42; break;
            case "missing-format": doc.Remove("format"); break;
            case "missing-root-entry": keys.RemoveAt(0); break;
            case "missing-parent": child["relativePath"] = @"\Absent\Child"; break;
            case "missing-relative-path": keys[0]!.AsObject().Remove("relativePath"); break;
            case "missing-values": child.Remove("values"); break;
            case "duplicate-path": keys.Add(new JsonObject { ["relativePath"] = @"\CHILD", ["values"] = new JsonArray() }); break;
            case "duplicate-name": values.Add(new JsonObject { ["name"] = "item", ["kind"] = "String", ["stringValue"] = "other" }); break;
            case "missing-name": value.Remove("name"); break;
            case "missing-kind": value.Remove("kind"); break;
            case "numeric-kind": value["kind"] = "1"; break;
            case "extra-payload": value["numericValue"] = 23; break;
            case "empty-segment": child["relativePath"] = @"\\Child"; break;
            case "unsafe-normalization": child["relativePath"] = @"\Child "; break;
            case "overlong-name": value["name"] = new string('x', 16384); break;
            case "overlong-segment": child["relativePath"] = "\\" + new string('x', 256); break;
            default: throw new ArgumentOutOfRangeException(nameof(problem));
        }
        Save(doc);
        var preview = RestoreBackup(FilePath, false, false);
        var applied = RestoreBackup(FilePath, true, false);
        using var root = Registry.CurrentUser.OpenSubKey(SubKey);
        Assert.Null(root);
        Assert.False(preview.Ok);
        Assert.False(applied.Ok);
        Assert.Null(ReadBackupFile(FilePath));
    }

    [Fact]
    public void HkcrWithoutProvenanceCannotBeRestored()
    {
        var doc = Snapshot();
        doc["rootKey"] = @"HKEY_CLASSES_ROOT\" + _id;
        Save(doc);
        Assert.False(RestoreBackup(FilePath, apply: false, allowReal: true).Ok);
    }

    [Fact]
    public void BackupPreservesExistingFile()
    {
        using var root = Registry.CurrentUser.CreateSubKey(SubKey);
        root.SetValue("Item", "new");
        File.WriteAllText(FilePath, "prior");
        var result = BackupKey(Root, FilePath);
        Assert.Equal("prior", File.ReadAllText(FilePath));
        Assert.False(result.Ok);
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public void BackupRejectsUnrestorableViewAndPaths()
    {
        using var root = Registry.CurrentUser.CreateSubKey(SubKey);
        Assert.False(BackupKey(Root, FilePath, view: RegistryView.Default).Ok);
        using var child = root.CreateSubKey("Child ");
        Assert.False(BackupKey(Root, FilePath).Ok);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    // 只改测试子键的 ACL。保留已获授权的句柄，以便在断言失败时也能恢复。
    private void WithDeniedChild(RegistryRights rights, Action check)
    {
        using var child = Registry.CurrentUser.CreateSubKey(SubKey + @"\Child");
        using var owner = Registry.CurrentUser.OpenSubKey(SubKey + @"\Child", RegistryKeyPermissionCheck.ReadWriteSubTree,
            RegistryRights.ReadPermissions | RegistryRights.ChangePermissions)!;
        var saved = owner.GetAccessControl(AccessControlSections.Access);
        var denied = owner.GetAccessControl(AccessControlSections.Access);
        using var identity = WindowsIdentity.GetCurrent();
        denied.AddAccessRule(new RegistryAccessRule(identity.User!, rights, AccessControlType.Deny));
        try
        {
            owner.SetAccessControl(denied);
            check();
        }
        finally
        {
            var current = owner.GetAccessControl(AccessControlSections.Access);
            current.SetSecurityDescriptorBinaryForm(saved.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
            owner.SetAccessControl(current);
        }
    }

    [Theory]
    [InlineData(RegistryRights.SetValue)]
    [InlineData(RegistryRights.QueryValues)]
    [InlineData(RegistryRights.EnumerateSubKeys)]
    public void UnreadableOrUnwritableChildDoesNotLeavePartialRestore(RegistryRights denied)
    {
        Save(Snapshot());
        WithDeniedChild(denied, () =>
        {
            var preview = RestoreBackup(FilePath, false, false);
            var applied = RestoreBackup(FilePath, true, false);
            using var root = Registry.CurrentUser.OpenSubKey(SubKey)!;
            Assert.Null(root.GetValue("Item"));
            Assert.False(preview.Ok);
            Assert.False(applied.Ok);
            Assert.Equal(0, applied.Restored);
        });
    }

    [Theory]
    [InlineData(RegistryView.Registry32)]
    [InlineData(RegistryView.Registry64)]
    public void LosslessBackupDeletePreviewRestoreAndRepeat(RegistryView view)
    {
        using var hkcu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
        using (var root = hkcu.CreateSubKey(SubKey))
        {
            root.SetValue("", "");
            root.SetValue("Expand", "%TEMP%", RegistryValueKind.ExpandString);
            root.SetValue("Multi", new[] { "甲", "", "乙" }, RegistryValueKind.MultiString);
            root.SetValue("Empty", Array.Empty<string>(), RegistryValueKind.MultiString);
            root.SetValue("Number", -1, RegistryValueKind.DWord);
            root.SetValue("Wide", -1L, RegistryValueKind.QWord);
            root.SetValue("Bytes", new byte[] { 0, 1, 255 }, RegistryValueKind.Binary);
            root.SetValue("None", Array.Empty<byte>(), RegistryValueKind.None);
            using var child = root.CreateSubKey("a/b:特殊*?");
            child.SetValue("N", new byte[] { 255, 0 }, RegistryValueKind.None);
        }
        Assert.Equal((true, 2, 9), BackupKey(Root, FilePath, view: view));
        Assert.Equal(view.ToString(), ReadBackupFile(FilePath)!.View);
        Assert.True(DeleteKeyTree(Root, false, view));
        Assert.True(TryKeyExists(Root, out var exists, view));
        Assert.False(exists);
        var preview = RestoreBackup(FilePath, false, false);
        Assert.True(preview.Ok, preview.Error);
        Assert.True(preview.DryRun);
        Assert.False(KeyExists(Root, view));
        var result = RestoreBackup(FilePath, true, false);
        Assert.True(result.Ok, result.Error);
        Assert.Equal(2, result.Restored);
        using var restored = hkcu.OpenSubKey(SubKey, true)!;
        restored.SetValue("Keep", "new");
        Assert.True(RestoreBackup(FilePath, true, false).Ok);
        Assert.Equal("new", restored.GetValue("Keep"));
        Assert.Equal("", restored.GetValue(""));
        Assert.Equal("%TEMP%", restored.GetValue("Expand", null, RegistryValueOptions.DoNotExpandEnvironmentNames));
        Assert.Equal(RegistryValueKind.ExpandString, restored.GetValueKind("Expand"));
        Assert.Equal(new[] { "甲", "", "乙" }, (string[])restored.GetValue("Multi")!);
        Assert.Empty((string[])restored.GetValue("Empty")!);
        Assert.Equal(-1, restored.GetValue("Number"));
        Assert.Equal(-1L, restored.GetValue("Wide"));
        Assert.Equal(new byte[] { 0, 1, 255 }, (byte[])restored.GetValue("Bytes")!);
        Assert.Equal(RegistryValueKind.None, restored.GetValueKind("None"));
        Assert.Empty((byte[])restored.GetValue("None")!);
        using var restoredChild = restored.OpenSubKey("a/b:特殊*?")!;
        Assert.Equal(RegistryValueKind.None, restoredChild.GetValueKind("N"));
        Assert.Equal(new byte[] { 255, 0 }, (byte[])restoredChild.GetValue("N")!);
    }

    [Fact]
    public void SinglePreviewApplyAndConflictAgree()
    {
        var snap = Str("old");
        Assert.True(RestoreSingleValue(Root, snap, false, false).Ok);
        Assert.False(KeyExists(Root));
        var applied = RestoreSingleValue(Root, snap, true, false);
        Assert.True(applied.Ok, applied.Error);
        Assert.True(WriteSingleValue(Root, snap, false));
        Assert.True(TryCaptureSingleValue(Root, "ITEM", out var exists, out var saved));
        Assert.True(exists);
        Assert.Equal("old", saved!.StringValue);
        Assert.True(TryCaptureSingleValue(Root, "absent", out exists, out saved));
        Assert.False(exists);
        Assert.Null(saved);
        using var root = Registry.CurrentUser.OpenSubKey(SubKey, true)!;
        root.SetValue("Item", "new");
        foreach (var apply in new[] { false, true })
        {
            var result = RestoreSingleValue(Root, snap, apply, false);
            Assert.False(result.Ok);
            Assert.Equal(!apply, result.DryRun);
            Assert.Contains("冲突", result.Error);
            Assert.Equal("new", root.GetValue("Item"));
        }
    }

    [Fact]
    public void DeniedReadIsNotAbsenceOrSuccessfulBackup()
    {
        Assert.True(TryKeyExists(Root, out var missing));
        Assert.False(missing);
        Assert.False(TryKeyExists(Root, out _, RegistryView.Default));
        Assert.False(TryKeyExists(Root + "\0", out _));
        WithDeniedChild(RegistryRights.QueryValues, () =>
        {
            Assert.False(TryKeyExists(Root + @"\Child", out _));
            Assert.False(TryCaptureSingleValue(Root + @"\Child", "Item", out _, out _));
            Assert.False(BackupKey(Root, FilePath).Ok);
            Assert.Empty(Directory.GetFiles(_dir));
            Assert.False(DeleteKeyTree(Root, false));
            Assert.True(KeyExists(Root));
        });
    }

    [Fact]
    public void IdenticalValueNeedsNoWritePermission()
    {
        using (var child = Registry.CurrentUser.CreateSubKey(SubKey + @"\Child"))
            child.SetValue("ITEM", "same");
        WithDeniedChild(RegistryRights.SetValue, () =>
        {
            Assert.True(RestoreSingleValue(Root + @"\Child", Str("same"), false, false).Ok);
            Assert.True(WriteSingleValue(Root + @"\Child", Str("same"), false));
        });
    }

    [Fact]
    public void DeniedDeleteRollsBackPreviouslyStagedDescendant()
    {
        using (var nested = Registry.CurrentUser.CreateSubKey(SubKey + @"\Child\Nested"))
            nested.SetValue("Keep", "present");
        WithDeniedChild(RegistryRights.Delete, () => Assert.False(DeleteKeyTree(Root, false)));
        using var original = Registry.CurrentUser.OpenSubKey(SubKey + @"\Child\Nested");
        Assert.NotNull(original);
        Assert.Equal("present", original.GetValue("Keep"));
    }

    [Theory]
    [InlineData("root-value")]
    [InlineData("child-content")]
    [InlineData("child-type")]
    [InlineData("added-value")]
    [InlineData("removed-value")]
    [InlineData("added-key")]
    [InlineData("removed-key")]
    [InlineData("different-root")]
    [InlineData("different-view")]
    [InlineData("corrupt")]
    public void BackupMismatchAlwaysLeavesCurrentTreeIntact(string change)
    {
        using var root = Registry.CurrentUser.CreateSubKey(SubKey);
        root.SetValue("A", "root");
        using var child = root.CreateSubKey(@"Child\Nested");
        child.SetValue("B", "before");
        root.CreateSubKey("Empty").Dispose();
        Assert.True(BackupKey(Root, FilePath).Ok);
        switch (change)
        {
            case "root-value": root.SetValue("A", "changed"); break;
            case "child-content": child.SetValue("B", "after"); break;
            case "child-type": child.SetValue("B", "before", RegistryValueKind.ExpandString); break;
            case "added-value": child.SetValue("", "added"); break;
            case "removed-value": child.DeleteValue("B"); break;
            case "added-key": child.CreateSubKey("New").Dispose(); break;
            case "removed-key": root.DeleteSubKey("Empty"); break;
            case "different-root":
            case "different-view":
                var doc = JsonNode.Parse(File.ReadAllText(FilePath))!.AsObject();
                if (change == "different-root") doc["rootKey"] = Root + @"\Other";
                else doc["view"] = "Registry32";
                Save(doc);
                break;
            case "corrupt": File.WriteAllText(FilePath, "{"); break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
        var before = Path.Combine(_dir, "before.json");
        var after = Path.Combine(_dir, "after.json");
        Assert.True(BackupKey(Root, before).Ok);
        Assert.False(DeleteBackedUpKey(Root, FilePath, false));
        Assert.True(BackupKey(Root, after).Ok);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(File.ReadAllText(before))!["keys"],
            JsonNode.Parse(File.ReadAllText(after))!["keys"]));
        Assert.True(File.Exists(FilePath));
    }

    [Fact]
    public void CheckedDeletionRequiresExactBackupAndLegacyDeleteIsIdempotent()
    {
        Assert.True(DeleteKeyTree(Root, false));
        using (var key = Registry.CurrentUser.CreateSubKey(SubKey + @"\Child\Nested"))
        {
            key.SetValue("", "value");
            key.SetValue("Value", new byte[] { 1, 2, 3 });
        }
        Assert.False(DeleteBackedUpKey(Root, FilePath, false));
        Assert.True(BackupKey(Root, FilePath).Ok);
        WithDeniedChild(RegistryRights.QueryValues, () => Assert.False(DeleteBackedUpKey(Root, FilePath, false)));
        Assert.True(DeleteBackedUpKey(Root, FilePath, false));
        Assert.False(KeyExists(Root));
        Assert.False(DeleteBackedUpKey(Root, FilePath, false));
        Assert.True(DeleteKeyTree(Root, false));
        Assert.True(RestoreBackup(FilePath, true, false).Ok);
        using var restored = Registry.CurrentUser.OpenSubKey(SubKey + @"\Child\Nested")!;
        Assert.Equal("value", restored.GetValue(""));
    }

    [Fact]
    public void CapturedValueDeletionRequiresSameKeyNameTypeAndData()
    {
        using var root = Registry.CurrentUser.CreateSubKey(SubKey);
        using var child = root.CreateSubKey("Child");
        root.SetValue("", "old");
        child.SetValue("", "old");
        root.SetValue("Keep", "old");
        var saved = CaptureSingleValue(Root, "")!;
        var deserialized = JsonSerializer.Deserialize<RegValueSnapshot>(JsonSerializer.Serialize(saved))!;
        Assert.False(DeleteCapturedValue(Root, deserialized, false));
        Assert.True(RestoreSingleValue(Root, deserialized, false, false).Ok);
        Assert.False(DeleteCapturedValue(Root + @"\Child", saved, false));
        Assert.Equal("old", child.GetValue(""));
        saved.Name = "Keep";
        Assert.False(DeleteCapturedValue(Root, saved, false));
        saved.Name = "";
        root.SetValue("", "new");
        Assert.False(DeleteCapturedValue(Root, saved, false));
        saved.StringValue = "new";
        Assert.False(DeleteCapturedValue(Root, saved, false));
        saved.StringValue = "old";
        Assert.Equal("new", root.GetValue(""));
        root.SetValue("", "old", RegistryValueKind.ExpandString);
        Assert.False(DeleteCapturedValue(Root, saved, false));
        Assert.Equal(RegistryValueKind.ExpandString, root.GetValueKind(""));
        root.SetValue("", "old", RegistryValueKind.String);
        Assert.True(DeleteCapturedValue(Root, saved, false));
        Assert.Null(root.GetValue(""));
        Assert.Equal("old", root.GetValue("Keep"));
        Assert.False(DeleteCapturedValue(Root, saved, false));
        Assert.True(WriteSingleValue(Root, saved, false));
        Assert.Equal("old", root.GetValue(""));
    }

    [Fact]
    public void SameGuidInSeparateViewsDoesNotCrossDeleteOrRestore()
    {
        var leaf = @"Software\Classes\CLSID\" + Guid.NewGuid().ToString("B");
        var path = @"HKEY_CURRENT_USER\" + leaf;
        using var cu32 = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry32);
        using var cu64 = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        try
        {
            using (var key32 = cu32.CreateSubKey(leaf)) key32.SetValue("Item", "32");
            using (var key64 = cu64.CreateSubKey(leaf)) key64.SetValue("Item", "64");
            Assert.True(BackupKey(path, FilePath, view: RegistryView.Registry32).Ok);
            var saved = CaptureSingleValue(path, "Item", RegistryView.Registry32)!;
            Assert.Equal("32", saved.StringValue);
            Assert.False(DeleteCapturedValue(path, saved, false));
            Assert.True(DeleteCapturedValue(path, saved, true));
            Assert.Equal("64", CaptureSingleValue(path, "Item", RegistryView.Registry64)!.StringValue);
            Assert.True(RestoreSingleValue(path, saved, true, true, RegistryView.Registry32).Ok);
            Assert.False(DeleteBackedUpKey(path, FilePath, true));
            Assert.True(DeleteBackedUpKey(path, FilePath, true, RegistryView.Registry32));
            Assert.False(KeyExists(path, RegistryView.Registry32));
            Assert.True(KeyExists(path, RegistryView.Registry64));
            Assert.False(RestoreBackup(FilePath, true, false).Ok);
            Assert.True(RestoreBackup(FilePath, true, true).Ok);
            Assert.Equal("32", CaptureSingleValue(path, "Item", RegistryView.Registry32)!.StringValue);
            Assert.Equal("64", CaptureSingleValue(path, "Item", RegistryView.Registry64)!.StringValue);
        }
        finally
        {
            try { cu32.DeleteSubKeyTree(leaf, false); }
            finally { cu64.DeleteSubKeyTree(leaf, false); }
        }
    }

    [Fact]
    public void InheritedDenyRejectsPreviewAndApplyWithoutPartialWrites()
    {
        Save(Snapshot());
        using var root = Registry.CurrentUser.CreateSubKey(SubKey);
        using var owner = Registry.CurrentUser.OpenSubKey(SubKey, RegistryKeyPermissionCheck.ReadWriteSubTree,
            RegistryRights.ReadPermissions | RegistryRights.ChangePermissions)!;
        using var identity = WindowsIdentity.GetCurrent();
        var denied = owner.GetAccessControl(AccessControlSections.Access);
        var deny = new RegistryAccessRule(identity.User!, RegistryRights.QueryValues | RegistryRights.SetValue,
            InheritanceFlags.ContainerInherit, PropagationFlags.InheritOnly, AccessControlType.Deny);
        denied.AddAccessRule(deny);
        try
        {
            owner.SetAccessControl(denied);
            var preview = RestoreBackup(FilePath, false, false);
            var result = RestoreBackup(FilePath, true, false);
            Assert.False(preview.Ok);
            Assert.Equal(preview.Error, result.Error);
            Assert.False(result.Ok);
            Assert.Equal(0, result.Restored);
            Assert.Null(root.GetValue("Item"));
            Assert.Empty(root.GetSubKeyNames());
        }
        finally
        {
            denied.RemoveAccessRuleSpecific(deny);
            owner.SetAccessControl(denied);
        }
    }

    [Fact]
    public void ChangeAfterPreviewInvalidatesExecution()
    {
        Save(Snapshot());
        Assert.True(RestoreBackup(FilePath, false, false).Ok);
        using var child = Registry.CurrentUser.CreateSubKey(SubKey + @"\Child");
        child.SetValue("Item", "new");
        var result = RestoreBackup(FilePath, true, false);
        Assert.False(result.Ok);
        Assert.Contains("冲突", result.Error);
        Assert.Equal("new", child.GetValue("Item"));
        using var root = Registry.CurrentUser.OpenSubKey(SubKey)!;
        Assert.Null(root.GetValue("Item"));
    }

    [Fact]
    public void RepeatedJsonPropertyRejected()
    {
        var json = Snapshot().ToJsonString().Replace("\"view\":", "\"view\":\"Registry32\",\"view\":");
        File.WriteAllText(FilePath, json);
        Assert.Null(ReadBackupFile(FilePath));
        Assert.False(RestoreBackup(FilePath, true, false).Ok);
        Assert.False(KeyExists(Root));
    }

    [Fact]
    public void DamagedSinglePayloadCannotCreateAKey()
    {
        RegValueSnapshot[] invalid =
        [
            Str("nul\0inside"),
            Str("text", "bad\0name"),
            new() { Kind = "MultiString", MultiStringValue = ["x\0y"] },
            new() { Kind = "MultiString", MultiStringValue = [null!] },
            new() { Kind = "DWord", NumericValue = 1ul + uint.MaxValue },
            new() { Kind = "Binary", Base64Value = "bad" },
            new() { Kind = "None", Base64Value = " " },
            new() { Kind = "String", StringValue = "text", Base64Value = "" },
            new() { Kind = "Unknown", Base64Value = "" }
        ];
        foreach (var snapshot in invalid)
        {
            Assert.False(IsValidValueSnapshot(snapshot));
            Assert.False(RestoreSingleValue(Root, snapshot, false, false).Ok);
            Assert.False(WriteSingleValue(Root, snapshot, false));
            Assert.False(KeyExists(Root));
        }
    }

    [Theory]
    [InlineData(1, new byte[] { 65, 0 })] // 缺少结尾 NUL
    [InlineData(4, new byte[] { 42 })]
    [InlineData(11, new byte[] { 42, 0, 0, 0 })]
    [InlineData(6, new byte[] { 1, 2 })] // 非标准快照类型
    public void InvalidNativeValueCannotBeBackedUpOrReplaced(int type, byte[] data)
    {
        using var root = Registry.CurrentUser.CreateSubKey(SubKey);
        // 缓冲区在指定长度后放非零哨兵，避免 Win32 将紧邻的零当作遗漏计数的终止符。
        Assert.Equal(0, RegSetValueExW(root.Handle, "Item", 0, type, [.. data, 1, 1], data.Length));
        Assert.Equal(0, RegQueryValueExW(root.Handle, "Item", 0, out var storedType, 0, out var size));
        Assert.Equal(type, storedType);
        Assert.Equal(data.Length, size);
        Assert.False(TryCaptureSingleValue(Root, "Item", out _, out _));
        Assert.False(BackupKey(Root, FilePath).Ok);
        Assert.Empty(Directory.GetFiles(_dir));
        Assert.False(WriteSingleValue(Root, Str("old"), false));
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegSetValueExW(SafeRegistryHandle key, string name, int reserved,
        int type, byte[] data, int size);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegQueryValueExW(SafeRegistryHandle key, string name, int reserved,
        out int type, nint data, out int size);
}

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

// Compiled in memory by pwsh. No project reference, rebuilt Core, or production test hooks.
public sealed class InterruptedProcess
{
    private const string Sandbox = "openuninstall-sandbox";
    private const string Key = "Settings", Value = "Counter";
    private const int Number = 0x12345678;
    private const long Counter = 0x123456789ABCDEF;
    private readonly int count;
    private readonly string id, root, source, trash, reg, package, helper;
    private readonly byte[] original, collision;
    private string batch;
    private string Manifest => Path.Combine(batch, "manifest.json");
    private string Saved => Path.Combine(batch, "1_payload.bin");
    private string Backup => Path.Combine(batch, "reg-2.regbak.json");
    private int ExitCode => 80 + count;

    private InterruptedProcess(string package, string helper, Guid guid, int count)
    {
        Require(count is >= 1 and <= 3, "Invalid checkpoint");
        this.package = package;
        this.helper = helper;
        this.count = count;
        id = guid.ToString("N");
        root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(helper), "..", "..", "out", "ou-crash-" + id));
        source = Path.Combine(root, Sandbox, "payload.bin");
        trash = Path.Combine(root, "trash");
        reg = @"HKEY_CURRENT_USER\Software\OpenUninstall\" + id;
        original = Encoding.UTF8.GetBytes("original-" + id);
        collision = Encoding.UTF8.GetBytes("conflict-" + id);
    }

    private static void Require(bool condition, string check)
    {
        if (!condition) throw new InvalidOperationException(check);
    }

    // Reject redirected ancestors, mapped/short paths and unexpected object types.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, int access, int share, nint security,
        int creation, int flags, nint template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, int size, int flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, nint security);

    private static void CheckPath(string path, bool directory)
    {
        Require(Regex.IsMatch(path, @"^[a-zA-Z]:\\") && Path.GetFullPath(path) == path &&
            new DriveInfo(Path.GetPathRoot(path)).DriveType == DriveType.Fixed, "Expected absolute fixed drive path");
        for (var part = path; part != null; part = Path.GetDirectoryName(part))
        {
            var attrs = File.GetAttributes(part);
            Require(!attrs.HasFlag(FileAttributes.ReparsePoint) &&
                attrs.HasFlag(FileAttributes.Directory) == (directory || part != path), "Link or wrong object type");
        }
        using var handle = CreateFileW(path, 0, 7, 0, 3, 0x02000000, 0); // OPEN_EXISTING, BACKUP_SEMANTICS
        var final = new StringBuilder(32768);
        Require(!handle.IsInvalid && GetFinalPathNameByHandleW(handle, final, final.Capacity, 0) > 0 &&
            final.ToString().Equals(@"\\?\" + path, StringComparison.OrdinalIgnoreCase), "Physical path mismatch");
    }

    private static void NewDirectory(string path)
    {
        CheckPath(Path.GetDirectoryName(path), true);
        if (!CreateDirectoryW(path, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        CheckPath(path, true);
    }

    private static void NewFile(string path, byte[] bytes)
    {
        CheckPath(Path.GetDirectoryName(path), true);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
        stream.Flush(true);
    }

    private static string Hash(string path)
    {
        CheckPath(path, false);
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void CheckFile(string path, byte[] expected)
    {
        if (expected != null)
        {
            Require(Hash(path) == Convert.ToHexString(SHA256.HashData(expected)), "File content mismatch");
            return;
        }
        CheckPath(Path.GetDirectoryName(path), true);
        try { File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        throw new InvalidOperationException("Expected missing file");
    }

    // Open one component at a time without traversing registry symbolic links.
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(SafeRegistryHandle parent, string name, int options,
        int access, out SafeRegistryHandle key);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegCreateKeyExW(SafeRegistryHandle parent, string name, int reserved, nint cls,
        int options, int access, nint security, out SafeRegistryHandle key, out int disposition);

    private static RegistryKey Open(RegistryKey parent, string name, bool create = false)
    {
        const int access = 0x2011f; // KEY_READ | KEY_WRITE | KEY_WOW64_64KEY
        int disposition = 0;
        var status = create
            ? RegCreateKeyExW(parent.Handle, name, 0, 0, 0, access, 0, out var handle, out disposition)
            : RegOpenKeyExW(parent.Handle, name, 8, access, out handle); // REG_OPTION_OPEN_LINK
        if (!create && status == 2) return null;
        if (status != 0) throw new Win32Exception(status);
        var key = RegistryKey.FromHandle(handle, RegistryView.Registry64);
        try
        {
            Require(!create || disposition == 1, "Refusing existing registry key");
            Require(!key.GetValueNames().Contains("SymbolicLinkValue", StringComparer.OrdinalIgnoreCase),
                "Refusing registry link");
            return key;
        }
        catch { key.Dispose(); throw; }
    }

    private void Seed(RegistryKey owner, bool conflict)
    {
        NewFile(source, conflict ? collision : original);
        if (count >= 2)
        {
            using var key = Open(owner, Key, true);
            key.SetValue("Number", conflict ? -1 : Number, RegistryValueKind.DWord);
            if (!conflict) key.SetValue("Bytes", original, RegistryValueKind.Binary);
        }
        if (count == 3)
        {
            Require(owner.GetValue(Value) == null, "Refusing existing registry value");
            owner.SetValue(Value, conflict ? -1L : Counter, RegistryValueKind.QWord);
        }
    }

    private void CheckTargets(RegistryKey owner, bool missing, bool conflict = false)
    {
        Require(owner.GetValue("Owner") as string == id, "Lost fixture ownership");
        CheckFile(source, missing ? null : conflict ? collision : original);
        using var key = Open(owner, Key);
        var expectKey = !missing && count >= 2;
        var expectValue = !missing && count == 3;
        Require((key != null) == expectKey && owner.SubKeyCount == (expectKey ? 1 : 0) &&
            owner.ValueCount == (expectValue ? 2 : 1), "Unexpected registry state");
        if (expectKey)
        {
            Require(key.SubKeyCount == 0 && key.ValueCount == (conflict ? 1 : 2) &&
                key.GetValueKind("Number") == RegistryValueKind.DWord &&
                (int)key.GetValue("Number") == (conflict ? -1 : Number), "DWORD mismatch");
            if (!conflict) Require(key.GetValueKind("Bytes") == RegistryValueKind.Binary &&
                original.SequenceEqual((byte[])key.GetValue("Bytes")), "Binary mismatch");
        }
        if (expectValue) Require(owner.GetValueKind(Value) == RegistryValueKind.QWord &&
            (long)owner.GetValue(Value) == (conflict ? -1L : Counter), "QWORD mismatch");
    }

    private Dictionary<string, string> Roots() => new()
    {
        ["TEMP"] = root, ["TMP"] = root, ["OU_TRASH_ROOT"] = trash,
        ["OU_DATA_ROOT"] = Path.Combine(root, "data"), ["OU_BACKUP_ROOT"] = Path.Combine(root, "backup"),
        ["OU_LOGS_ROOT"] = Path.Combine(root, "logs")
    };

    // The worker never receives arbitrary removal targets. Derive all names from the run GUID.
    public static void Interrupt(string package, string helper, Guid guid, int count)
    {
        var test = new InterruptedProcess(package, helper, guid, count);
        foreach (var pair in test.Roots())
        {
            Require(Environment.GetEnvironmentVariable(pair.Key) == pair.Value, "Unisolated worker");
            CheckPath(pair.Value, true);
        }
        using var current = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        using var software = Open(current, "Software");
        using var parent = Open(software, "OpenUninstall");
        using var owner = Open(parent, test.id);
        test.CheckTargets(owner, false);
        var path = Path.Combine(package, "OpenUninstall.Core.dll");
        CheckPath(path, false);
        var core = Assembly.LoadFrom(path);
        Require(core.Location.Equals(path, StringComparison.OrdinalIgnoreCase), "Wrong Core assembly");
        var type = core.GetType("OpenUninstall.Core.RecoveryJournal", true);
        var journal = Activator.CreateInstance(type, test.id);
        var args = new object[] { test.source, 1, false, false, false, null };
        Require((bool)type.GetMethod("Move").Invoke(journal, args) && (bool)args[4], "Move failed");
        if (count >= 2)
            Require((bool)type.GetMethod("RemoveKey").Invoke(journal,
                new object[] { test.reg + "\\" + Key, 2, test.id, false, null, null }), "RemoveKey failed");
        if (count == 3)
            Require((bool)type.GetMethod("RemoveValue").Invoke(journal,
                new object[] { test.reg, Value, false, null }), "RemoveValue failed");
        // No Finish, finally, custom checkpoint or simulated state edit.
        Environment.Exit(test.ExitCode);
    }

    private string FindBatch()
    {
        CheckPath(trash, true);
        var path = Directory.EnumerateFileSystemEntries(trash).SingleOrDefault();
        if (path == null) return null;
        CheckPath(path, true);
        Require(Regex.IsMatch(Path.GetFileName(path), @"\A\d{8}-\d{6}_" + id + @"_[0-9a-f]{32}\z"),
            "Unexpected batch");
        return path;
    }

    private void CheckJournal(string[] states)
    {
        Require(FindBatch() == batch, "Batch replaced");
        CheckPath(Manifest, false);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Manifest));
        var m = doc.RootElement;
        var items = m.GetProperty("items");
        Require(m.GetProperty("format").GetInt32() == 3 && !m.GetProperty("complete").GetBoolean() &&
            m.GetProperty("targetName").GetString() == id && m.GetProperty("trashDir").GetString() == batch &&
            items.GetArrayLength() == count, "Unexpected manifest header");
        var types = new[] { "file", "regKey", "regValue" };
        var destinations = new[] { source, reg + "\\" + Key, reg };
        var payloads = new[] { Saved, Backup, "" };
        for (int i = 0; i < count; i++)
        {
            var item = items[i];
            Require(item.GetProperty("kind").GetString() == types[i] &&
                item.GetProperty("originalPath").GetString() == destinations[i] &&
                item.GetProperty("savedPath").GetString() == payloads[i] &&
                item.GetProperty("state").GetString() == states[i] &&
                item.GetProperty("valueName").GetString() == (i == 2 ? Value : "") &&
                item.GetProperty("entryHash").GetString().Length == 64 &&
                item.GetProperty("payloadHash").GetString().Length == 64, "Unexpected journal entry");
        }
        CheckFile(Saved, states[0] == "restored" ? null : original);
        if (count >= 2)
        {
            CheckPath(Backup, false);
            using var backup = JsonDocument.Parse(File.ReadAllBytes(Backup));
            var b = backup.RootElement;
            var key = b.GetProperty("keys").EnumerateArray().Single();
            var values = key.GetProperty("values").EnumerateArray().ToDictionary(v => v.GetProperty("name").GetString());
            Require(b.GetProperty("rootKey").GetString() == destinations[1] && b.GetProperty("view").GetString() == "Registry64" &&
                b.GetProperty("contentHash").GetString() == items[1].GetProperty("payloadHash").GetString() &&
                key.GetProperty("relativePath").GetString() == "" && values.Count == 2 &&
                values["Number"].GetProperty("kind").GetString() == "DWord" &&
                values["Number"].GetProperty("numericValue").GetInt32() == Number &&
                values["Bytes"].GetProperty("kind").GetString() == "Binary" &&
                original.SequenceEqual(values["Bytes"].GetProperty("base64Value").GetBytesFromBase64()), "Bad key backup");
        }
        if (count == 3)
        {
            var value = items[2].GetProperty("savedRegValue");
            Require(value.GetProperty("name").GetString() == Value && value.GetProperty("kind").GetString() == "QWord" &&
                value.GetProperty("numericValue").GetInt64() == Counter, "Bad value snapshot");
        }
    }

    private string Launch(string exe, int expectedExit, params string[] args)
    {
        CheckPath(exe, false);
        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        foreach (var pair in Roots())
        {
            CheckPath(pair.Value, true);
            start.Environment[pair.Key] = pair.Value;
        }
        if (expectedExit == ExitCode)
        {
            start.Environment["OU_FIXTURE_HELPER"] = helper;
            start.Environment["OU_FIXTURE_PACKAGE"] = package;
            start.Environment["OU_FIXTURE_GUID"] = id;
            start.Environment["OU_FIXTURE_COUNT"] = count.ToString();
        }
        using var process = Process.Start(start);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.WaitForExit(); // Never kill a process or clean up a live worker's files.
        if (process.ExitCode != expectedExit)
        {
            Console.Error.WriteLine(error.GetAwaiter().GetResult());
            throw new InvalidOperationException($"Expected exit {expectedExit}, got {process.ExitCode}");
        }
        Require(string.IsNullOrWhiteSpace(error.GetAwaiter().GetResult()), "Unexpected child diagnostics");
        return output.GetAwaiter().GetResult();
    }

    private readonly List<object> attempts = new();
    private void Restore(RegistryKey owner, string[] before, bool apply, int restored, int failed = 0)
    {
        CheckJournal(before);
        var repeat = before[0] == "restored";
        var conflict = failed != 0;
        CheckTargets(owner, !repeat && !conflict, conflict);
        var manifestHash = Hash(Manifest);
        var backupHash = count >= 2 ? Hash(Backup) : null;
        var args = new List<string> { "restore", "--in", Manifest, "--json" };
        if (apply) args.AddRange(new[] { "--apply", "--allow-real" });
        int code = conflict ? 1 : 0;
        var output = Launch(Path.Combine(package, "oucli.exe"), code, args.ToArray());
        using var result = JsonDocument.Parse(output);
        var r = result.RootElement;
        Require(!r.GetProperty("busy").GetBoolean() && r.GetProperty("ok").GetBoolean() == !conflict &&
            r.GetProperty("dryRun").GetBoolean() == !apply && r.GetProperty("restored").GetInt32() == restored &&
            r.GetProperty("failed").GetInt32() == failed, "Unexpected CLI result");
        if (conflict)
            Require(r.GetProperty("details").EnumerateArray().Count(d => d.GetString().Contains("冲突")) == count,
                "Expected an explicit conflict for each item");
        if (!apply || repeat) Require(Hash(Manifest) == manifestHash, "Dry run or repeat changed manifest");
        if (count >= 2) Require(Hash(Backup) == backupHash, "Key backup changed");
        var after = !apply ? before : conflict ? new[] { "saved", "restoring", "restoring" }
            : Enumerable.Repeat("restored", count).ToArray();
        CheckJournal(after);
        CheckTargets(owner, !apply && !repeat && !conflict, conflict);
        attempts.Add(new { apply, exitCode = code, restored, failed });
    }

    private object Exercise(RegistryKey owner, string shell)
    {
        owner.SetValue("Owner", id, RegistryValueKind.String);
        Seed(owner, false);
        CheckTargets(owner, false);
        Launch(shell, ExitCode, "-NoLogo", "-NoProfile", "-NonInteractive", "-Command",
            "$ErrorActionPreference='Stop'; Add-Type -LiteralPath $env:OU_FIXTURE_HELPER; " +
            "[InterruptedProcess]::Interrupt($env:OU_FIXTURE_PACKAGE,$env:OU_FIXTURE_HELPER," +
            "[guid]$env:OU_FIXTURE_GUID,[int]$env:OU_FIXTURE_COUNT)");
        batch = FindBatch() ?? throw new InvalidOperationException("Missing interrupted batch");
        var saved = Enumerable.Repeat("saved", count).ToArray();
        Restore(owner, saved, false, count);
        var pending = saved;
        if (count == 3)
        {
            Seed(owner, true);
            Restore(owner, saved, false, 0, count);
            Restore(owner, saved, true, 0, count);
            // Only remove our exact sentinels after checking all three conflicts.
            CheckTargets(owner, false, true);
            File.Delete(source);
            owner.DeleteSubKey(Key);
            owner.DeleteValue(Value);
            pending = new[] { "saved", "restoring", "restoring" };
            Restore(owner, pending, false, count);
        }
        Restore(owner, pending, true, count);
        Restore(owner, Enumerable.Repeat("restored", count).ToArray(), true, 0);
        return new
        {
            interruptedAfter = new[] { "Move", "RemoveKey", "RemoveValue" }[count - 1],
            workerExitCode = ExitCode, complete = false, savedCount = count,
            sha256 = Hash(source), registryKinds = new[] { "DWord", "Binary", "QWord" }.Take(count == 1 ? 0 : count),
            attempts
        };
    }

    private void CleanRegistry(RegistryKey owner)
    {
        Require(owner.GetValue("Owner") as string == id &&
            owner.GetValueNames().All(n => n == "Owner" || (count == 3 && n == Value)) &&
            owner.GetSubKeyNames().All(n => count >= 2 && n == Key), "Unexpected registry objects, leaving fixture");
        if (owner.SubKeyCount > 0)
        {
            using (var key = Open(owner, Key))
            {
                Require(key.SubKeyCount == 0 && key.GetValueNames().All(n => n == "Number" || n == "Bytes") &&
                    key.GetValue("Number") is int number && (number == Number || number == -1) &&
                    (key.GetValue("Bytes") == null || original.SequenceEqual((byte[])key.GetValue("Bytes"))),
                    "Unexpected key contents, leaving fixture");
            }
            owner.DeleteSubKey(Key);
        }
    }

    private void CleanFiles()
    {
        CheckPath(root, true);
        // Never use a path taken from a manifest or recursively remove unknown objects.
        if (Directory.Exists(trash) && FindBatch() is string ownedBatch)
        {
            foreach (var leaf in new[] { "manifest.json", "1_payload.bin", "reg-2.regbak.json" })
                DeleteFile(Path.Combine(ownedBatch, leaf));
            Directory.Delete(ownedBatch);
        }
        DeleteFile(source);
        DeleteFile(Path.Combine(root, "logs", "audit.jsonl"));
        foreach (var leaf in new[] { Sandbox, "data", "trash", "logs", "backup" })
        {
            var path = Path.Combine(root, leaf);
            if (!Directory.Exists(path)) continue;
            CheckPath(path, true);
            Directory.Delete(path);
        }
        Directory.Delete(root);
        Require(!Directory.Exists(root), "Fixture directory still exists");

        void DeleteFile(string path)
        {
            if (!File.Exists(path)) return;
            CheckPath(path, false);
            if (path.EndsWith("payload.bin", StringComparison.Ordinal))
            {
                var bytes = File.ReadAllBytes(path);
                Require(bytes.SequenceEqual(original) || bytes.SequenceEqual(collision), "Foreign file, leaving fixture");
            }
            File.Delete(path);
        }
    }

    private object RunCase(RegistryKey parent, string shell)
    {
        NewDirectory(root);
        try
        {
            foreach (var leaf in new[] { Sandbox, "data", "trash", "logs", "backup" })
                NewDirectory(Path.Combine(root, leaf));
            var owner = Open(parent, id, true);
            try { return Exercise(owner, shell); }
            finally
            {
                using (owner) { CleanRegistry(owner); }
                parent.DeleteSubKey(id);
                using var remaining = Open(parent, id);
                Require(remaining == null, "Fixture key still exists");
            }
        }
        finally { CleanFiles(); }
    }

    public static string Run(string package, string helper, string shell)
    {
        CheckPath(helper, false);
        CheckPath(shell, false);
        CheckPath(package, true);
        var files = new[] { "OpenUninstall.Core.dll", "oucli.exe", "oucli.dll", "oucli.deps.json", "oucli.runtimeconfig.json" };
        var hashes = files.ToDictionary(f => f, f => Hash(Path.Combine(package, f)));
        var results = new List<object>();
        using var current = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        using var software = Open(current, "Software");
        var parent = Open(software, "OpenUninstall");
        var created = parent == null;
        parent ??= Open(software, "OpenUninstall", true);
        try
        {
            for (var i = 1; i <= 3; i++)
                results.Add(new InterruptedProcess(package, helper, Guid.NewGuid(), i).RunCase(parent, shell));
        }
        finally
        {
            bool empty = created && parent.SubKeyCount == 0 && parent.ValueCount == 0;
            parent.Dispose();
            if (empty) software.DeleteSubKey("OpenUninstall");
        }
        Require(files.All(f => hashes[f] == Hash(Path.Combine(package, f))), "Package changed during test");
        return JsonSerializer.Serialize(new
        {
            ok = true, utc = DateTime.UtcNow, packageSha256 = hashes, cases = results, cleanupVerified = true
        }, new JsonSerializerOptions { WriteIndented = true });
    }
}

using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace OpenUninstall.Core;

public static partial class RollbackTrashService
{
    // Deliberately omit MOVEFILE_COPY_ALLOWED and MOVEFILE_REPLACE_EXISTING.
    // In particular, File.Move may perform a cross-volume copy implicitly.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileExW(string source, string destination, int flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr attributes,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, ref int info, uint size);

    private static string Extended(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : @"\\?\" + path;
    private static bool Rename(string from, string to) => MoveFileExW(Extended(from), Extended(to), 8);

    internal static bool Transfer(string source, string destination, bool directory, out string published,
        Action<string, string>? afterStaging = null, string? expectedFingerprint = null)
    {
        published = "";
        if (Path.Exists(destination) || SafetyGate.IsReparsePoint(source) ||
            SafetyGate.IsReparsePoint(destination)) return false;
        // Preparing or checkpointing the manifest is real I/O. Recheck after that
        // delay as well as checking the published payload in the journal.
        try
        {
            if (expectedFingerprint != null && Fingerprint.Tree(source, directory) != expectedFingerprint)
                return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        if (Rename(source, destination))
        {
            published = destination;
            return true;
        }
        // Access denied / locked on the same volume must never fall back to deletion.
        if (Marshal.GetLastWin32Error() != 17) return false; // ERROR_NOT_SAME_DEVICE

        return TransferByCopy(source, destination, directory, out published, afterStaging, expectedFingerprint);
    }

    internal static bool TransferByCopy(string source, string destination, bool directory, out string published,
        Action<string, string>? afterStaging = null, string? expectedFingerprint = null)
    {
        published = "";
        if (Path.Exists(destination) || SafetyGate.IsReparsePoint(source) || SafetyGate.IsReparsePoint(destination))
            return false;
        var staging = Path.Combine(Path.GetDirectoryName(destination)!, $".ou-transfer-{Guid.NewGuid():N}");
        if (Path.Exists(staging)) return false;
        var entries = new List<TransferEntry>();
        try
        {
            expectedFingerprint ??= Fingerprint.Tree(source, directory);
            StageTree(source, staging, directory, entries);
            afterStaging?.Invoke(source, staging);

            using var originals = new PendingHandles();
            using var payload = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using (var staged = new PendingHandles())
            {
                foreach (var entry in entries)
                {
                    // A reader sharing DELETE can still keep a delete-pending
                    // child alive. Exclude readers too, even for empty folders.
                    entry.Original = originals.Open(entry.Source, entry.Directory, DeleteAccess, FileShare.None);
                    entry.Verify(entry.Source, entry.Original, entry.SourceId);
                    var copy = staged.Open(entry.Staging, entry.Directory);
                    entry.Verify(entry.Staging, copy, entry.CopyId);
                    // StageTree and Fingerprint.Tree both visit a stack of ordinally sorted children.
                    Fingerprint.AppendNode(payload, entry.Relative, entry.Directory);
                    if (!entry.Directory)
                    {
                        var input = originals.Read(entry.Original);
                        var output = staged.Read(copy);
                        entry.Digest = SHA256.HashData(input);
                        if (input.Length != output.Length || !entry.Digest.AsSpan().SequenceEqual(SHA256.HashData(output)))
                            return false;
                        Fingerprint.AppendData(payload, input.Length, entry.Digest);
                    }
                    // TransferMetadata rejects every named stream on cross-volume moves.
                    payload.AppendData(BitConverter.GetBytes(0));
                }
                if (Convert.ToHexString(payload.GetHashAndReset()) != expectedFingerprint) return false;
                // Hashing a large tree can take time. A default-stream handle
                // does not prevent creation of alternate streams or new children.
                foreach (var entry in entries)
                    entry.Verify(entry.Source, entry.Original, entry.SourceId);
            }

            // NTFS can reject a parent rename while children are open. Pin and
            // recheck the published objects, including empty directories.
            if (!Rename(staging, destination)) return false;
            published = destination;
            using var copies = new PendingHandles();
            foreach (var entry in entries)
            {
                var path = entry.Relative.Length == 0 ? destination : Path.Combine(destination, entry.Relative);
                var copy = copies.Open(path, entry.Directory, directory ? 0 : WriteAttributes);
                entry.Verify(path, copy, entry.CopyId, renamedFile: !directory);
                if (!entry.Directory && !entry.Digest.AsSpan().SequenceEqual(SHA256.HashData(copies.Read(copy))))
                    return false;
            }

            foreach (var entry in entries)
                entry.Verify(entry.Source, entry.Original, entry.SourceId);

            return DeleteOriginals(entries) && !Path.Exists(source);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
        finally
        {
            if (published.Length == 0) CleanupStaging(entries);
        }
    }

    private static void StageTree(string source, string staging, bool directory, List<TransferEntry> entries)
    {
        using var parents = new PendingHandles();
        var directories = new List<(SafeFileHandle Handle, TransferMetadata Metadata)>();
        var pending = new Stack<(string Source, string Staging, string Relative, bool Directory)>();
        pending.Push((source, staging, "", directory));
        while (pending.TryPop(out var item))
        {
            using var files = new PendingHandles();
            var guard = item.Directory ? parents : files;
            var original = guard.Open(item.Source, item.Directory);
            var metadata = TransferMetadata.Read(item.Source, original, item.Directory, out var sourceId);
            SafeFileHandle copy;
            if (item.Directory)
            {
                // Directory.CreateDirectory also succeeds for an existing name.
                if (!CreateDirectoryW(Extended(item.Staging), IntPtr.Zero))
                    throw new IOException("无法新建跨卷暂存目录");
                copy = parents.Open(item.Staging, true, WriteAttributes);
                directories.Add((copy, metadata));
            }
            else
            {
                copy = files.Create(item.Staging);
            }

            var entry = new TransferEntry(item.Source, item.Staging, item.Relative, item.Directory,
                metadata, sourceId, TransferId.Read(copy, item.Directory));
            entries.Add(entry);
            if (!item.Directory)
            {
                var output = files.Own(new FileStream(copy, FileAccess.Write));
                files.Read(original).CopyTo(output);
                output.Flush(flushToDisk: true);
                metadata.Apply(copy);
                continue;
            }

            entry.Children = ChildNames(original);
            foreach (var name in entry.Children)
            {
                var path = Path.Combine(item.Source, name);
                pending.Push((path, Path.Combine(item.Staging, name), Path.Combine(item.Relative, name),
                    File.GetAttributes(path).HasFlag(FileAttributes.Directory)));
            }
        }

        // Creating a child changes the last write time of its parent.
        for (var i = directories.Count - 1; i >= 0; --i)
            directories[i].Metadata.Apply(directories[i].Handle);
    }

    private static bool DeleteOriginals(List<TransferEntry> entries)
    {
        var marked = new List<SafeFileHandle>();
        foreach (var entry in entries)
        {
            if (entry.Directory) continue;
            if (!SetDeletePending(entry.Original, true))
            {
                // Keep all handles open until the last file accepts deletion.
                foreach (var handle in marked) SetDeletePending(handle, false);
                return false;
            }
            marked.Add(entry.Original);
        }
        foreach (var handle in marked) handle.Dispose();

        // FileDispositionInfo on a directory only succeeds if it is empty.
        // Close children before parents. Never walk the source again to delete.
        for (var i = entries.Count - 1; i >= 0; --i)
        {
            var entry = entries[i];
            if (!entry.Directory) continue;
            if (!SetDeletePending(entry.Original, true)) return false;
            entry.Original.Dispose();
        }
        return true;
    }

    private static void CleanupStaging(List<TransferEntry> entries)
    {
        for (var i = entries.Count - 1; i >= 0; --i)
        {
            var entry = entries[i];
            try
            {
                using var handle = OpenTransferHandle(entry.Staging, entry.Directory, DeleteAccess | WriteAttributes);
                if (TransferId.Read(handle, entry.Directory) != entry.CopyId) continue;
                if (File.GetAttributes(handle).HasFlag(FileAttributes.ReadOnly))
                    File.SetAttributes(handle, FileAttributes.Normal);
                if (!SetDeletePending(handle, true)) throw new IOException("暂存对象未清理，可能仍在使用或目录非空");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AuditLogService.WriteCrash("Transfer.StageCleanup", ex);
            }
        }
    }

    private sealed class PendingHandles : IDisposable
    {
        private readonly List<IDisposable> _owned = new();

        public T Own<T>(T item) where T : IDisposable
        {
            _owned.Add(item);
            return item;
        }

        public SafeFileHandle Open(string path, bool directory, uint access = 0, FileShare share = FileShare.Read) =>
            Own(OpenTransferHandle(path, directory, access, share));

        public SafeFileHandle Create(string path) =>
            Own(File.OpenHandle(Extended(path), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None));

        public FileStream Read(SafeFileHandle file) => Own(new FileStream(file, FileAccess.Read));

        public void Dispose()
        {
            for (var i = _owned.Count - 1; i >= 0; --i) _owned[i].Dispose();
        }
    }
}

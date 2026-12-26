using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OpenUninstall.Core;

/// <summary>Checks accidental corruption and stale data. A digest is not proof of origin.</summary>
internal static class Fingerprint
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static string Json<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    public static string RegistryBackup(RegBackupService.RegBackupFile doc) =>
        Json(new { doc.Format, doc.Tool, doc.Created, doc.TargetName, doc.RootKey, doc.View, doc.Keys });

    public static string Entry(RollbackTrashService.ManifestEntry item) =>
        Json(new { item.Kind, item.OriginalPath, item.SavedPath, item.ValueName, item.SavedRegValue, item.PayloadHash });

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StreamData
    {
        public long Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)] public string Name;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint FindFirstStreamW(string path, int level, out StreamData data, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool FindNextStreamW(nint search, out StreamData data);
    [DllImport("kernel32.dll")]
    private static extern bool FindClose(nint search);

    internal static IReadOnlyList<string> NamedStreams(string path)
    {
        var name = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : @"\\?\" + Path.GetFullPath(path);
        var search = FindFirstStreamW(name, 0, out var data, 0);
        if (search == -1)
        {
            var code = Marshal.GetLastWin32Error();
            if (code == 38) return Array.Empty<string>(); // ERROR_HANDLE_EOF for a normal directory.
            throw new IOException("无法核对数据流", new Win32Exception(code));
        }
        var streams = new List<string>();
        try
        {
            do
            {
                if (data.Name != "::$DATA")
                {
                    if (string.IsNullOrEmpty(data.Name) || !data.Name.StartsWith(':') ||
                        !data.Name.EndsWith(":$DATA", StringComparison.Ordinal) || data.Name.IndexOfAny(['\\', '/']) >= 0)
                        throw new IOException("无法识别文件数据流");
                    streams.Add(data.Name);
                }
            } while (FindNextStreamW(search, out data));
            var code = Marshal.GetLastWin32Error();
            if (code != 38) throw new IOException("数据流枚举未完成", new Win32Exception(code));
        }
        finally { FindClose(search); }
        streams.Sort(StringComparer.Ordinal);
        return streams;
    }

    // Keep the on-disk format identical for traversal and locked cross-volume reads.
    internal static void AppendName(IncrementalHash hash, string value)
    {
        var bytes = StrictUtf8.GetBytes(value);
        hash.AppendData(BitConverter.GetBytes(bytes.Length));
        hash.AppendData(bytes);
    }

    internal static void AppendNode(IncrementalHash hash, string relative, bool directory)
    {
        AppendName(hash, relative);
        AppendName(hash, directory ? "dir" : "file");
    }

    internal static void AppendData(IncrementalHash hash, long length, byte[] digest)
    {
        hash.AppendData(BitConverter.GetBytes(length));
        hash.AppendData(digest);
    }

    // Hash a stable, length-delimited sequence of relative names, object types,
    // empty directories, ordinary data and named streams. The outer name changes
    // on a move and must not participate. No reparse point is followed.
    internal static string Tree(string path, bool directory)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var stack = new Stack<(string Path, string Relative, bool Directory)>();
        stack.Push((path, "", directory));
        var count = 0;
        while (stack.TryPop(out var current))
        {
            if (++count > 100001) throw new IOException("超出完整性检查上限");
            var attrs = File.GetAttributes(current.Path);
            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0 ||
                attrs.HasFlag(FileAttributes.Directory) != current.Directory)
                throw new IOException("检测到重解析点、离线对象或文件类型变化");
            AppendNode(hash, current.Relative, current.Directory);
            if (!current.Directory) HashFile(current.Path);
            var streams = NamedStreams(current.Path);
            hash.AppendData(BitConverter.GetBytes(streams.Count));
            foreach (var stream in streams)
            {
                AppendName(hash, stream);
                HashFile(current.Path + stream);
            }
            if (!current.Directory) continue;
            var entries = Directory.GetFileSystemEntries(current.Path);
            if (entries.Length + count + stack.Count > 100001) throw new IOException("超出完整性检查上限");
            Array.Sort(entries, StringComparer.Ordinal);
            foreach (var item in entries)
                stack.Push((item, Path.GetRelativePath(path, item), File.GetAttributes(item).HasFlag(FileAttributes.Directory)));
        }
        return Convert.ToHexString(hash.GetHashAndReset());

        void HashFile(string file)
        {
            using var data = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read,
                128 * 1024, FileOptions.SequentialScan);
            AppendData(hash, data.Length, SHA256.HashData(data));
        }
    }
}

using Microsoft.Win32.SafeHandles;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace OpenUninstall.Core;

/// <summary>Bind a preview to the actual file. The dispatch check always reads the bytes again.</summary>
internal static class ExecutableObservation
{
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        public long Created, Accessed, Written, Changed;
        public FileAttributes Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong Volume, Low, High;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    private static extern bool ReadBasic(SafeFileHandle file, int infoClass, out BasicInfo info, int size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    private static extern bool ReadId(SafeFileHandle file, int infoClass, out FileIdInfo info, int size);

    private readonly record struct Version(ulong Volume, ulong Low, ulong High, long Created, long Written, long Changed, long Length);
    private static readonly ConcurrentDictionary<Version, string> Digests = new();

    private static Version Inspect(FileStream file)
    {
        if (!ReadBasic(file.SafeFileHandle, 0 /* FileBasicInfo */, out var basic, Marshal.SizeOf<BasicInfo>()) ||
            !ReadId(file.SafeFileHandle, 18 /* FileIdInfo */, out var id, Marshal.SizeOf<FileIdInfo>()))
            throw new IOException("无法核实卸载程序的文件身份", new Win32Exception(Marshal.GetLastWin32Error()));
        if ((basic.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Directory)) != 0 ||
            (id.Low == 0 && id.High == 0) || file.Length == 0)
            throw new IOException("卸载程序文件不可用");
        return new Version(id.Volume, id.Low, id.High, basic.Created, basic.Written, basic.Changed, file.Length);
    }

    private static FileStream Open(string path)
    {
        if (!SafetyGate.IsLocalExecutablePath(path))
            throw new IOException("卸载程序必须是可核实的本地文件");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
    }

    private static string GetObservation(FileStream file, bool fresh)
    {
        var before = Inspect(file);
        if (fresh || !Digests.TryGetValue(before, out var digest))
        {
            digest = Convert.ToHexString(SHA256.HashData(file));
            if (before != Inspect(file)) throw new IOException("卸载程序正在变化");
            if (Digests.Count >= 8192) Digests.Clear();
            Digests[before] = digest;
        }
        return Fingerprint.Json(new { before, digest });
    }

    public static string Preview(string path)
    {
        using var file = Open(path);
        return GetObservation(file, false);
    }

    // Deny concurrent writes/replacements until CreateProcess has acquired the image.
    // Release before resuming the launcher so self-deleting uninstallers can finish.
    public static FileStream Acquire(string path, string expected)
    {
        var file = Open(path);
        try
        {
            if (GetObservation(file, true) != expected)
                throw new IOException("卸载程序文件已经改变，请重新扫描确认");
            return file;
        }
        catch { file.Dispose(); throw; }
    }
}

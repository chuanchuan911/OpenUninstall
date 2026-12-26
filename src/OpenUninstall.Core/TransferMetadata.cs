using Microsoft.Win32.SafeHandles;
using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.AccessControl;
using System.Security.Principal;

namespace OpenUninstall.Core;

public static partial class RollbackTrashService
{
    private const uint DeleteAccess = 0x00010000;
    private const uint WriteAttributes = 0x00000100;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, IntPtr security);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInformation info);

    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInformation
    {
        public FileAttributes Attributes;
        public FILETIME Creation, Access, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    private static SafeFileHandle OpenTransferHandle(string path, bool directory, uint access, FileShare share = FileShare.Read)
    {
        const uint read = 0x80000000, openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
        var flags = openReparsePoint | (directory ? backupSemantics : 0);
        var handle = CreateFileW(Extended(path), read | access, (uint)share, IntPtr.Zero,
            (uint)FileMode.Open, flags, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw new IOException("无法锁定跨卷搬迁对象", new Win32Exception(error));
    }

    private static bool SetDeletePending(SafeFileHandle handle, bool delete)
    {
        var disposition = delete ? 1 : 0;
        return SetFileInformationByHandle(handle, 4 /* FileDispositionInfo */, ref disposition, sizeof(int));
    }

    private readonly record struct TransferId(uint Volume, uint High, uint Low)
    {
        public static TransferId Read(SafeFileHandle handle, bool directory)
        {
            if (!GetFileInformationByHandle(handle, out var info) ||
                info.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                info.Attributes.HasFlag(FileAttributes.Directory) != directory ||
                info.Links != 1 || (info.IndexHigh == 0 && info.IndexLow == 0))
                throw new IOException("无法确认跨卷对象身份、类型或唯一链接");
            return new(info.Volume, info.IndexHigh, info.IndexLow);
        }
    }

    private readonly record struct TransferMetadata(FileAttributes Attributes, DateTime Created, DateTime Written)
    {
        private const FileAttributes Supported = FileAttributes.Directory | FileAttributes.Normal |
            FileAttributes.Archive | FileAttributes.Hidden | FileAttributes.System | FileAttributes.NotContentIndexed;

        public static TransferMetadata Read(string path, SafeFileHandle handle, bool directory, out TransferId id)
        {
            id = TransferId.Read(handle, directory);
            var attributes = File.GetAttributes(handle);
            if ((attributes & ~Supported) != 0 || Fingerprint.NamedStreams(path).Count != 0)
                throw new IOException("无法无损跨卷移动带特殊属性或命名数据流的对象");
            // A newly created copy inherits its destination's ACL. Never silently
            // drop an object's explicit rules or protected DACL.
            FileSystemSecurity acl = directory
                ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access)
                : new FileInfo(path).GetAccessControl(AccessControlSections.Access);
            if (acl.AreAccessRulesProtected || acl.GetAccessRules(true, false, typeof(SecurityIdentifier)).Count != 0)
                throw new IOException("无法无损跨卷移动自定义访问控制的对象");
            return new(attributes, File.GetCreationTimeUtc(handle), File.GetLastWriteTimeUtc(handle));
        }

        public void Apply(SafeFileHandle handle)
        {
            var writable = Attributes & ~FileAttributes.Directory;
            File.SetAttributes(handle, writable == 0 ? FileAttributes.Normal : writable);
            File.SetCreationTimeUtc(handle, Created);
            File.SetLastWriteTimeUtc(handle, Written);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        [Out] byte[] buffer, int size);

    // Directory.EnumerateFileSystemEntries would reopen an exclusively held
    // directory. Enumerate the pinned object, restarting for every recheck.
    private static string[] ChildNames(SafeFileHandle directory)
    {
        const int fileFullDirectoryInfo = 14, fileFullDirectoryRestartInfo = 15;
        const int nameLengthOffset = 60, nameOffset = 68; // FILE_FULL_DIR_INFO, WinBase.h
        var buffer = ArrayPool<byte>.Shared.Rent(16384);
        var names = new List<string>();
        try
        {
            var mode = fileFullDirectoryRestartInfo;
            while (GetFileInformationByHandleEx(directory, mode, buffer, buffer.Length))
            {
                mode = fileFullDirectoryInfo;
                var data = buffer.AsSpan();
                while (true)
                {
                    if (data.Length < nameOffset) throw new IOException("目录项记录不完整");
                    var next = BitConverter.ToInt32(data);
                    var length = BitConverter.ToInt32(data[nameLengthOffset..]);
                    if (length <= 0 || (length & 1) != 0 || length > data.Length - nameOffset ||
                        (next != 0 && (next < nameOffset + length || next >= data.Length)))
                        throw new IOException("目录项记录无效");
                    var name = new string(MemoryMarshal.Cast<byte, char>(data.Slice(nameOffset, length)));
                    if (name is not ("." or ".."))
                    {
                        if (name.IndexOfAny(['\\', '/', ':', '\0']) >= 0 || name.EndsWith('.') || name.EndsWith(' '))
                            throw new IOException("无法安全复制特殊目录项名称");
                        names.Add(name);
                    }
                    if (next == 0) break;
                    data = data[next..];
                }
            }
            var error = Marshal.GetLastWin32Error();
            if (error != 18 /* ERROR_NO_MORE_FILES */)
                throw new IOException("无法完整枚举目录", new Win32Exception(error));
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        names.Sort(StringComparer.Ordinal);
        return names.ToArray();
    }

    private sealed record TransferEntry(string Source, string Staging, string Relative, bool Directory,
        TransferMetadata Metadata, TransferId SourceId, TransferId CopyId)
    {
        public string[] Children { get; set; } = [];
        public SafeFileHandle Original { get; set; } = null!;
        public byte[] Digest { get; set; } = [];

        public void Verify(string path, SafeFileHandle handle, TransferId expected, bool renamedFile = false)
        {
            var actual = TransferMetadata.Read(path, handle, Directory, out var id);
            // NTFS may set Archive when renaming a file. Normal is reported
            // only when no other flag is set. Repair this one change by handle.
            if (renamedFile && id == CopyId && !Metadata.Attributes.HasFlag(FileAttributes.Archive) &&
                actual == (Metadata with { Attributes = (Metadata.Attributes & ~FileAttributes.Normal) | FileAttributes.Archive }))
            {
                File.SetAttributes(handle, Metadata.Attributes);
                actual = TransferMetadata.Read(path, handle, Directory, out id);
            }
            if (actual != Metadata || id != expected ||
                (Directory && !Children.SequenceEqual(ChildNames(handle), StringComparer.Ordinal)))
                throw new IOException("跨卷对象身份、属性、时间或目录成员变化");
        }
    }
}

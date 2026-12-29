using Microsoft.Win32.SafeHandles;
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace ThwargLauncher
{
    // A replacement can inherit the old file's creation time on NTFS. Capture
    // the file identity at preview time without reading potentially large logs.
    internal sealed class LogFileSnapshot
    {
        internal readonly string Path;
        private readonly FileInformation _original;
        private readonly long _changeTime;
        internal long Length => _original.Length;

        private LogFileSnapshot(string path, FileInformation original, long changeTime)
        {
            Path = path;
            _original = original;
            _changeTime = changeTime;
        }

        internal static LogFileSnapshot Capture(string path, DateTime cutoffUtc)
        {
            using (var handle = Open(path, ReadAttributes, FileShare.ReadWrite | FileShare.Delete))
            {
                FileInformation info;
                BasicInformation basic;
                if (!TryRead(handle, out info, out basic) || info.LastWriteTime >= cutoffUtc.ToFileTimeUtc()) return null;
                return new LogFileSnapshot(path, info, basic.ChangeTime);
            }
        }

        internal bool TryDelete()
        {
            // Deny writes and renames while checking. Mark this exact handle
            // for deletion on close, never reopen the name for deletion.
            using (var handle = Open(Path, GenericRead | DeleteAccess, FileShare.None))
            {
                FileInformation info;
                BasicInformation basic;
                if (!TryRead(handle, out info, out basic) || basic.ChangeTime != _changeTime ||
                    info.VolumeSerial != _original.VolumeSerial || info.FileIndex != _original.FileIndex ||
                    info.CreationTime != _original.CreationTime || info.LastWriteTime != _original.LastWriteTime ||
                    info.Length != Length) return false;

                byte delete = 1;
                return SetFileInformationByHandle(handle, FileDispositionInfo, ref delete, sizeof(byte));
            }
        }

        private static bool TryRead(SafeFileHandle handle, out FileInformation info, out BasicInformation basic)
        {
            info = default(FileInformation);
            basic = default(BasicInformation);
            const FileAttributes excluded = FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.ReadOnly;
            return !handle.IsInvalid && GetFileInformationByHandle(handle, out info) &&
                info.FileIndex != 0 && info.Links == 1 && (info.Attributes & excluded) == 0 &&
                GetFileInformationByHandleEx(handle, FileBasicInfo, out basic, Marshal.SizeOf<BasicInformation>());
        }

        private const uint ReadAttributes = 0x80, GenericRead = 0x80000000, DeleteAccess = 0x10000, OpenReparsePoint = 0x00200000;
        private const int FileBasicInfo = 0, FileDispositionInfo = 4;

        private static SafeFileHandle Open(string path, uint access, FileShare share)
        {
            return CreateFile(path, access, share, IntPtr.Zero, FileMode.Open, OpenReparsePoint, IntPtr.Zero);
        }

        // BY_HANDLE_FILE_INFORMATION uses 4-byte alignment for its FILETIMEs.
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct FileInformation
        {
            public FileAttributes Attributes;
            public long CreationTime, LastAccessTime, LastWriteTime;
            public uint VolumeSerial, SizeHigh, SizeLow, Links;
            public ulong FileIndex; // Opaque pair of DWORDs, compared only for equality.
            public long Length => ((long)SizeHigh << 32) | SizeLow;
        }

        // ChangeTime also catches in-place edits with a restored last-write time.
        [StructLayout(LayoutKind.Sequential)]
        private struct BasicInformation
        {
            public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
            public FileAttributes Attributes;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
            IntPtr security, FileMode mode, uint flags, IntPtr template);

        [DllImport("kernel32.dll")]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);

        [DllImport("kernel32.dll")]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out BasicInformation info, int size);

        [DllImport("kernel32.dll")]
        private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref byte delete, int size);
    }
}

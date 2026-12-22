using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace TiefseeFilterApp;

internal readonly struct PosixFileIdentity
{
    public readonly long Dev;
    public readonly long Ino;
    public readonly long Size;
    public readonly long MtimeTicks;
    public readonly ushort Mode;

    public PosixFileIdentity(long dev, long ino, long size, long mtimeTicks, ushort mode)
    {
        Dev = dev;
        Ino = ino;
        Size = size;
        MtimeTicks = mtimeTicks;
        Mode = mode;
    }

    public bool IsRegularFile => (Mode & PosixFs.S_IFMT) == PosixFs.S_IFREG;
    public bool IsDirectory => (Mode & PosixFs.S_IFMT) == PosixFs.S_IFDIR;
    public bool IsSymlink => (Mode & PosixFs.S_IFMT) == PosixFs.S_IFLNK;
}

internal static class PosixFs
{
    private const string LibSystem = "/usr/lib/libSystem.B.dylib";
    private const long UnixEpochTicks = 621355968000000000L;

    internal const int O_RDONLY = 0x0;
    internal const int O_RDWR = 0x2;
    internal const int O_NOFOLLOW = 0x100;
    internal const int O_CREAT = 0x200;
    internal const int O_DIRECTORY = 0x100000;
    internal const int O_CLOEXEC = 0x1000000;

    internal const ushort S_IFMT = 0xF000;
    internal const ushort S_IFDIR = 0x4000;
    internal const ushort S_IFREG = 0x8000;
    internal const ushort S_IFLNK = 0xA000;

    internal const int LOCK_EX = 2;
    internal const int LOCK_NB = 4;

    internal const int EPERM = 1;
    internal const int ENOENT = 2;
    internal const int EACCES = 13;
    internal const int EISDIR = 21;
    internal const int EWOULDBLOCK = 35;
    internal const int ELOOP = 62;

    // Exact macOS arm64 Darwin struct stat layout (verified via cc offsetof: sizeof = 144).
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct DarwinArm64Stat
    {
        [FieldOffset(0)] public int st_dev;
        [FieldOffset(4)] public ushort st_mode;
        [FieldOffset(6)] public ushort st_nlink;
        [FieldOffset(8)] public ulong st_ino;
        [FieldOffset(16)] public uint st_uid;
        [FieldOffset(20)] public uint st_gid;
        [FieldOffset(24)] public int st_rdev;
        [FieldOffset(32)] public long st_atime_sec;
        [FieldOffset(40)] public long st_atime_nsec;
        [FieldOffset(48)] public long st_mtime_sec;
        [FieldOffset(56)] public long st_mtime_nsec;
        [FieldOffset(64)] public long st_ctime_sec;
        [FieldOffset(72)] public long st_ctime_nsec;
        [FieldOffset(80)] public long st_birthtime_sec;
        [FieldOffset(88)] public long st_birthtime_nsec;
        [FieldOffset(96)] public long st_size;
        [FieldOffset(104)] public long st_blocks;
        [FieldOffset(112)] public int st_blksize;
        [FieldOffset(116)] public uint st_flags;
        [FieldOffset(120)] public uint st_gen;
    }

    [DllImport(LibSystem, EntryPoint = "lstat", SetLastError = true)]
    private static extern int LStatRaw([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out DarwinArm64Stat st);

    [DllImport(LibSystem, EntryPoint = "fstat", SetLastError = true)]
    private static extern int FStatRaw(int fd, out DarwinArm64Stat st);

    [DllImport(LibSystem, EntryPoint = "open", SetLastError = true)]
    private static extern int OpenRaw([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, int mode);

    [DllImport(LibSystem, EntryPoint = "close", SetLastError = true)]
    private static extern int CloseRaw(int fd);

    [DllImport(LibSystem, EntryPoint = "fsync", SetLastError = true)]
    private static extern int FsyncRaw(int fd);

    [DllImport(LibSystem, EntryPoint = "rename", SetLastError = true)]
    private static extern int RenameUtf8([MarshalAs(UnmanagedType.LPUTF8Str)] string source, [MarshalAs(UnmanagedType.LPUTF8Str)] string destination);

    private static PosixFileIdentity ToIdentity(in DarwinArm64Stat st)
    {
        long mtimeTicks = UnixEpochTicks + st.st_mtime_sec * TimeSpan.TicksPerSecond + (st.st_mtime_nsec / 100L);
        return new PosixFileIdentity(
            dev: st.st_dev,
            ino: unchecked((long)st.st_ino),
            size: st.st_size,
            mtimeTicks: mtimeTicks,
            mode: st.st_mode);
    }

    internal static bool TryLStat(string path, out PosixFileIdentity identity, out int errno)
    {
        identity = default;
        errno = 0;
        if (string.IsNullOrEmpty(path))
        {
            errno = ENOENT;
            return false;
        }
        if (LStatRaw(path, out DarwinArm64Stat st) != 0)
        {
            errno = Marshal.GetLastPInvokeError();
            return false;
        }
        identity = ToIdentity(in st);
        return true;
    }

    internal static bool TryFStat(int fd, out PosixFileIdentity identity, out int errno)
    {
        identity = default;
        errno = 0;
        if (fd < 0)
        {
            errno = ENOENT;
            return false;
        }
        if (FStatRaw(fd, out DarwinArm64Stat st) != 0)
        {
            errno = Marshal.GetLastPInvokeError();
            return false;
        }
        identity = ToIdentity(in st);
        return true;
    }

    internal static bool TryFStat(SafeFileHandle handle, out PosixFileIdentity identity, out int errno)
    {
        identity = default;
        errno = 0;
        if (handle == null || handle.IsInvalid || handle.IsClosed)
        {
            errno = ENOENT;
            return false;
        }
        bool addedRef = false;
        try
        {
            handle.DangerousAddRef(ref addedRef);
            return TryFStat((int)handle.DangerousGetHandle(), out identity, out errno);
        }
        finally
        {
            if (addedRef) handle.DangerousRelease();
        }
    }

    internal static bool TryOpenNoFollowAndFStat(string path, out SafeFileHandle handle, out PosixFileIdentity identity, out int errno)
    {
        handle = null;
        identity = default;
        errno = 0;
        if (string.IsNullOrEmpty(path))
        {
            errno = ENOENT;
            return false;
        }
        int fd = OpenRaw(path, O_RDONLY | O_CLOEXEC | O_NOFOLLOW, 0);
        if (fd < 0)
        {
            errno = Marshal.GetLastPInvokeError();
            return false;
        }
        if (!TryFStat(fd, out identity, out errno))
        {
            CloseRaw(fd);
            return false;
        }
        handle = new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
        return true;
    }

    internal static bool FsyncHandle(SafeFileHandle handle, out int errno)
    {
        errno = 0;
        if (handle == null || handle.IsInvalid || handle.IsClosed)
        {
            errno = ENOENT;
            return false;
        }
        bool addedRef = false;
        try
        {
            handle.DangerousAddRef(ref addedRef);
            if (FsyncRaw((int)handle.DangerousGetHandle()) != 0)
            {
                errno = Marshal.GetLastPInvokeError();
                return false;
            }
            return true;
        }
        finally
        {
            if (addedRef) handle.DangerousRelease();
        }
    }

    internal static void FsyncDirectoryBestEffort(string dirPath)
    {
        if (string.IsNullOrEmpty(dirPath)) return;
        int fd = OpenRaw(dirPath, O_RDONLY | O_CLOEXEC | O_DIRECTORY, 0);
        if (fd < 0) return;
        try { FsyncRaw(fd); }
        finally { CloseRaw(fd); }
    }

    internal static void FsyncFileOrThrow(string filePath)
    {
        int fd = OpenRaw(filePath, O_RDONLY | O_CLOEXEC | O_NOFOLLOW, 0);
        if (fd < 0)
        {
            int openErr = Marshal.GetLastPInvokeError();
            throw new IOException($"打开备份文件进行 fsync 失败（errno={openErr}）：{filePath}", new Win32Exception(openErr));
        }
        try
        {
            if (FsyncRaw(fd) != 0)
            {
                int syncErr = Marshal.GetLastPInvokeError();
                throw new IOException($"升级前备份落盘 fsync 失败（errno={syncErr}）：{filePath}", new Win32Exception(syncErr));
            }
        }
        finally { CloseRaw(fd); }
    }

    internal static void RenameOrThrow(string srcPath, string dstPath)
    {
        if (RenameUtf8(srcPath, dstPath) != 0)
        {
            int err = Marshal.GetLastPInvokeError();
            throw new IOException($"升级前备份原子替换失败（errno={err}）：{dstPath}", new Win32Exception(err));
        }
    }

    internal static SafeFileHandle AcquireExclusiveFileLock(string lockPath, int timeoutMs)
    {
        if (string.IsNullOrEmpty(lockPath))
            throw new IOException("迁移锁路径无效。");
        int fd = OpenRaw(lockPath, O_RDWR | O_CREAT | O_CLOEXEC | O_NOFOLLOW, 0x180); // 0600
        if (fd < 0)
        {
            int err = Marshal.GetLastPInvokeError();
            throw new IOException($"无法打开 SQLite 迁移锁（errno={err}）：{lockPath}", new Win32Exception(err));
        }
        var handle = new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
        long deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        while (true)
        {
            if (NativeMethods.Flock(handle, LOCK_EX | LOCK_NB) == 0)
                return handle;
            int err = Marshal.GetLastPInvokeError();
            if (err != EWOULDBLOCK || Environment.TickCount64 >= deadline)
            {
                handle.Dispose();
                throw new IOException("SQLite 缓存升级锁已被其他进程占用，请先关闭占用数据库的其他程序后重试。", new Win32Exception(err));
            }
            Thread.Sleep(50);
        }
    }
}

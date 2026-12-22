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
    public readonly uint Uid;

    public PosixFileIdentity(long dev, long ino, long size, long mtimeTicks, ushort mode, uint uid = 0)
    {
        Dev = dev;
        Ino = ino;
        Size = size;
        MtimeTicks = mtimeTicks;
        Mode = mode;
        Uid = uid;
    }

    public bool IsRegularFile => (Mode & PosixFs.S_IFMT) == PosixFs.S_IFREG;
    public bool IsDirectory => (Mode & PosixFs.S_IFMT) == PosixFs.S_IFDIR;
    public bool IsSymlink => (Mode & PosixFs.S_IFMT) == PosixFs.S_IFLNK;
    public ushort Permissions => (ushort)(Mode & 0x1FF);

    public bool MatchesFull4Tuple(in PosixFileIdentity expected)
        => IsRegularFile
           && Dev == expected.Dev
           && Ino == expected.Ino
           && MtimeTicks == expected.MtimeTicks
           && Size == expected.Size;
}

internal readonly struct PosixVolumeIdentity
{
    public readonly string MountRoot;
    public readonly long FsidLo;
    public readonly long FsidHi;

    public PosixVolumeIdentity(string mountRoot, long fsidLo, long fsidHi)
    {
        MountRoot = mountRoot ?? "";
        FsidLo = fsidLo;
        FsidHi = fsidHi;
    }

    public bool Matches(string expectedMountRoot, long expectedFsidLo, long expectedFsidHi)
        => FsidLo == expectedFsidLo
           && FsidHi == expectedFsidHi
           && string.Equals(MountRoot, expectedMountRoot ?? "", StringComparison.Ordinal);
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
    internal const int EEXIST = 17;
    internal const int EXDEV = 18;
    internal const int ENOTDIR = 20;
    internal const int EISDIR = 21;
    internal const int EROFS = 30;
    internal const int EWOULDBLOCK = 35;
    internal const int ELOOP = 62;
    internal const int ENOTEMPTY = 66;

    // Verified macOS arm64 Darwin constants (via cc offsetof/sizeof):
    // sizeof(struct statfs) = 2168, f_fsid.val[0] @ 48, f_fsid.val[1] @ 52, f_mntonname @ 88 (1024 bytes).
    internal const int DarwinStatFsSize = 2168;
    internal const int DarwinStatFsFsidLoOffset = 48;
    internal const int DarwinStatFsFsidHiOffset = 52;
    internal const int DarwinStatFsMntOnNameOffset = 88;
    internal const int DarwinStatFsMntOnNameLen = 1024;
    internal const uint RENAME_EXCL = 0x00000004u;
    internal const int AT_REMOVEDIR = 0x80;
    internal const ushort ModeOwnerOnlyDir = 0x1C0; // 0700
    internal const int SIGKILL = 9;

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

    [DllImport(LibSystem, EntryPoint = "fstatfs", SetLastError = true)]
    private static extern int FStatFsRaw(int fd, [Out] byte[] buf);

    [DllImport(LibSystem, EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAtNoCreateRaw(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport(LibSystem, EntryPoint = "mkdirat", SetLastError = true)]
    private static extern int MkdirAtRaw(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, ushort mode);

    [DllImport(LibSystem, EntryPoint = "renameatx_np", SetLastError = true)]
    private static extern int RenameAtXNpRaw(
        int fromfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string from,
        int tofd, [MarshalAs(UnmanagedType.LPUTF8Str)] string to,
        uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct DarwinTimespec
    {
        public long tv_sec;
        public long tv_nsec;
    }

    [DllImport(LibSystem, EntryPoint = "unlinkat", SetLastError = true)]
    private static extern int UnlinkAtRaw(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flag);

    [DllImport(LibSystem, EntryPoint = "linkat", SetLastError = true)]
    private static extern int LinkAtRaw(
        int fromfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string from,
        int tofd, [MarshalAs(UnmanagedType.LPUTF8Str)] string to,
        int flag);

    [DllImport(LibSystem, EntryPoint = "futimens", SetLastError = true)]
    private static extern int FutimensRaw(int fd, [In] DarwinTimespec[] times);

    [DllImport(LibSystem, EntryPoint = "getuid")]
    internal static extern uint GetUid();

    [DllImport(LibSystem, EntryPoint = "getpid")]
    private static extern int GetPidRaw();

    [DllImport(LibSystem, EntryPoint = "kill", SetLastError = true)]
    private static extern int KillRaw(int pid, int sig);

    private static PosixFileIdentity ToIdentity(in DarwinArm64Stat st)
    {
        long mtimeTicks = UnixEpochTicks + st.st_mtime_sec * TimeSpan.TicksPerSecond + (st.st_mtime_nsec / 100L);
        return new PosixFileIdentity(
            dev: st.st_dev,
            ino: unchecked((long)st.st_ino),
            size: st.st_size,
            mtimeTicks: mtimeTicks,
            mode: st.st_mode,
            uid: st.st_uid);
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

    internal static bool TryOpenDirNoFollow(string dirPath, out SafeFileHandle dirHandle, out int errno)
    {
        dirHandle = null;
        errno = 0;
        if (string.IsNullOrEmpty(dirPath))
        {
            errno = ENOENT;
            return false;
        }
        int fd = OpenRaw(dirPath, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC, 0);
        if (fd < 0)
        {
            errno = Marshal.GetLastPInvokeError();
            return false;
        }
        dirHandle = new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
        return true;
    }

    internal static bool TryOpenAtNoFollow(SafeFileHandle dirHandle, string name, out SafeFileHandle fileHandle, out int errno)
    {
        fileHandle = null;
        errno = 0;
        if (dirHandle == null || dirHandle.IsInvalid || dirHandle.IsClosed || string.IsNullOrEmpty(name))
        {
            errno = ENOENT;
            return false;
        }
        bool addedRef = false;
        try
        {
            dirHandle.DangerousAddRef(ref addedRef);
            int fd = OpenAtNoCreateRaw((int)dirHandle.DangerousGetHandle(), name, O_RDONLY | O_NOFOLLOW | O_CLOEXEC);
            if (fd < 0)
            {
                errno = Marshal.GetLastPInvokeError();
                return false;
            }
            fileHandle = new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
            return true;
        }
        finally
        {
            if (addedRef) dirHandle.DangerousRelease();
        }
    }

    internal static bool TryOpenDirAtNoFollow(SafeFileHandle dirHandle, string name, out SafeFileHandle subDirHandle, out int errno)
    {
        subDirHandle = null;
        errno = 0;
        if (dirHandle == null || dirHandle.IsInvalid || dirHandle.IsClosed || string.IsNullOrEmpty(name))
        {
            errno = ENOENT;
            return false;
        }
        bool addedRef = false;
        try
        {
            dirHandle.DangerousAddRef(ref addedRef);
            int fd = OpenAtNoCreateRaw((int)dirHandle.DangerousGetHandle(), name, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
            if (fd < 0)
            {
                errno = Marshal.GetLastPInvokeError();
                return false;
            }
            subDirHandle = new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
            return true;
        }
        finally
        {
            if (addedRef) dirHandle.DangerousRelease();
        }
    }

    internal static bool TryMkdirAt(SafeFileHandle dirHandle, string name, ushort mode, out int errno)
    {
        errno = 0;
        if (dirHandle == null || dirHandle.IsInvalid || dirHandle.IsClosed || string.IsNullOrEmpty(name))
        {
            errno = ENOENT;
            return false;
        }
        bool addedRef = false;
        try
        {
            dirHandle.DangerousAddRef(ref addedRef);
            if (MkdirAtRaw((int)dirHandle.DangerousGetHandle(), name, mode) != 0)
            {
                errno = Marshal.GetLastPInvokeError();
                return false;
            }
            return true;
        }
        finally
        {
            if (addedRef) dirHandle.DangerousRelease();
        }
    }

    internal static bool TryRenameAtExcl(
        SafeFileHandle fromDir, string fromName,
        SafeFileHandle toDir, string toName,
        out int errno)
    {
        errno = 0;
        if (fromDir == null || fromDir.IsInvalid || fromDir.IsClosed ||
            toDir == null || toDir.IsInvalid || toDir.IsClosed ||
            string.IsNullOrEmpty(fromName) || string.IsNullOrEmpty(toName))
        {
            errno = ENOENT;
            return false;
        }
        bool fromRef = false, toRef = false;
        try
        {
            fromDir.DangerousAddRef(ref fromRef);
            toDir.DangerousAddRef(ref toRef);
            int rc = RenameAtXNpRaw(
                (int)fromDir.DangerousGetHandle(), fromName,
                (int)toDir.DangerousGetHandle(), toName,
                RENAME_EXCL);
            if (rc != 0)
            {
                errno = Marshal.GetLastPInvokeError();
                return false;
            }
            return true;
        }
        finally
        {
            if (toRef) toDir.DangerousRelease();
            if (fromRef) fromDir.DangerousRelease();
        }
    }

    internal static bool TryUnlinkAt(SafeFileHandle dirHandle, string name, bool removeDir, out int errno)
    {
        errno = 0;
        if (dirHandle == null || dirHandle.IsInvalid || dirHandle.IsClosed || string.IsNullOrEmpty(name))
        {
            errno = ENOENT;
            return false;
        }
        bool addedRef = false;
        try
        {
            dirHandle.DangerousAddRef(ref addedRef);
            if (UnlinkAtRaw((int)dirHandle.DangerousGetHandle(), name, removeDir ? AT_REMOVEDIR : 0) != 0)
            {
                errno = Marshal.GetLastPInvokeError();
                return false;
            }
            return true;
        }
        finally
        {
            if (addedRef) dirHandle.DangerousRelease();
        }
    }

    internal static bool TryLinkAt(
        SafeFileHandle fromDir, string fromName,
        SafeFileHandle toDir, string toName,
        out int errno)
    {
        errno = 0;
        if (fromDir == null || fromDir.IsInvalid || fromDir.IsClosed ||
            toDir == null || toDir.IsInvalid || toDir.IsClosed ||
            string.IsNullOrEmpty(fromName) || string.IsNullOrEmpty(toName))
        {
            errno = ENOENT;
            return false;
        }
        bool fromRef = false, toRef = false;
        try
        {
            fromDir.DangerousAddRef(ref fromRef);
            toDir.DangerousAddRef(ref toRef);
            if (LinkAtRaw((int)fromDir.DangerousGetHandle(), fromName, (int)toDir.DangerousGetHandle(), toName, 0) != 0)
            {
                errno = Marshal.GetLastPInvokeError();
                return false;
            }
            return true;
        }
        finally
        {
            if (toRef) toDir.DangerousRelease();
            if (fromRef) fromDir.DangerousRelease();
        }
    }

    internal static bool TryFutimens(SafeFileHandle handle, long mtimeTicks, out int errno)
    {
        errno = 0;
        if (handle == null || handle.IsInvalid || handle.IsClosed)
        {
            errno = ENOENT;
            return false;
        }
        long unixTicks = mtimeTicks - UnixEpochTicks;
        long sec = unixTicks / TimeSpan.TicksPerSecond;
        long rem = unixTicks % TimeSpan.TicksPerSecond;
        if (rem < 0)
        {
            sec--;
            rem += TimeSpan.TicksPerSecond;
        }
        long nsec = rem * 100L;
        var ts = new DarwinTimespec[]
        {
            new DarwinTimespec { tv_sec = sec, tv_nsec = nsec },
            new DarwinTimespec { tv_sec = sec, tv_nsec = nsec }
        };
        bool addedRef = false;
        try
        {
            handle.DangerousAddRef(ref addedRef);
            if (FutimensRaw((int)handle.DangerousGetHandle(), ts) != 0)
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

    internal static bool TryFStatFs(int fd, out PosixVolumeIdentity vol, out int errno, string diagnosticDirPath = null)
    {
        vol = default;
        errno = 0;
        if (fd < 0)
        {
            errno = ENOENT;
            return false;
        }
        byte[] buf = new byte[DarwinStatFsSize];
        if (FStatFsRaw(fd, buf) != 0)
        {
            errno = Marshal.GetLastPInvokeError();
            return false;
        }
        int fsidLo = BitConverter.ToInt32(buf, DarwinStatFsFsidLoOffset);
        int fsidHi = BitConverter.ToInt32(buf, DarwinStatFsFsidHiOffset);
        int nul = Array.IndexOf(buf, (byte)0, DarwinStatFsMntOnNameOffset, DarwinStatFsMntOnNameLen);
        int strLen = nul >= DarwinStatFsMntOnNameOffset ? (nul - DarwinStatFsMntOnNameOffset) : DarwinStatFsMntOnNameLen;
        string mntOn = System.Text.Encoding.UTF8.GetString(buf, DarwinStatFsMntOnNameOffset, strLen);
        vol = new PosixVolumeIdentity(mntOn, fsidLo, fsidHi);
        if (TryApplyTestFsidOverride(diagnosticDirPath, ref vol))
            return true;
        return true;
    }

    internal static bool TryFStatFs(SafeFileHandle dirHandle, out PosixVolumeIdentity vol, out int errno, string diagnosticDirPath = null)
    {
        vol = default;
        errno = 0;
        if (dirHandle == null || dirHandle.IsInvalid || dirHandle.IsClosed)
        {
            errno = ENOENT;
            return false;
        }
        bool addedRef = false;
        try
        {
            dirHandle.DangerousAddRef(ref addedRef);
            return TryFStatFs((int)dirHandle.DangerousGetHandle(), out vol, out errno, diagnosticDirPath);
        }
        finally
        {
            if (addedRef) dirHandle.DangerousRelease();
        }
    }

    // Test-only env hook (strictly inactive when KOKOMI_TEST_TRASH_FSID_OVERRIDE is unset).
    // Supports either inline "prefix|mount_root|fsid_lo|fsid_hi" or "@<file_path>" containing one rule per line.
    private static bool TryApplyTestFsidOverride(string dirPath, ref PosixVolumeIdentity vol)
    {
        string spec = Environment.GetEnvironmentVariable("KOKOMI_TEST_TRASH_FSID_OVERRIDE");
        if (string.IsNullOrEmpty(spec) || string.IsNullOrEmpty(dirPath)) return false;
        string raw = spec;
        if (spec.StartsWith("@", StringComparison.Ordinal))
        {
            string filePath = spec.Substring(1);
            if (!File.Exists(filePath)) return false;
            try { raw = File.ReadAllText(filePath); }
            catch { return false; }
        }
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string normDir = dirPath.TrimEnd('/');
        foreach (string line in raw.Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = line.Trim().Split('|');
            if (parts.Length != 4) continue;
            string prefix = parts[0].TrimEnd('/');
            if (prefix.Length == 0) continue;
            if (string.Equals(normDir, prefix, StringComparison.Ordinal) ||
                normDir.StartsWith(prefix + "/", StringComparison.Ordinal))
            {
                if (long.TryParse(parts[2], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long lo) &&
                    long.TryParse(parts[3], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long hi))
                {
                    vol = new PosixVolumeIdentity(parts[1], lo, hi);
                    return true;
                }
            }
        }
        return false;
    }

    internal static void KillSelfSigKillForTest()
    {
        KillRaw(GetPidRaw(), SIGKILL);
        Environment.FailFast("Test crash injection SIGKILL fallback");
    }
}

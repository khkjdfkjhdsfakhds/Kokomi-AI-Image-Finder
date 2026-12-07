using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TiefseeFilterApp;

internal static class NativeMethods
{
    private const string LibSystem = "/usr/lib/libSystem.B.dylib";

    [DllImport(LibSystem, EntryPoint = "link", SetLastError = true)]
    private static extern int Link(string source, string destination);

    [DllImport(LibSystem, EntryPoint = "rename", SetLastError = true)]
    internal static extern int Rename(string source, string destination);

    [DllImport(LibSystem, EntryPoint = "fcntl", SetLastError = true)]
    private static extern int FileControl(SafeSocketHandle fd, int command);

    [DllImport(LibSystem, EntryPoint = "open", SetLastError = true)]
    private static extern int Open(string path, int flags);

    [DllImport(LibSystem, EntryPoint = "flock", SetLastError = true)]
    internal static extern int Flock(SafeFileHandle fd, int operation);

    [DllImport(LibSystem, EntryPoint = "realpath", SetLastError = true)]
    private static extern IntPtr RealPath(string path, IntPtr buffer);

    [DllImport(LibSystem, EntryPoint = "free")]
    private static extern void Free(IntPtr pointer);

    [DllImport(LibSystem, EntryPoint = "access", SetLastError = true)]
    private static extern int Access(string path, int mode);

    internal static bool IsPathPermissionDenied(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        const int rOk = 4, xOk = 1, eperm = 1, eacces = 13;
        if (Access(path, rOk | xOk) == 0) return false;
        int err = Marshal.GetLastPInvokeError();
        return err == eacces || err == eperm;
    }

    internal static string ResolveExistingPath(string path)
    {
        var pointer = RealPath(path, IntPtr.Zero);
        if (pointer == IntPtr.Zero) throw new IOException("无法解析目录：" + path);
        try { return Marshal.PtrToStringUTF8(pointer); }
        finally { Free(pointer); }
    }

    internal static bool CreateHardLink(string destination, string source, IntPtr unused)
        => Link(source, destination) == 0;

    internal static bool DisableHandleInheritance(Socket socket)
    {
        const int getFd = 1, closeOnExec = 1;
        int flags = FileControl(socket.SafeHandle, getFd);
        return flags >= 0 && (flags & closeOnExec) != 0;
    }

    internal static bool IsSymlinkPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        try { if (new FileInfo(path).LinkTarget != null) return true; }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        try { if (new DirectoryInfo(path).LinkTarget != null) return true; }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        try
        {
            return (File.Exists(path) || Directory.Exists(path)) &&
                   (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch { return false; }
    }

    internal static FileStream OpenReadNoFollow(string path)
    {
        const int readOnly = 0, closeOnExec = 0x1000000, noFollow = 0x100, eloop = 62;
        int fd = Open(path, readOnly | closeOnExec | noFollow);
        if (fd < 0)
        {
            int err = Marshal.GetLastPInvokeError();
            if (err == eloop)
                throw new IOException("目标文件为符号链接，已拒绝读取");
            throw new IOException("无法读取文件：" + path, new System.ComponentModel.Win32Exception(err));
        }
        return new FileStream(new SafeFileHandle(new IntPtr(fd), ownsHandle: true), FileAccess.Read, 65536);
    }

    internal static SafeFileHandle OpenInstanceLock(string path)
    {
        const int readWrite = 2, closeOnExec = 0x1000000, noFollow = 0x100, missing = 2;
        int fd = Open(path, readWrite | closeOnExec | noFollow);
        if (fd < 0 && Marshal.GetLastPInvokeError() == missing)
        {
            try { using var created = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite); }
            catch (IOException) when (File.Exists(path)) { }
            fd = Open(path, readWrite | closeOnExec | noFollow);
        }
        if (fd < 0) throw new IOException("无法打开实例锁。", new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
        return new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
    }

    internal static List<int> GetTcpOwnerPids(int port)
    {
        var owners = new List<int>();
        try
        {
            var info = new ProcessStartInfo("/usr/sbin/lsof") { RedirectStandardOutput = true };
            foreach (var arg in new[] { "-nP", "-Fp", "-a", "-iTCP:" + port, "-sTCP:LISTEN" })
                info.ArgumentList.Add(arg);
            using var process = Process.Start(info);
            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(1000)) { process.Kill(); return owners; }
            foreach (var line in output.GetAwaiter().GetResult().Split('\n'))
                if (line.Length > 1 && line[0] == 'p' && int.TryParse(line.AsSpan(1), out int pid))
                    owners.Add(pid);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception) { }
        return owners;
    }

}

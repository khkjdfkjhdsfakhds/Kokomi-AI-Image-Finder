using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace TiefseeFilterApp
{
    // === Win32 P/Invoke：硬链接、句柄防继承、TCP 端口占用查询、子进程枚举 ===
    internal static class NativeMethods
    {
        // ---------- 硬链接（「Tiefsee 翻看全部」的临时队列） ----------
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

        // ---------- 原子替换数据文件（同一卷上的 rename，替换过程中被结束也不会出现半截文件） ----------
        internal const int MOVEFILE_REPLACE_EXISTING = 0x1;
        internal const int MOVEFILE_WRITE_THROUGH = 0x8;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern bool MoveFileEx(string lpExistingFileName, string lpNewFileName, int dwFlags);

        // ---------- 从 exe 提取指定尺寸的图标（网页按钮上的 Tiefsee 图标） ----------
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern uint PrivateExtractIcons(string lpszFile, int nIconIndex, int cxIcon, int cyIcon, IntPtr[] phicon, int[] piconid, uint nIcons, uint flags);

        [DllImport("user32.dll")]
        internal static extern bool DestroyIcon(IntPtr hIcon);

        // ---------- 句柄继承控制 ----------
        private const uint HANDLE_FLAG_INHERIT = 0x00000001;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetHandleInformation(IntPtr hObject, out uint lpdwFlags);

        /// <summary>清除套接字句柄的「可继承」标志。返回 true 表示已确认不可被子进程继承。</summary>
        internal static bool DisableHandleInheritance(Socket socket)
        {
            if (socket == null) return false;
            try
            {
                IntPtr h = socket.Handle;
                if (!SetHandleInformation(h, HANDLE_FLAG_INHERIT, 0)) return false;
                uint flags;
                return GetHandleInformation(h, out flags) && (flags & HANDLE_FLAG_INHERIT) == 0;
            }
            catch { return false; }
        }

        // ---------- TCP 表：查询本地端口被哪些 PID 占用 ----------
        private const int AF_INET = 2;
        private const int TCP_TABLE_OWNER_PID_ALL = 5;
        private const int MIB_TCP_STATE_LISTEN = 2;
        private const int MIB_TCP_STATE_TIME_WAIT = 11;
        private const uint ERROR_INSUFFICIENT_BUFFER = 122;
        private const int TcpRowOwnerPidSize = 24; // MIB_TCPROW_OWNER_PID = 6 x DWORD

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);

        /// <summary>返回 IPv4 上本地端口为 port 的套接字所属 PID（LISTEN 在前，忽略 TIME_WAIT 与 PID 0）。</summary>
        internal static List<int> GetTcpOwnerPids(int port)
        {
            var listen = new List<int>();
            var others = new List<int>();
            IntPtr buf = IntPtr.Zero;
            try
            {
                int size = 0;
                GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
                for (int attempt = 0; attempt < 4 && size > 0; attempt++)
                {
                    size += 2048;
                    buf = Marshal.AllocHGlobal(size);
                    uint ret = GetExtendedTcpTable(buf, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
                    if (ret == 0)
                    {
                        int count = Marshal.ReadInt32(buf);
                        for (int i = 0; i < count; i++)
                        {
                            IntPtr row = IntPtr.Add(buf, 4 + i * TcpRowOwnerPidSize);
                            int state = Marshal.ReadInt32(row, 0);
                            int rawPort = Marshal.ReadInt32(row, 8);
                            int pid = Marshal.ReadInt32(row, 20);
                            int localPort = ((rawPort & 0xFF) << 8) | ((rawPort >> 8) & 0xFF);
                            if (localPort != port || pid <= 0 || state == MIB_TCP_STATE_TIME_WAIT) continue;
                            var target = state == MIB_TCP_STATE_LISTEN ? listen : others;
                            if (!target.Contains(pid)) target.Add(pid);
                        }
                        break;
                    }
                    Marshal.FreeHGlobal(buf);
                    buf = IntPtr.Zero;
                    if (ret != ERROR_INSUFFICIENT_BUFFER) break;
                }
            }
            catch { }
            finally { if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf); }

            foreach (int pid in others) if (!listen.Contains(pid)) listen.Add(pid);
            return listen;
        }

        // ---------- 进程快照：按父 PID 查子进程 ----------
        private const uint TH32CS_SNAPPROCESS = 0x00000002;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32W
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

        [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        /// <summary>全部进程快照：(PID, 父 PID, 进程文件名)。</summary>
        internal static List<Tuple<int, int, string>> GetProcessTable()
        {
            var res = new List<Tuple<int, int, string>>();
            IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snap == INVALID_HANDLE_VALUE || snap == IntPtr.Zero) return res;
            try
            {
                var pe = new PROCESSENTRY32W();
                pe.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32W));
                if (!Process32First(snap, ref pe)) return res;
                do { if (pe.th32ProcessID != 0) res.Add(Tuple.Create((int)pe.th32ProcessID, (int)pe.th32ParentProcessID, pe.szExeFile ?? "")); }
                while (Process32Next(snap, ref pe));
            }
            catch { }
            finally { CloseHandle(snap); }
            return res;
        }

        /// <summary>列出父进程为 parentPid 的存活进程（PID → 进程文件名）。父进程已退出时同样有效。</summary>
        internal static List<KeyValuePair<int, string>> GetChildProcesses(int parentPid)
        {
            var res = new List<KeyValuePair<int, string>>();
            IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snap == INVALID_HANDLE_VALUE || snap == IntPtr.Zero) return res;
            try
            {
                var pe = new PROCESSENTRY32W();
                pe.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32W));
                if (!Process32First(snap, ref pe)) return res;
                do
                {
                    if (pe.th32ParentProcessID == (uint)parentPid && pe.th32ProcessID != 0)
                        res.Add(new KeyValuePair<int, string>((int)pe.th32ProcessID, pe.szExeFile ?? ""));
                } while (Process32Next(snap, ref pe));
            }
            catch { }
            finally { CloseHandle(snap); }
            return res;
        }
    }
}

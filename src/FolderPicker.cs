using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace TiefseeFilterApp
{
    // 新式文件夹选择框（IFileOpenDialog + FOS_PICKFOLDERS，与资源管理器同样的窗口，可以直接粘贴路径），失败时退回旧的 FolderBrowserDialog。
    // 2026-12-03（v2.1）从 installer/Setup.cs 的 FolderPicker 搬过来，主程序的「选择文件夹」都用它。
    internal static class ModernFolderPicker
    {
        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
        private class FileOpenDialogCoClass { }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            void GetParent(out IShellItem ppsi);
            void GetDisplayName(uint sigdnName, out IntPtr ppszName);
            void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
            void Compare(IShellItem psi, uint hint, out int piOrder);
        }

        // IModalWindow::Show + IFileDialog 方法 + IFileOpenDialog 方法（顺序必须与 vtable 一致）
        [ComImport, Guid("D57C7288-D4AD-4768-BE02-9D969532D960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOpenDialog
        {
            [PreserveSig] int Show(IntPtr hwndOwner);
            void SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
            void SetFileTypeIndex(uint iFileType);
            void GetFileTypeIndex(out uint piFileType);
            void Advise(IntPtr pfde, out uint pdwCookie);
            void Unadvise(uint dwCookie);
            void SetOptions(uint fos);
            void GetOptions(out uint pfos);
            void SetDefaultFolder(IShellItem psi);
            void SetFolder(IShellItem psi);
            void GetFolder(out IShellItem ppsi);
            void GetCurrentSelection(out IShellItem ppsi);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
            void GetResult(out IShellItem ppsi);
            void AddPlace(IShellItem psi, int fdap);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
            void Close(int hr);
            void SetClientGuid(ref Guid guid);
            void ClearClientData();
            void SetFilter(IntPtr pFilter);
            void GetResults(out IntPtr ppenum);
            void GetSelectedItems(out IntPtr ppsai);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        private static extern void SHCreateItemFromParsingName(string pszPath, IntPtr pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IShellItem ppv);

        private const uint FOS_NOCHANGEDIR = 0x8, FOS_PICKFOLDERS = 0x20, FOS_FORCEFILESYSTEM = 0x40, FOS_PATHMUSTEXIST = 0x800;
        private const uint SIGDN_FILESYSPATH = 0x80058000;
        private const int HR_CANCELLED = unchecked((int)0x800704C7);

        /// <summary>返回 true = 选好了。initial 存在时打开它的上一级并预先选中它（直接点确定即可）；不存在时打开最近的已存在上级。</summary>
        public static bool Pick(IWin32Window owner, string title, string initial, out string path)
        {
            path = null;
            try { return PickModern(owner, title, initial, out path); }
            catch (Exception) { return PickLegacy(owner, title, initial, out path); }
        }

        private static IShellItem ItemFor(string dir)
        {
            IShellItem item;
            SHCreateItemFromParsingName(dir, IntPtr.Zero, typeof(IShellItem).GUID, out item);
            return item;
        }

        private static string NearestExisting(string dir)
        {
            try
            {
                while (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);
                return dir;
            }
            catch { return null; }
        }

        private static bool PickModern(IWin32Window owner, string title, string initial, out string path)
        {
            path = null;
            var dlg = (IFileOpenDialog)new FileOpenDialogCoClass();
            try
            {
                uint opts;
                dlg.GetOptions(out opts);
                dlg.SetOptions(opts | FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST | FOS_NOCHANGEDIR);
                dlg.SetTitle(title);
                dlg.SetOkButtonLabel("选择这个文件夹");
                try
                {
                    if (!string.IsNullOrEmpty(initial) && Directory.Exists(initial))
                    {
                        string parent = Path.GetDirectoryName(initial.TrimEnd('\\', '/'));
                        if (!string.IsNullOrEmpty(parent))
                        {
                            dlg.SetFolder(ItemFor(parent));
                            dlg.SetFileName(Path.GetFileName(initial.TrimEnd('\\', '/')));
                        }
                        else dlg.SetFolder(ItemFor(initial));
                    }
                    else
                    {
                        string near = NearestExisting(initial);
                        if (!string.IsNullOrEmpty(near)) dlg.SetFolder(ItemFor(near));
                    }
                }
                catch { }   // 定位失败不影响选择
                int hr = dlg.Show(owner == null ? IntPtr.Zero : owner.Handle);
                if (hr == HR_CANCELLED) return false;
                if (hr != 0) Marshal.ThrowExceptionForHR(hr);
                IShellItem result;
                dlg.GetResult(out result);
                IntPtr p;
                result.GetDisplayName(SIGDN_FILESYSPATH, out p);
                try { path = Marshal.PtrToStringUni(p); }
                finally { Marshal.FreeCoTaskMem(p); }
                return !string.IsNullOrEmpty(path);
            }
            finally { Marshal.ReleaseComObject(dlg); }
        }

        private static bool PickLegacy(IWin32Window owner, string title, string initial, out string path)
        {
            path = null;
            using (var dlg = new FolderBrowserDialog())
            {
                dlg.Description = title;
                dlg.ShowNewFolderButton = true;
                string near = NearestExisting(initial);
                if (!string.IsNullOrEmpty(near)) dlg.SelectedPath = near;
                if (dlg.ShowDialog(owner) != DialogResult.OK || string.IsNullOrEmpty(dlg.SelectedPath)) return false;
                path = dlg.SelectedPath;
                return true;
            }
        }
    }
}

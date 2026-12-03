using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace TiefseeFilterApp
{
    internal static partial class Program
    {
        private static string PickPathOnUiThread(string mode, string initialDir, string titleOverride)
        {
            string chosen = "";
            if (_uiForm == null || _uiForm.IsDisposed) return chosen;
            _uiForm.Invoke((MethodInvoker)delegate
            {
                using (var owner = new Form())
                {
                    owner.TopMost = true;
                    owner.StartPosition = FormStartPosition.Manual;
                    owner.Location = new Point(-32000, -32000);
                    owner.Size = new Size(1, 1);
                    owner.ShowInTaskbar = false;
                    owner.Show();
                    owner.Activate();

                    if (mode == "folder" || mode == "export_folder" || mode == "qce_dir" || mode == "qce_root" || mode == "qq_root")
                    {
                        string title;
                        if (!string.IsNullOrEmpty(titleOverride)) title = titleOverride;
                        else if (mode == "qce_dir") title = "选择 QCE 聊天记录导出目录（默认在用户目录\\.qq-chat-exporter\\exports）";
                        else if (mode == "qce_root") title = "选择 QCE 所在文件夹（解压后的目录，里面有 napiLoader.bat 或 launcher.bat）";
                        else if (mode == "qq_root") title = "选择 QQ 的数据文件夹（名字通常是「Tencent Files」，QQ 设置 → 存储管理里能看到位置）";
                        else if (mode == "export_folder") title = "选择导出目标文件夹";
                        else title = "选择图片文件夹";
                        string p;
                        if (ModernFolderPicker.Pick(owner, title, initialDir, out p)) chosen = p;
                    }
                    else if (mode == "exe")
                    {
                        using (var dlg = new OpenFileDialog())
                        {
                            dlg.Title = "选择原版 Tiefsee.exe";
                            dlg.Filter = "可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*";
                            if (dlg.ShowDialog(owner) == DialogResult.OK) chosen = dlg.FileName;
                        }
                    }
                    else if (mode == "qce_launcher")
                    {
                        using (var dlg = new OpenFileDialog())
                        {
                            dlg.Title = "选择 QCE 启动文件（napiLoader.bat / QQChatExporter.exe）";
                            dlg.Filter = "启动程序 (*.exe;*.bat;*.cmd)|*.exe;*.bat;*.cmd|所有文件 (*.*)|*.*";
                            if (dlg.ShowDialog(owner) == DialogResult.OK) chosen = dlg.FileName;
                        }
                    }
                    else
                    {
                        using (var dlg = new OpenFileDialog())
                        {
                            dlg.Title = "选择已有的 qq_map.json 映射表";
                            dlg.Filter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*";
                            if (dlg.ShowDialog(owner) == DialogResult.OK) chosen = dlg.FileName;
                        }
                    }
                }
            });
            return chosen;
        }

        private static string[] PickQqExportFilesOnUiThread()
        {
            string[] chosen = new string[0];
            if (_uiForm == null || _uiForm.IsDisposed) return chosen;
            _uiForm.Invoke((MethodInvoker)delegate
            {
                using (var owner = new Form())
                {
                    owner.TopMost = true;
                    owner.StartPosition = FormStartPosition.Manual;
                    owner.Location = new Point(-32000, -32000);
                    owner.Size = new Size(1, 1);
                    owner.ShowInTaskbar = false;
                    owner.Show();
                    owner.Activate();
                    using (var dlg = new OpenFileDialog())
                    {
                        dlg.Title = "选择 QQ 聊天记录导出文件（可多选 JSON / JSONL / HTML / TXT / CSV）";
                        dlg.Multiselect = true;
                        dlg.Filter = "QQ 导出记录 (*.json;*.jsonl;*.html;*.htm;*.txt;*.csv)|*.json;*.jsonl;*.html;*.htm;*.txt;*.csv|所有文件 (*.*)|*.*";
                        if (dlg.ShowDialog(owner) == DialogResult.OK) chosen = dlg.FileNames;
                    }
                }
            });
            return chosen;
        }
    }
}

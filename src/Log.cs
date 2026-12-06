using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace TiefseeFilterApp
{
    // === 运行日志：exe 同目录「运行日志.log」（v3.3 前叫 tiefsee_filter.log，第一次写日志时自动改名接上），超过 2MB 轮换为 .log.1（只保留一份旧日志） ===
    internal static partial class Program
    {
        private const long LogMaxBytes = 2 * 1024 * 1024;
        private static readonly object _logLock = new object();

        // 用属性而非静态字段：分部类跨文件的静态字段初始化顺序不确定，AppDir 可能尚未赋值
        private static string LogPath { get { return Path.Combine(DataDir, "运行日志.log"); } }
        private static bool _logMigrated;

        /// <summary>旧版的日志文件名是项目原名 tiefsee_filter.log：改名成「运行日志.log」接着写（旧的 .1 一起改）。</summary>
        private static void MigrateOldLogLocked()
        {
            if (_logMigrated) return;
            _logMigrated = true;
            try
            {
                string oldPath = Path.Combine(DataDir, "tiefsee_filter.log"), path = LogPath;
                if (File.Exists(oldPath) && !File.Exists(path)) File.Move(oldPath, path);
                if (File.Exists(oldPath + ".1") && !File.Exists(path + ".1")) File.Move(oldPath + ".1", path + ".1");
            }
            catch { }
        }

        private static void LogInfo(string msg) { WriteLog("INFO ", msg); }
        private static void LogWarn(string msg) { WriteLog("WARN ", msg); }

        private static void LogError(string context, Exception ex)
        {
            string detail = ex == null ? "" : "：" + ex.GetType().Name + ": " + ex.Message + (ex.StackTrace != null ? "\r\n" + ex.StackTrace : "");
            WriteLog("ERROR", context + detail);
        }

        private static void WriteLog(string level, string msg)
        {
            try
            {
                lock (_logLock)
                {
                    MigrateOldLogLocked();
                    string path = LogPath;
                    var fi = new FileInfo(path);
                    if (fi.Exists && fi.Length > LogMaxBytes)
                    {
                        string old = path + ".1";
                        try { if (File.Exists(old)) File.Delete(old); File.Move(path, old); } catch { }
                    }
                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [" + level + "] [T" + Thread.CurrentThread.ManagedThreadId + "] " + RedactLog(msg) + "\r\n", Encoding.UTF8);
                }
            }
            catch { }
        }

        // ===== 日志打码（v3.1，审查 A6）：用户把日志贴到群里求助时，不暴露 QQ 号、群名群号、Windows 用户名 =====
        // 只打码这几类，其它数字（张数、耗时、行数）照常保留，排查问题够用。
        private static readonly Regex LogExportNameRe = new Regex(@"\b(group|friend|private|temp|c2c)_[^\\/:*?""<>|\r\n]+?_\d{5,12}_(\d{8}_\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex LogTencentQqRe = new Regex(@"(Tencent Files[\\/])\d{5,12}(?=[\\/])", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex LogNapcatQqRe = new Regex(@"(napcat_)\d{5,12}", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        // 「QQ 号码」后面可以跟空格 / 标点；括号里的号码必须紧接着右括号（以前「（1755658 字节」这种大小也被当成 QQ 号打了码）
        private static readonly Regex LogQqWordRe = new Regex(@"(QQ[ =:：]?|群[ =:：]?)\d{5,12}(?=[）\)\s·:：,，]|$)|(?<=[（\(])\d{5,12}(?=[）\)])", RegexOptions.Compiled);
        private static readonly Regex LogMacUserRe = new Regex(@"/Users/[^/\\\r\n]+(?=/)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex LogMacAccountRe = new Regex(@"(/[1-9]\d{4,11})(?=/nt_qq(?:/|_|$|[\s""';,，\)）\]]))|(?<=/nt_qq_)[A-Za-z0-9_-]+(?=/|$|[\s""';,，\)）\]])|\bnt_qq_[A-Za-z0-9_-]{4,}", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex LogMacContainerLabelRe = new Regex(@"QQ 容器账号 · [A-Za-z0-9_-]+", RegexOptions.Compiled);
        private static string QceLogFile(string path)
        {
#if MACOS
            return "[已打码]" + Path.GetExtension(path);
#else
            return Path.GetFileName(path);
#endif
        }

        private static void LogQceFileError(string context, string file, Exception ex)
        {
#if MACOS
            LogWarn(context + " " + QceLogFile(file) + "：" + ex.GetType().Name);
#else
            LogError(context + " " + file, ex);
#endif
        }

        private static string _logProfile;

        private static string RedactLog(string msg)
        {
            if (string.IsNullOrEmpty(msg)) return msg ?? "";
            try
            {
                if (_logProfile == null) { try { _logProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) ?? ""; } catch { _logProfile = ""; } }
                if (_logProfile.Length > 3)
                {
                    int i;
                    while ((i = msg.IndexOf(_logProfile, StringComparison.OrdinalIgnoreCase)) >= 0) msg = msg.Substring(0, i) + "%USERPROFILE%" + msg.Substring(i + _logProfile.Length);
                }
                msg = LogMacUserRe.Replace(msg, "/Users/[user]");
                msg = LogMacAccountRe.Replace(msg, match => match.Value.StartsWith("/") ? "/[QQ号]" : (match.Value.StartsWith("nt_qq_", StringComparison.OrdinalIgnoreCase) ? "nt_qq_[账号]" : "[账号]"));
                msg = LogMacContainerLabelRe.Replace(msg, "QQ 容器账号 · [账号]");
                msg = LogExportNameRe.Replace(msg, "$1_[已打码]_$2");
                msg = LogTencentQqRe.Replace(msg, "$1[QQ号]");
                msg = LogNapcatQqRe.Replace(msg, "$1[QQ号]");
                msg = LogQqWordRe.Replace(msg, "$1[QQ号]");
            }
            catch { }
            return msg;
        }
    }
}

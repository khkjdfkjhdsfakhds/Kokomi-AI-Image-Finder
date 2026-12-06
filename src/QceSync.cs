using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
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

namespace TiefseeFilterApp
{
    internal static partial class Program
    {
        // === 后台定时任务与 QCE 联动 ===
        private static void BackgroundTick(object state)
        {
            if (!_running) return;
            // 后台任务必须自己接住异常：线程池线程上的未处理异常会让整个托盘程序直接退出（审查 D7）
            if (_config.auto_sync_qce && Interlocked.CompareExchange(ref _qceSyncRunning, 1, 0) == 0)
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { SyncQceExportDir(false); }
                    catch (Exception ex) { LogError("后台同步 QCE 导出失败", ex); }
                    finally { Interlocked.Exchange(ref _qceSyncRunning, 0); }
                });
            }
            if (_config.auto_watch_images && HasPendingWatchWork() && Interlocked.CompareExchange(ref _imgFlushRunning, 1, 0) == 0)
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { FlushPendingImages(); }
                    catch (Exception ex) { LogError("收录新图失败", ex); }
                    finally { Interlocked.Exchange(ref _imgFlushRunning, 0); }
                });
            }
            if (Interlocked.CompareExchange(ref _srcRetryRunning, 1, 0) == 0)
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { RetryPendingSourceRows(); FlushDirectoriesIfDirty(false); }
                    catch (Exception ex) { LogError("补写来源档案失败", ex); }
                    finally { Interlocked.Exchange(ref _srcRetryRunning, 0); }
                });
            }
        }
        private static int _srcRetryRunning = 0;

#if !MACOS
        private static bool IsTcpPortOpen(int port, int timeoutMs)
        {
            try
            {
                using (var client = new TcpClient())
                {
                    IAsyncResult ar = client.BeginConnect(IPAddress.Loopback, port, null, null);
                    if (ar.AsyncWaitHandle.WaitOne(timeoutMs, false) && client.Connected) { client.EndConnect(ar); return true; }
                }
            }
            catch { }
            return false;
        }

        private static string TryReadQceToken()
        {
            var candidates = new List<string> { Path.Combine(DefaultQceBaseDir, "security.json"), Path.Combine(DefaultQceBaseDir, "config.json") };
            if (!string.IsNullOrEmpty(_config.qce_dir) && Directory.Exists(_config.qce_dir)) candidates.Add(Path.Combine(_config.qce_dir, "security.json"));
            if (!string.IsNullOrEmpty(_config.qce_launcher_path) && File.Exists(_config.qce_launcher_path))
            {
                string dir = Path.GetDirectoryName(_config.qce_launcher_path);
                if (!string.IsNullOrEmpty(dir)) candidates.Add(Path.Combine(dir, "security.json"));
            }
            foreach (string p in candidates)
            {
                if (!File.Exists(p)) continue;
                try
                {
                    var d = NewJson().DeserializeObject(File.ReadAllText(p, Encoding.UTF8)) as IDictionary<string, object>;
                    if (d == null) continue;
                    string[] keys = new string[] { "accessToken", "token", "access_token" };
                    foreach (string k in keys)
                        foreach (var kv in d)
                            if (kv.Key.Equals(k, StringComparison.OrdinalIgnoreCase) && kv.Value != null)
                            {
                                string tk = kv.Value.ToString().Trim();
                                if (!string.IsNullOrEmpty(tk)) return tk;
                            }
                }
                catch { }
            }
            return "";
        }

        private static string TryAutoFindQceLauncher()
        {
            var detected = DetectQce(_config.qce_dir);
            if (detected.Edition != "unknown" && File.Exists(detected.Launcher)) return detected.Launcher;
            if (!string.IsNullOrEmpty(_config.qce_launcher_path) && File.Exists(_config.qce_launcher_path)) return _config.qce_launcher_path;
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string[] probes = new string[]
            {
                Path.Combine(localApp, "Programs", "QQChatExporter", "QQChatExporter.exe"),
                Path.Combine(localApp, "Programs", "qq-chat-exporter", "QQChatExporter.exe"),
                Path.Combine(progFiles, "QQChatExporter", "QQChatExporter.exe"),
                Path.Combine(DataDir, "napiLoader.bat"),
                Path.Combine(DataDir, "launcher-user.bat"),
                Path.Combine(desktop, "QQChatExporter.lnk")
            };
            foreach (string p in probes) if (File.Exists(p)) return p;
            return "";
        }

        private static Dictionary<string, object> OpenQceWebOrLauncher(bool allowFallbackPrompt)
        {
            string token = TryReadQceToken();
            string url = string.IsNullOrEmpty(token) ? ("http://127.0.0.1:" + QcePort + "/qce") : ("http://127.0.0.1:" + QcePort + "/qce/auth?token=" + Uri.EscapeDataString(token));
            if (IsTcpPortOpen(QcePort, 250))
            {
                OpenBrowser(url);
                return new Dictionary<string, object> { { "ok", true }, { "msg", string.IsNullOrEmpty(token) ? "已打开 QCE 页面" : "已免密打开 QCE 管理页面" } };
            }
            // QCE 没在运行（v3.1 起不再自动去找、自己启动 QCE 的启动程序，审查 A1）：
            var info = DetectQce(_config.qce_dir);
            if (info.Edition == "unknown") return new Dictionary<string, object> { { "need_setup", true }, { "msg", "还没有设置 QCE" } };
            // 打开了实验功能「自动开关 QCE」：交给前端走开关流程（会先处理正在运行的普通 QQ，避免两个电脑端互相挤下线）
            if (QceAutoControlOn) return new Dictionary<string, object> { { "need_start", true }, { "msg", "QCE 没有在运行" } };
            return new Dictionary<string, object> { { "not_running", true }, { "edition", info.Edition }, { "launcher", Path.GetFileName(info.Launcher ?? "") }, { "dir", info.Dir }, { "msg", "QCE 没有在运行" } };
        }

        /// <summary>实验功能「自动开关 QCE / 一键更新」是否打开（v3.1）。</summary>
        private static bool QceAutoControlOn { get { return _config.qce_auto_control == true; } }
#endif

        /// <summary>读取已同步文件记录；文件暂时读不了时返回 null（本轮同步跳过，避免把全部导出重新解析一遍）。</summary>
        private static Dictionary<string, string> LoadQceSyncedState()
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int rc = LoadDataFile(QceSyncedStatePath, "QCE 同步记录", delegate(string text)
            {
                var obj = NewJson().DeserializeObject(text) as IDictionary<string, object>;
                if (obj == null) return false;
                dict.Clear();
                foreach (var kv in obj) if (kv.Value != null) dict[kv.Key] = kv.Value.ToString();
                return true;
            });
            return rc == LoadIoError ? null : dict;
        }

        private static void SaveQceSyncedState(Dictionary<string, string> dict)
        {
            try { WriteTextAtomic(QceSyncedStatePath, NewJson().Serialize(dict), false); }
            catch (Exception ex) { LogError("保存 QCE 同步记录失败", ex); }
        }

        private static string QceStatePath { get { return Path.Combine(DataDir, "qce_export_state.json"); } }

        private sealed class QceExportStateData
        {
            public string LastSelfUin = "";
            public readonly Dictionary<string, Dictionary<string, object>> Groups = new Dictionary<string, Dictionary<string, object>>();
            public readonly Dictionary<string, Dictionary<string, object>> Friends = new Dictionary<string, Dictionary<string, object>>();
        }

        private static QceExportStateData LoadQceExportStateAll()
        {
            var res = new QceExportStateData();
            LoadDataFile(QceStatePath, "QCE 导出进度", delegate(string text)
            {
                string clean = (text ?? "").TrimStart('\uFEFF');
                var root = NewJson().DeserializeObject(clean) as IDictionary<string, object>;
                if (root == null) return false;
                res.LastSelfUin = JStr(root, "last_self_uin");
                res.Groups.Clear();
                res.Friends.Clear();
                var groups = JGet(root, "groups") as IDictionary<string, object>;
                if (groups != null) foreach (var kv in groups) { var d = kv.Value as Dictionary<string, object>; if (d != null) res.Groups[kv.Key] = d; }
                var friends = JGet(root, "friends") as IDictionary<string, object>;
                if (friends != null) foreach (var kv in friends) { var d = kv.Value as Dictionary<string, object>; if (d != null) res.Friends[kv.Key] = d; }
                return true;
            });
            return res;
        }

        private static Dictionary<string, Dictionary<string, object>> LoadQceExportState()
        {
            return LoadQceExportStateAll().Groups;
        }

        private sealed class QceImportTarget
        {
            public string RawPath = "";
            public string CanonicalPath = "";
            public string Signature = "";
            public bool IsBundle;
        }

        private static string ResolveQceCanonicalPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
#if MACOS
            try { return NativeMethods.ResolveExistingPath(path); }
            catch { }
#endif
            try { return Path.GetFullPath(path); }
            catch { return path; }
        }

        private static bool IsQceStreamingBundleDir(string dirPath)
        {
            if (string.IsNullOrEmpty(dirPath) || !Directory.Exists(dirPath)) return false;
            string manifest = Path.Combine(dirPath, "manifest.json");
            if (!File.Exists(manifest)) return false;
            if (Directory.Exists(Path.Combine(dirPath, "chunks"))) return true;
            try
            {
                string text = File.ReadAllText(manifest, Encoding.UTF8);
                return text.IndexOf("\"chunks\"", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        private static bool TryBuildQceTargetSignature(string canonPath, bool isBundle, DateTime safeCutoff, out string sig)
        {
            sig = "";
            if (string.IsNullOrEmpty(canonPath)) return false;
            if (!isBundle)
            {
                var fi = new FileInfo(canonPath);
                if (!fi.Exists || fi.Length <= 0 || fi.LastWriteTimeUtc > safeCutoff) return false;
                sig = fi.LastWriteTimeUtc.Ticks + "|" + fi.Length;
                return true;
            }
            string manifestPath = Path.Combine(canonPath, "manifest.json");
            var mfi = new FileInfo(manifestPath);
            if (!mfi.Exists || mfi.Length <= 0 || mfi.LastWriteTimeUtc > safeCutoff) return false;
            var sb = new StringBuilder();
            sb.Append("bundle|").Append(mfi.LastWriteTimeUtc.Ticks).Append('|').Append(mfi.Length);
            string chunksDir = Path.Combine(canonPath, "chunks");
            if (Directory.Exists(chunksDir))
            {
                try
                {
                    var chunkFiles = Directory.GetFiles(chunksDir)
                        .Where(f => { string nm = Path.GetFileName(f); return !string.IsNullOrEmpty(nm) && !nm.StartsWith(".", StringComparison.Ordinal); })
                        .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    foreach (string cf in chunkFiles)
                    {
                        var cfi = new FileInfo(cf);
                        if (!cfi.Exists) continue;
                        if (cfi.LastWriteTimeUtc > safeCutoff) return false;
                        sb.Append(';').Append(Path.GetFileName(cf)).Append(':').Append(cfi.LastWriteTimeUtc.Ticks).Append('|').Append(cfi.Length);
                    }
                }
                catch { }
            }
            sig = sb.ToString();
            return true;
        }

        private static bool TryGetSyncedSignature(Dictionary<string, string> syncedState, string canonPath, string rawPath, out string oldSig)
        {
            if (syncedState.TryGetValue(canonPath, out oldSig)) return true;
            if (!string.IsNullOrEmpty(rawPath) && !string.Equals(rawPath, canonPath, PathComparison) && syncedState.TryGetValue(rawPath, out oldSig)) return true;
            oldSig = null;
            return false;
        }

        private static int _qceBatchDepth = 0;
        private static Dictionary<string, string> _qceBatchQqMap = null;
        private static int _qceBatchFiles = 0;

        private static void BeginQceQqMapBatch()
        {
            lock (_qceSyncLock)
            {
                if (_qceBatchDepth == 0 && _qceBatchQqMap == null)
                    _qceBatchQqMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                _qceBatchDepth++;
            }
        }

        private static void EndQceQqMapBatch()
        {
            Dictionary<string, string> pending = null;
            int batchFiles = 0;
            lock (_qceSyncLock)
            {
                if (_qceBatchDepth > 0) _qceBatchDepth--;
                if (_qceBatchDepth > 0) return;
                pending = _qceBatchQqMap;
                _qceBatchQqMap = null;
                batchFiles = _qceBatchFiles;
                _qceBatchFiles = 0;
                if (pending != null && pending.Count > 0)
                {
                    int added, changed, totalMap;
                    MergeAndSaveQqMap(pending, out added, out changed, out totalMap);
                    if (_qqMapWriteFailed) _qqMapNeedsRebuild = true;
                    else if (totalMap > 0 || pending.Count == 0) _qqMapNeedsRebuild = false;
                    int updatedImgs = ApplyQqMapToLoadedRecords();
                    if (updatedImgs > 0) lock (_stateLock) { _dataVersion++; }
                    if (added > 0 || changed > 0)
                        LogInfo(string.Format("QCE 批量汇总写入 qq_map.json（{0} 个分片：新增 {1} 条，改正 {2} 条，总计 {3} 条）", batchFiles, added, changed, totalMap));
                }
            }
        }

        private static bool SyncSingleQceFile(string filePath, bool deferQqMapWrite = false)
        {
            if (string.IsNullOrEmpty(filePath)) return false;
            bool isBundle = Directory.Exists(filePath) && IsQceStreamingBundleDir(filePath);
            if (!isBundle && !File.Exists(filePath)) return false;
            lock (_qceSyncLock)
            {
                try
                {
                    if (!isBundle)
                    {
                        var fi = new FileInfo(filePath);
                        if (!fi.Exists || fi.Length <= 0 || fi.Name.StartsWith(".")) return false;
#if MACOS
                        if (IsAppleDouble(fi.Name) || (fi.Attributes & FileAttributes.ReparsePoint) != 0) return false;
#endif
                        string ext = Path.GetExtension(fi.FullName);
                        if (string.IsNullOrEmpty(ext) || !ExportExts.Contains(ext)) return false;
                    }
                    string canon = ResolveQceCanonicalPath(filePath);
                    string sig;
                    if (!TryBuildQceTargetSignature(canon, isBundle, DateTime.MaxValue, out sig)) return false;
                    var syncedState = LoadQceSyncedState();
                    if (syncedState == null) return false;
                    string oldSig;
                    if (TryGetSyncedSignature(syncedState, canon, filePath, out oldSig) && oldSig == sig) return true;
                    var target = new QceImportTarget { RawPath = filePath, CanonicalPath = canon, Signature = sig, IsBundle = isBundle };
                    var res = ImportQceFilesLocked(new List<QceImportTarget> { target }, syncedState, false, false, deferQqMapWrite || _qceBatchDepth > 0);
                    return GetBodyBool(res, "ok", false);
                }
                catch (Exception ex) { LogQceFileError("即时同步 QCE 导出失败", filePath, ex); return false; }
            }
        }

        private static Dictionary<string, object> ImportQceFilesLocked(List<QceImportTarget> toImport, Dictionary<string, string> syncedState, bool reparseAll, bool markVersions, bool deferQqMapWrite = false)
        {
            var parseWatch = Stopwatch.StartNew();
            var extracted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int notMarked = 0;
            int succeeded = 0, failed = 0;
            string firstError = "";
            try
            {
                foreach (var target in toImport)
                {
                    try
                    {
                        ParseAnyQqExportTarget(target.CanonicalPath, target.IsBundle, extracted);
                        RecordSyncFile(target.CanonicalPath, 0, 0, null, true); // JSON 导出已在来源档案提交时记下了条数，这里只补 html / txt 等
                        // 来源档案有没写进磁盘的行（文件被占用等）：先不标记为已同步，下次启动还会重新导入这份（审查 D8）
                        if (SourcePendingRowCount() == 0) syncedState[target.CanonicalPath] = target.Signature;
                        else notMarked++;
                        succeeded++;
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        if (firstError.Length == 0) firstError = ex.Message;
                        LogQceFileError("解析 QCE 导出失败", target.CanonicalPath, ex);
                        RecordSyncFile(target.CanonicalPath, 0, 0, "解析失败：" + ex.Message, false);
                    }
                }
            }
            finally { ReleaseSourceImportKeys(); }
            if (notMarked > 0) LogWarn("来源档案写入失败，" + notMarked + " 个导出文件暂不标记为已同步，之后会自动补写 / 重新导入");
            if (markVersions)
            {
                syncedState[QceParserVersionKey] = QceParserVersion;
                syncedState[SourceArchiveVersionKey] = SourceArchiveVersion;
            }
            FlushDirectoriesIfDirty(true);

            int added = 0, changed = 0, totalMap = 0;
            string targetMapPath = (!string.IsNullOrEmpty(_config.qq_map_path) && File.Exists(_config.qq_map_path)) ? _config.qq_map_path : Path.Combine(DataDir, "qq_map.json");
            bool writeMapNow = !deferQqMapWrite && _qceBatchDepth == 0;
            if (writeMapNow)
            {
                if (extracted.Count > 0 || succeeded > 0)
                {
                    targetMapPath = MergeAndSaveQqMap(extracted, out added, out changed, out totalMap);
                    if (totalMap > 0 || extracted.Count == 0) _qqMapNeedsRebuild = false;
                }
            }
            else if (extracted.Count > 0)
            {
                if (_qceBatchQqMap == null) _qceBatchQqMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in extracted) _qceBatchQqMap[kv.Key] = kv.Value;
                _qceBatchFiles += succeeded;
            }
            // 映射表写成功（或无需写）后再保存同步记录：写失败时下次还会重新解析这些文件，映射不会永久缺失（审查 D7）
            if ((!writeMapNow || !_qqMapWriteFailed) && (succeeded > 0 || notMarked > 0 || markVersions)) SaveQceSyncedState(syncedState);
            int updatedImgs = (writeMapNow && extracted.Count > 0) ? ApplyQqMapToLoadedRecords() : 0;
            // 来源档案的结果最后应用、优先于旧映射（首发者 + 昵称 + 群）
            int srcUpdated = succeeded > 0 ? ApplySourceArchiveToLoaded() : 0;
            updatedImgs = Math.Max(updatedImgs, srcUpdated);

            if (extracted.Count > 0 || updatedImgs > 0)
            {
                lock (_stateLock)
                {
                    _lastSyncNotice = reparseAll
                        ? string.Format("已重新解析 {0} 个 QCE 文件并更新图片来源档案（映射改正 {1} 条、新增 {2} 条，更新 {3} 张图）", succeeded, changed, added, updatedImgs)
                        : string.Format("自动同步了 {0} 个 QCE 文件（新增 {1} 条映射，改正 {2} 条，更新 {3} 张图）", succeeded, added, changed, updatedImgs);
                    _dataVersion++;
                }
                LogInfo("QCE 同步：" + _lastSyncNotice + string.Format("（提取 {0} 条，耗时 {1:F1} 秒）", extracted.Count, parseWatch.Elapsed.TotalSeconds));
            }
            var res = new Dictionary<string, object>
            {
                { "ok", failed == 0 }, { "files", succeeded }, { "failed", failed }, { "extracted", extracted.Count },
                { "added", added }, { "changed", changed }, { "total", totalMap }, { "updated_imgs", updatedImgs }, { "path", targetMapPath },
                { "reparsed_all", reparseAll }
            };
            if (failed > 0 && !string.IsNullOrEmpty(firstError)) res["error"] = "解析失败：" + firstError;
            return res;
        }

        private static void ParseAnyQqExportTarget(string targetPath, bool isBundle, Dictionary<string, string> extracted)
        {
            if (isBundle)
            {
                ParseQqBundleExport(targetPath, extracted);
                return;
            }
            ParseAnyQqExportFile(targetPath, extracted);
        }

        private static void ParseAnyQqExportFile(string filePath, Dictionary<string, string> extracted)
        {
            string ext = (Path.GetExtension(filePath) ?? "").ToLowerInvariant();
            if (ext == ".json") ParseQqJsonExport(filePath, extracted);
            else if (ext == ".jsonl") ParseQqJsonlExport(filePath, extracted);
            else ParseQqTextOrHtmlExport(filePath, extracted);
        }

        // 写在 qce_synced_files.json 里的解析器版本（旧版 exe 会把它当成一个不存在的文件路径而忽略）。
        // v4：真流式 JSON / JSONL 目录包解析，精确区分回复/转发/同消息直发，移除破坏性纯文本降级。
        private const string QceParserVersionKey = "__qq_parser_version";
        private const string QceParserVersion = "4";

        private static Dictionary<string, object> SyncQceExportDir(bool forceReport)
        {
            lock (_qceSyncLock)
            {
                string dir = (_config.qce_export_dir ?? "").Trim();
                if (string.IsNullOrEmpty(dir)) dir = DefaultQceExportsDir;
                if (!Directory.Exists(dir))
                    return new Dictionary<string, object> { { "ok", false }, { "error", "未找到 QCE 导出目录：" + dir + "\n请先在 QCE 导出一次记录，或点击「QCE导出目录」手动指定。" } };
                string canonRoot = ResolveQceCanonicalPath(dir);

                _lastSyncCheck = DateTime.Now;
                var syncedState = LoadQceSyncedState();
                if (syncedState == null)
                    return new Dictionary<string, object> { { "ok", false }, { "error", "QCE 同步记录文件暂时读不了（可能被其它程序占用），稍后自动重试。" } };
                // 解析器升版后对全部导出文件重新解析一次，用正确结果覆盖旧映射里的错误发送者
                string parserVer, archiveVer;
                bool parserOutdated = !syncedState.TryGetValue(QceParserVersionKey, out parserVer) || parserVer != QceParserVersion || _qqMapNeedsRebuild;
                // 来源档案首次建立（或档案文件被删）时，同样需要把全部导出文件过一遍
                bool archiveMissing = !syncedState.TryGetValue(SourceArchiveVersionKey, out archiveVer) || archiveVer != SourceArchiveVersion || !File.Exists(SourcesTsvPath);
                bool reparseAll = parserOutdated || archiveMissing;
                var toImport = new List<QceImportTarget>();
                var seenTargets = new HashSet<string>(PathComparer);
                DateTime safeCutoff = DateTime.UtcNow.AddSeconds(-1.5);
                try
                {
                    if (IsQceStreamingBundleDir(canonRoot))
                    {
                        string sig, oldSig;
                        if (seenTargets.Add(canonRoot) && TryBuildQceTargetSignature(canonRoot, true, safeCutoff, out sig))
                        {
                            if (reparseAll || !TryGetSyncedSignature(syncedState, canonRoot, dir, out oldSig) || oldSig != sig)
                                toImport.Add(new QceImportTarget { RawPath = dir, CanonicalPath = canonRoot, Signature = sig, IsBundle = true });
                        }
                    }
                    else
                    {
                        var stack = new Stack<string>();
                        stack.Push(canonRoot);
                        while (stack.Count > 0)
                        {
                            string cur = stack.Pop();
                            try
                            {
                                if (IsQceStreamingBundleDir(cur))
                                {
                                    string canonBundle = ResolveQceCanonicalPath(cur);
                                    string sig, oldSig;
                                    if (seenTargets.Add(canonBundle) && TryBuildQceTargetSignature(canonBundle, true, safeCutoff, out sig))
                                    {
                                        if (reparseAll || !TryGetSyncedSignature(syncedState, canonBundle, cur, out oldSig) || oldSig != sig)
                                            toImport.Add(new QceImportTarget { RawPath = cur, CanonicalPath = canonBundle, Signature = sig, IsBundle = true });
                                    }
                                    continue;
                                }
                                foreach (string fp in Directory.GetFiles(cur))
                                {
                                    string fileName = Path.GetFileName(fp);
                                    if (string.IsNullOrEmpty(fileName) || fileName.StartsWith(".")) continue;
                                    string ext = Path.GetExtension(fp);
                                    if (string.IsNullOrEmpty(ext) || !ExportExts.Contains(ext)) continue;
                                    var fi = new FileInfo(fp);
#if MACOS
                                    if (IsAppleDouble(fi.Name) || (fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
#endif
                                    string canonFp = ResolveQceCanonicalPath(fi.FullName);
                                    if (!seenTargets.Add(canonFp)) continue;
                                    string sig, oldSig;
                                    if (!TryBuildQceTargetSignature(canonFp, false, safeCutoff, out sig)) continue;
                                    if (reparseAll || !TryGetSyncedSignature(syncedState, canonFp, fi.FullName, out oldSig) || oldSig != sig)
                                        toImport.Add(new QceImportTarget { RawPath = fi.FullName, CanonicalPath = canonFp, Signature = sig, IsBundle = false });
                                }
                                foreach (string sub in Directory.GetDirectories(cur))
                                {
                                    string subName = Path.GetFileName(sub);
                                    if (string.IsNullOrEmpty(subName) || subName.StartsWith(".") || subName.Equals("resources", StringComparison.OrdinalIgnoreCase)) continue;
#if MACOS
                                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
#endif
                                    string canonSub = ResolveQceCanonicalPath(sub);
                                    if (IsQceStreamingBundleDir(canonSub))
                                    {
                                        string sig, oldSig;
                                        if (seenTargets.Add(canonSub) && TryBuildQceTargetSignature(canonSub, true, safeCutoff, out sig))
                                        {
                                            if (reparseAll || !TryGetSyncedSignature(syncedState, canonSub, sub, out oldSig) || oldSig != sig)
                                                toImport.Add(new QceImportTarget { RawPath = sub, CanonicalPath = canonSub, Signature = sig, IsBundle = true });
                                        }
                                    }
                                    else
                                    {
                                        stack.Push(canonSub);
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                }
                catch { }

                if (toImport.Count == 0)
                {
                    if (reparseAll) { syncedState[QceParserVersionKey] = QceParserVersion; syncedState[SourceArchiveVersionKey] = SourceArchiveVersion; SaveQceSyncedState(syncedState); }
                    return new Dictionary<string, object> { { "ok", true }, { "files", 0 }, { "failed", 0 }, { "added", 0 }, { "updated_imgs", 0 }, { "msg", "已是最新，无新增 QCE 导出文件" } };
                }

                if (reparseAll) LogInfo((archiveMissing ? "建立图片来源档案" : "QQ 记录解析器已升级到 v" + QceParserVersion) + "：重新解析全部 " + toImport.Count + " 个 QCE 导出文件");
                return ImportQceFilesLocked(toImport, syncedState, reparseAll, true);
            }
        }

        private static Dictionary<string, object> ImportQqExportFiles(string[] files = null)
        {
            if (files == null) files = PickQqExportFilesOnUiThread();
            if (files == null || files.Length == 0) return new Dictionary<string, object> { { "cancelled", true } };
            // 与自动同步共用同一把锁：两边同时写 qq_map.json / 来源档案会互相覆盖（审查 D10）
            lock (_qceSyncLock)
            {
                var extracted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var seen = new HashSet<string>(PathComparer);
                int succeeded = 0, failed = 0;
                bool anyStructured = false;
                string firstError = "";
                try
                {
                    foreach (string fp in files)
                    {
                        bool isBundle = Directory.Exists(fp) && IsQceStreamingBundleDir(fp);
                        if (!isBundle && !File.Exists(fp))
                        {
                            failed++;
                            if (firstError.Length == 0) firstError = "找不到导出文件：" + fp;
                            continue;
                        }
                        string canon = ResolveQceCanonicalPath(fp);
                        if (!seen.Add(canon)) continue;
                        string ext = isBundle ? "" : (Path.GetExtension(canon) ?? "").ToLowerInvariant();
                        if (isBundle || ext == ".json" || ext == ".jsonl") anyStructured = true;
                        try
                        {
                            ParseAnyQqExportTarget(canon, isBundle, extracted);
                            succeeded++;
                        }
                        catch (Exception ex)
                        {
                            failed++;
                            if (firstError.Length == 0) firstError = ex.Message;
                            LogQceFileError("手动导入解析失败", canon, ex);
                            RecordSyncFile(canon, 0, 0, "解析失败：" + ex.Message, false);
                        }
                    }
                }
                finally { ReleaseSourceImportKeys(); }
                FlushDirectoriesIfDirty(true);
                if (failed > 0)
                    return new Dictionary<string, object> { { "ok", false }, { "error", "解析失败：" + firstError }, { "files", succeeded }, { "failed", failed } };
                if (extracted.Count == 0 && !anyStructured)
                    return new Dictionary<string, object> { { "ok", false }, { "error", "未识别到「图片文件名/MD5 + 发送者QQ号」的对应关系。" } };
                int added = 0, total = 0;
                string targetMapPath = (!string.IsNullOrEmpty(_config.qq_map_path) && File.Exists(_config.qq_map_path)) ? _config.qq_map_path : Path.Combine(DataDir, "qq_map.json");
                if (extracted.Count > 0)
                {
                    targetMapPath = MergeAndSaveQqMap(extracted, out added, out total);
                    if (_qqMapWriteFailed) return new Dictionary<string, object> { { "ok", false }, { "error", "映射表保存失败（文件可能被占用），请稍后再试。" } };
                }
                int updatedImgs = Math.Max(extracted.Count > 0 ? ApplyQqMapToLoadedRecords() : 0, succeeded > 0 ? ApplySourceArchiveToLoaded() : 0);
                if (updatedImgs > 0) lock (_stateLock) { _dataVersion++; }
                return new Dictionary<string, object> { { "ok", true }, { "files", succeeded }, { "failed", 0 }, { "extracted", extracted.Count }, { "added", added }, { "total", total }, { "updated_imgs", updatedImgs }, { "path", targetMapPath } };
            }
        }
    }
}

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
        private static void ParseQqJsonExport(string filePath, Dictionary<string, string> extracted, RecleanseStaging staging = null)
        {
#if MACOS
            ParseMacQceJsonStream(filePath, extracted, staging);
#else
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length <= 0) throw new InvalidDataException("空的 JSON 导出文件");
            if (info.Length <= 25 * 1024 * 1024)
            {
                object document = NewJson().DeserializeObject(ReadFileAutoEncoding(filePath));
                var wrapper = document as IDictionary<string, object>;
                var arr = document as IList;
                bool structured = arr != null || (wrapper != null && (wrapper.ContainsKey("chatInfo") || wrapper.ContainsKey("messages") || wrapper.ContainsKey("sender") || wrapper.ContainsKey("content") || wrapper.ContainsKey("elements") || wrapper.ContainsKey("resources")));
                if (!structured) throw new InvalidDataException("未识别到有效的 QCE JSON 结构");
                var source = BeginSourceImport(filePath);
                ImportQceJson(source, document);
                if (staging != null) staging.Append(source);
                else CommitSourceImport(source, filePath, extracted);
                return;
            }
            if (!ParseQqJsonByLines(filePath, extracted, staging))
                throw new InvalidDataException("大文件不是逐行 JSON 格式，且不支持非流式解析");
#endif
        }

        private static void ParseQqBundleExport(string bundleDir, Dictionary<string, string> extracted, RecleanseStaging staging = null)
        {
#if MACOS
            ParseMacQceBundleStream(bundleDir, extracted, staging);
#else
            string manifestPath = Path.Combine(bundleDir, "manifest.json");
            if (!File.Exists(manifestPath)) throw new FileNotFoundException("导出包缺少 manifest.json", manifestPath);
            var manifest = NewJson().DeserializeObject(ReadFileAutoEncoding(manifestPath)) as IDictionary<string, object>;
            if (manifest == null) throw new InvalidDataException("manifest.json 格式无效");
            var chatInfo = JGet(manifest, "chatInfo") as IDictionary<string, object>;
            var chunksObj = JGet(manifest, "chunks") as IList;
            if (chatInfo == null && chunksObj == null) throw new InvalidDataException("manifest.json 缺少 chatInfo 或 chunks");
            var source = BeginSourceImport(bundleDir);
            if (chatInfo != null) SourceImportChatInfo(source, chatInfo);
            SourceImportSetSelfUin(source, FirstNonEmpty(JStr(manifest, "selfUin"), JStr(manifest, "self_uin"), JStr(manifest, "account")));
            var chunkFiles = new List<string>();
            if (chunksObj != null)
            {
                foreach (object item in chunksObj)
                {
                    string rel = item as string;
                    if (string.IsNullOrEmpty(rel))
                    {
                        var dict = item as IDictionary<string, object>;
                        if (dict != null) rel = FirstNonEmpty(JStr(dict, "path"), JStr(dict, "file"), JStr(dict, "filename"), JStr(dict, "fileName"), JStr(dict, "name"));
                    }
                    if (string.IsNullOrEmpty(rel)) throw new InvalidDataException("manifest chunks 包含空路径");
                    string normRel = rel.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
                    if (Path.IsPathRooted(normRel)) throw new InvalidDataException("manifest 分片路径不能为绝对路径");
                    string cand = Path.GetFullPath(Path.Combine(bundleDir, normRel));
                    if (!File.Exists(cand) && normRel.IndexOf(Path.DirectorySeparatorChar) < 0)
                    {
                        string subCand = Path.GetFullPath(Path.Combine(bundleDir, "chunks", normRel));
                        if (File.Exists(subCand)) cand = subCand;
                    }
                    if (!File.Exists(cand)) throw new FileNotFoundException("缺失分片文件：" + rel, cand);
                    chunkFiles.Add(cand);
                }
            }
            else
            {
                string chunksDir = Path.Combine(bundleDir, "chunks");
                if (!Directory.Exists(chunksDir)) throw new DirectoryNotFoundException("导出包缺少 chunks 目录");
                foreach (string f in Directory.GetFiles(chunksDir, "*.jsonl")) chunkFiles.Add(f);
                chunkFiles.Sort(StringComparer.OrdinalIgnoreCase);
            }
            foreach (string cf in chunkFiles)
                ParseQqJsonlIntoImport(cf, source, true);
            if (staging != null) staging.Append(source);
            else CommitSourceImport(source, bundleDir, extracted);
#endif
        }

        private static void ImportQceJson(SourceImport source, object document)
        {
            var wrapper = document as IDictionary<string, object>;
            SourceImportChatInfo(source, JGet(wrapper, "chatInfo") as IDictionary<string, object>);
            SourceImportSetSelfUin(source, FirstNonEmpty(JStr(wrapper, "selfUin"), JStr(wrapper, "self_uin"), JStr(wrapper, "account")));
            var messages = document as IList ?? JGet(wrapper, "messages") as IList;
            if (messages != null)
            {
                foreach (object message in messages) SourceImportMessage(source, message as IDictionary<string, object>, 0, null, 0);
            }
            else if (wrapper != null && (wrapper.ContainsKey("sender") || wrapper.ContainsKey("content") || wrapper.ContainsKey("elements") || wrapper.ContainsKey("resources")))
            {
                SourceImportMessage(source, wrapper, 0, null, 0);
            }
        }

        private static bool ParseQqJsonlIntoImport(string filePath, SourceImport src, bool allowEmptyFile)
        {
            var jss = NewJson();
            int parsed = 0;
            bool hasChatInfo = false;
            using (var sr = OpenReaderAutoEncoding(filePath))
            {
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    string t = line.Trim().TrimStart('\uFEFF');
                    if (t.Length == 0) continue;
                    if (t.StartsWith("\"chatInfo\"", StringComparison.Ordinal))
                    {
                        int brace = t.IndexOf('{');
                        if (brace <= 0) throw new InvalidDataException("无效的 chatInfo 行");
                        SourceImportChatInfo(src, jss.DeserializeObject(t.Substring(brace)) as IDictionary<string, object>);
                        hasChatInfo = true;
                        continue;
                    }
                    if (t.EndsWith(",")) t = t.Substring(0, t.Length - 1).TrimEnd();
                    if (t.Length < 2 || t[0] != '{' || t[t.Length - 1] != '}')
                        throw new InvalidDataException("无效的 JSONL 行");
                    object obj = jss.DeserializeObject(t);
                    var dict = obj as IDictionary<string, object>;
                    if (dict == null) throw new InvalidDataException("JSONL 行必须是 JSON 对象");
                    if (dict.ContainsKey("chatInfo")) hasChatInfo = true;
                    ImportQceJson(src, obj);
                    parsed++;
                }
            }
            if (!allowEmptyFile && parsed == 0 && !hasChatInfo)
                throw new InvalidDataException("JSONL 文件没有有效的 QCE 记录");
            return parsed > 0 || hasChatInfo;
        }

        /// <summary>逐行解析「一行一个 JSON 对象」的导出文件（行尾逗号会被忽略）。返回是否至少解析出一行。</summary>
        private static bool ParseQqJsonByLines(string filePath, Dictionary<string, string> extracted, RecleanseStaging staging = null)
        {
            var src = BeginSourceImport(filePath);
            bool ok = ParseQqJsonlIntoImport(filePath, src, false);
            if (ok)
            {
                if (staging != null) staging.Append(src);
                else CommitSourceImport(src, filePath, extracted);
            }
            return ok;
        }

        private static void ParseQqJsonlExport(string filePath, Dictionary<string, string> extracted, RecleanseStaging staging = null)
        {
#if MACOS
            ParseMacQceJsonlStream(filePath, extracted, staging);
#else
            if (!ParseQqJsonByLines(filePath, extracted, staging))
                throw new InvalidDataException("JSONL 文件没有有效的 QCE 记录");
#endif
        }

        private static void ParseQqTextOrHtmlExport(string filePath, Dictionary<string, string> extracted)
        {
#if MACOS
            ParseMacQceText(filePath, extracted);
#else
            string currentQq = "";
            bool inScriptOrStyle = false;
            using (var sr = OpenReaderAutoEncoding(filePath))
            {
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    string low = line.ToLowerInvariant();
                    if (low.Contains("<style") || low.Contains("<script")) inScriptOrStyle = true;
                    if (inScriptOrStyle) { if (low.Contains("</style>") || low.Contains("</script>")) inScriptOrStyle = false; continue; }

                    Match mTxt = TxtHeaderQqRe.Match(line);
                    if (mTxt.Success && !IsLikelyDate(mTxt.Groups[1].Value)) currentQq = mTxt.Groups[1].Value;
                    else
                    {
                        Match mKey = KeyQqRe.Match(line);
                        if (mKey.Success && !IsLikelyDate(mKey.Groups[1].Value)) currentQq = mKey.Groups[1].Value;
                        else if (low.Contains("sender") || low.Contains("nick") || low.Contains("user") || low.Contains("time") || low.Contains("msg"))
                        {
                            Match mPar = ParenQqRe.Match(line);
                            if (mPar.Success && !IsLikelyDate(mPar.Groups[1].Value)) currentQq = mPar.Groups[1].Value;
                        }
                    }
                    if (!string.IsNullOrEmpty(currentQq)) ExtractImageKeysFromString(line, currentQq, extracted);
                }
            }
#endif
        }

        private static void ExtractImageKeysFromString(string text, string qq, Dictionary<string, string> extracted)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(qq)) return;
            foreach (Match m in HtmlImgSrcRe.Matches(text)) RegisterImageKey(m.Groups[1].Value, qq, extracted);
            foreach (Match m in CqImgRe.Matches(text)) RegisterImageKey(m.Groups[1].Value, qq, extracted);
            foreach (Match m in ImgFileRe.Matches(text)) RegisterImageKey(m.Groups[1].Value, qq, extracted);
            foreach (Match m in Hex32Re.Matches(text)) extracted[m.Groups[1].Value.ToLowerInvariant()] = qq;
        }

        private static void RegisterImageKey(string rawToken, string qq, Dictionary<string, string> extracted)
        {
            if (string.IsNullOrWhiteSpace(rawToken)) return;
            string s = rawToken.Trim();
            int qIdx = s.IndexOf('?');
            if (qIdx > 0) s = s.Substring(0, qIdx);
            try { s = Uri.UnescapeDataString(s); } catch { }
            s = s.Replace('\\', '/');
            int slash = s.LastIndexOf('/');
            string fname = slash >= 0 ? s.Substring(slash + 1) : s;
            if (string.IsNullOrWhiteSpace(fname) || fname.Length > 180) return;
            extracted[fname] = qq;
            string stem = Path.GetFileNameWithoutExtension(fname);
            if (!string.IsNullOrWhiteSpace(stem) && stem.Length >= 4)
            {
                extracted[stem] = qq;
                string md5 = ExtractNtqqMd5Key(fname);
                if (!string.IsNullOrEmpty(md5)) extracted[md5] = qq;
            }
        }

        private static string ReadFileAutoEncoding(string path)
        {
            using (var reader = OpenReaderAutoEncoding(path)) return reader.ReadToEnd();
        }

        private static StreamReader OpenReaderAutoEncoding(string path)
        {
            byte[] sample = new byte[65536];
            int n;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) n = ReadExact(fs, sample, 0, sample.Length);
            // 样本可能恰好在一个多字节 UTF-8 字符中间截断：去掉末尾不完整的字节再校验，
            // 否则整份 UTF-8 文件会被误判为 GBK，中文乱码并导致约一半的行 JSON 解析失败
            int valid = TrimIncompleteUtf8Tail(sample, n);
            Encoding enc;
            try { new UTF8Encoding(false, true).GetString(sample, 0, valid); enc = Encoding.UTF8; } catch
            {
#if MACOS
                enc = Encoding.GetEncoding(936);
#else
                enc = Encoding.Default;
#endif
            }
            return new StreamReader(path, enc, true);
        }

        private static int TrimIncompleteUtf8Tail(byte[] b, int n)
        {
            for (int back = 1; back <= 4 && back <= n; back++)
            {
                byte c = b[n - back];
                if ((c & 0xC0) == 0x80) continue; // 续字节，继续往前找首字节
                int need = (c & 0xE0) == 0xC0 ? 2 : ((c & 0xF0) == 0xE0 ? 3 : ((c & 0xF8) == 0xF0 ? 4 : 1));
                return need > back ? n - back : n;
            }
            return n;
        }
    }
}

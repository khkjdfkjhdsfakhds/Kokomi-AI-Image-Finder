using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace TiefseeFilterApp
{
    // === 元数据缓存行的快速读写（2026-12-02，审查 P2 / P11）===
    // 缓存是 65 万行扁平 JSON：{"p":..,"t":..,"s":..,"v":..,"mv":..,"src":..,"mdl":..,"pr":..,"qq":..}
    // JavaScriptSerializer 逐行反序列化要 9~10 秒，这里手写解析（遇到看不懂的行退回 JavaScriptSerializer）。
    // 写出时省略空字段与「无数据」记录的 src/mv：旧版 exe 用 JavaScriptSerializer 读取，缺省值正好是 src="none"、""、0，含义不变。
    internal static partial class Program
    {
        /// <summary>解析一行缓存；格式不符合预期时返回 null（调用方再用 JavaScriptSerializer 兜底）。</summary>
        private static CacheEntry ParseCacheLineFast(string line, StringBuilder sb)
        {
            int i = 0, n = line.Length;
            SkipWs(line, ref i);
            if (i >= n || line[i] != '{') return null;
            i++;
            var ce = new CacheEntry();
            while (true)
            {
                SkipWs(line, ref i);
                if (i >= n) return null;
                if (line[i] == '}') break;
                if (line[i] == ',') { i++; continue; }
                if (line[i] != '"') return null;
                string key = ReadJsonString(line, ref i, sb);
                if (key == null) return null;
                SkipWs(line, ref i);
                if (i >= n || line[i] != ':') return null;
                i++;
                SkipWs(line, ref i);
                if (i >= n) return null;
                char c = line[i];
                if (c == '"')
                {
                    string val = ReadJsonString(line, ref i, sb);
                    if (val == null) return null;
                    switch (key)
                    {
                        case "p": ce.p = val; break;
                        case "src": ce.src = string.Intern(val); break;
                        case "mdl": ce.mdl = val.Length == 0 ? "" : string.Intern(val); break;
                        case "pr": ce.pr = val; break;
                        case "qq": ce.qq = val.Length == 0 ? "" : string.Intern(val); break;
                        case "t": case "s": case "v": case "mv": return null; // 数字字段写成字符串：交给兜底
                        default: break; // 未知字段忽略（与 JavaScriptSerializer 行为一致）
                    }
                }
                else if (c == '-' || (c >= '0' && c <= '9'))
                {
                    int start = i;
                    i++;
                    while (i < n && ((line[i] >= '0' && line[i] <= '9') || line[i] == '.' || line[i] == 'e' || line[i] == 'E' || line[i] == '+' || line[i] == '-')) i++;
                    long num;
                    if (!long.TryParse(line.Substring(start, i - start), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out num)) return null;
                    switch (key)
                    {
                        case "t": ce.t = num; break;
                        case "s": ce.s = num; break;
                        case "v": ce.v = (int)num; break;
                        case "mv": ce.mv = (int)num; break;
                        case "p": case "src": case "mdl": case "pr": case "qq": return null;
                        default: break;
                    }
                }
                else if (line.Length - i >= 4 && string.CompareOrdinal(line, i, "null", 0, 4) == 0)
                {
                    i += 4;
                    // null：保持默认值（JavaScriptSerializer 对引用类型同样给 null，调用方都按空处理）
                }
                else return null; // 嵌套对象 / 数组 / true/false：不是本程序写出的格式，交给兜底
            }
            if (ce.src == null) ce.src = "none";
            if (ce.mdl == null) ce.mdl = "";
            if (ce.pr == null) ce.pr = "";
            if (ce.qq == null) ce.qq = "";
            return ce;
        }

        private static void SkipWs(string s, ref int i)
        {
            while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n' || s[i] == '\uFEFF')) i++;
        }

        /// <summary>读 JSON 字符串（i 指向起始引号），返回内容并把 i 移到结束引号之后；格式错误返回 null。</summary>
        private static string ReadJsonString(string s, ref int i, StringBuilder sb)
        {
            int n = s.Length;
            i++; // 跳过起始引号
            int start = i;
            // 快速路径：没有转义字符
            while (i < n && s[i] != '"' && s[i] != '\\') i++;
            if (i >= n) return null;
            if (s[i] == '"') { string r = s.Substring(start, i - start); i++; return r; }
            sb.Length = 0;
            sb.Append(s, start, i - start);
            while (i < n)
            {
                char c = s[i];
                if (c == '"') { i++; return sb.ToString(); }
                if (c != '\\') { sb.Append(c); i++; continue; }
                if (i + 1 >= n) return null;
                char e = s[i + 1];
                switch (e)
                {
                    case '"': sb.Append('"'); i += 2; break;
                    case '\\': sb.Append('\\'); i += 2; break;
                    case '/': sb.Append('/'); i += 2; break;
                    case 'b': sb.Append('\b'); i += 2; break;
                    case 'f': sb.Append('\f'); i += 2; break;
                    case 'n': sb.Append('\n'); i += 2; break;
                    case 'r': sb.Append('\r'); i += 2; break;
                    case 't': sb.Append('\t'); i += 2; break;
                    case 'u':
                        if (i + 6 > n) return null;
                        int code;
                        if (!int.TryParse(s.Substring(i + 2, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code)) return null;
                        sb.Append((char)code); i += 6; break;
                    default: return null;
                }
            }
            return null;
        }

        /// <summary>把一条缓存写成一行 JSON（省略空字段；「无数据」记录省略 src 与 mv）。</summary>
        private static string SerializeCacheEntry(CacheEntry ce, StringBuilder sb)
        {
            sb.Length = 0;
            sb.Append("{\"p\":"); AppendJsonString(sb, ce.p ?? "");
            sb.Append(",\"t\":").Append(ce.t.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"s\":").Append(ce.s.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"v\":").Append(ce.v.ToString(CultureInfo.InvariantCulture));
            bool none = string.IsNullOrEmpty(ce.src) || ce.src == "none";
            if (!none)
            {
                sb.Append(",\"mv\":").Append(ce.mv.ToString(CultureInfo.InvariantCulture));
                sb.Append(",\"src\":"); AppendJsonString(sb, ce.src);
            }
            if (!string.IsNullOrEmpty(ce.mdl)) { sb.Append(",\"mdl\":"); AppendJsonString(sb, ce.mdl); }
            if (!string.IsNullOrEmpty(ce.pr)) { sb.Append(",\"pr\":"); AppendJsonString(sb, ce.pr); }
            if (!string.IsNullOrEmpty(ce.qq)) { sb.Append(",\"qq\":"); AppendJsonString(sb, ce.qq); }
            sb.Append('}');
            return sb.ToString();
        }

        private static void AppendJsonString(StringBuilder sb, string s)
        {
            sb.Append('"');
            for (int k = 0; k < s.Length; k++)
            {
                char c = s[k];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        // 控制字符、行分隔符（U+2028/2029 会被部分解析器当成换行）与孤立代理项一律转义
                        if (c < 0x20 || c == '\u2028' || c == '\u2029' || char.IsSurrogate(c) && !IsValidSurrogateAt(s, k))
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        private static bool IsValidSurrogateAt(string s, int k)
        {
            char c = s[k];
            if (char.IsHighSurrogate(c)) return k + 1 < s.Length && char.IsLowSurrogate(s[k + 1]);
            if (char.IsLowSurrogate(c)) return k > 0 && char.IsHighSurrogate(s[k - 1]);
            return true;
        }
    }
}

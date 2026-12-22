using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TiefseeFilterApp;

internal static partial class Program
{
    private const int BridgeWebUiPort = 6099;
    private const int DefaultBridgePageSize = 500;
    private const int BridgeMaxForwardDepth = 4;
    private const int BridgeMaxCongestionRounds = 200;
    private const int BridgeRateLimitMaxRetries = 3;

    private static readonly object MacBridgeVerifyLock = new object();
    private static int _lastVerifiedBridgePort;
    private static string _lastVerifiedBridgeSelfUin = "";

    private static int GetMacBridgePageSize()
    {
        if (_devMode && MacQceTestRoot().Length > 0 &&
            int.TryParse(Environment.GetEnvironmentVariable("KOKOMI_QCE_BRIDGE_PAGE_SIZE"), out int custom) &&
            custom is >= 5 and <= 500)
        {
            return custom;
        }
        return DefaultBridgePageSize;
    }

    private static int GetMacBridgeMaxCongestionRounds()
    {
        if (_devMode && MacQceTestRoot().Length > 0 &&
            int.TryParse(Environment.GetEnvironmentVariable("KOKOMI_QCE_BRIDGE_MAX_CONGESTION_ROUNDS"), out int custom) &&
            custom is >= 2 and <= BridgeMaxCongestionRounds)
        {
            return custom;
        }
        return BridgeMaxCongestionRounds;
    }

    private static bool IsValidBridgePortCandidate(int port)
    {
        if (port < 1024 || port > 65535) return false;
        if (port == QcePort || port == BridgeWebUiPort || port == DefaultPort || port == Port) return false;
        if (_devMode && port == MacQcePort) return false;
        return true;
    }

    private static List<int> ReadBridgePortsFromRuntimeLog(QceInfo info)
    {
        var ports = new List<int>();
        if (info == null || string.IsNullOrEmpty(info.Dir)) return ports;
        string logPath = LocalMacQcePath(Path.Combine(info.Dir, "logs", "qce-runtime.log"));
        if (string.IsNullOrEmpty(logPath) || !File.Exists(logPath)) return ports;
        try
        {
            var fi = new FileInfo(logPath);
            if (!fi.Exists || fi.Length == 0 || (fi.Attributes & FileAttributes.ReparsePoint) != 0) return ports;
            const int maxTailBytes = 65536;
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long start = Math.Max(0, fs.Length - maxTailBytes);
            fs.Seek(start, SeekOrigin.Begin);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            string tail = sr.ReadToEnd();
            var lines = tail.Split('\n');
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string line = lines[i];
                if (string.IsNullOrWhiteSpace(line)) continue;
                var m = BridgePortRe.Match(line);
                if (m.Success && int.TryParse(m.Groups[1].Value, out int p) && IsValidBridgePortCandidate(p) && !ports.Contains(p))
                    ports.Add(p);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return ports;
    }

    private static List<int> FindBridgePortsFromLsof(List<MacProcess> qceProcs)
    {
        var ports = new List<int>();
        if (qceProcs == null || qceProcs.Count == 0) return ports;
        try
        {
            string pidArg = string.Join(",", qceProcs.Select(p => p.Pid).Distinct());
            var psi = new ProcessStartInfo("/usr/sbin/lsof")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (string arg in new[] { "-nP", "-a", "-p", pidArg, "-iTCP", "-sTCP:LISTEN", "-Fn" })
                psi.ArgumentList.Add(arg);
            using var proc = Process.Start(psi);
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            if (!proc.WaitForExit(1500))
            {
                try { proc.Kill(); } catch { }
                return ports;
            }
            string stdout = stdoutTask.GetAwaiter().GetResult();
            foreach (string rawLine in stdout.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.Length < 4 || line[0] != 'n') continue;
                string addr = line.Substring(1);
                bool loopback = addr.StartsWith("127.0.0.1:", StringComparison.Ordinal) ||
                                addr.StartsWith("[::1]:", StringComparison.Ordinal) ||
                                addr.StartsWith("localhost:", StringComparison.OrdinalIgnoreCase) ||
                                addr.StartsWith("*:", StringComparison.Ordinal);
                if (!loopback) continue;
                int colon = addr.LastIndexOf(':');
                if (colon <= 0 || colon >= addr.Length - 1) continue;
                if (int.TryParse(addr.Substring(colon + 1), out int port) &&
                    IsValidBridgePortCandidate(port) && !ports.Contains(port))
                {
                    ports.Add(port);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception) { }
        return ports;
    }

    private static List<int> CollectBridgePortCandidates(QceInfo info, List<MacProcess> qceProcs, string expectedSelfUin)
    {
        var candidates = new List<int>();
        void AddCand(int p)
        {
            if (IsValidBridgePortCandidate(p) && !candidates.Contains(p))
                candidates.Add(p);
        }

        if (_devMode)
        {
            if (MacQceTestRoot().Length == 0 || MacQcePort == 0) return candidates;
            var telemetry = GetMacLauncherTelemetry();
            AddCand(telemetry.BridgePort);
            foreach (int p in ReadBridgePortsFromRuntimeLog(info)) AddCand(p);
            if (int.TryParse(Environment.GetEnvironmentVariable("KOKOMI_QCE_TEST_BRIDGE_PORT"), out int envPort))
                AddCand(envPort);
            lock (MacBridgeVerifyLock)
            {
                if (_lastVerifiedBridgePort > 0 && string.Equals(_lastVerifiedBridgeSelfUin, expectedSelfUin, StringComparison.Ordinal))
                    AddCand(_lastVerifiedBridgePort);
            }
            foreach (int p in FindBridgePortsFromLsof(qceProcs)) AddCand(p);
            return candidates;
        }

        var prodTelemetry = GetMacLauncherTelemetry();
        AddCand(prodTelemetry.BridgePort);
        foreach (int p in ReadBridgePortsFromRuntimeLog(info)) AddCand(p);
        lock (MacBridgeVerifyLock)
        {
            if (_lastVerifiedBridgePort > 0 && string.Equals(_lastVerifiedBridgeSelfUin, expectedSelfUin, StringComparison.Ordinal))
                AddCand(_lastVerifiedBridgePort);
        }
        foreach (int p in FindBridgePortsFromLsof(qceProcs)) AddCand(p);
        return candidates;
    }

    private static readonly HttpClient BridgeHttpClient = new HttpClient(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        MaxConnectionsPerServer = 8
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private static HttpResponseMessage SendBridgeRawRequest(string method, int port, string path, byte[] bodyBytes, int timeoutMs)
    {
        using var req = new HttpRequestMessage(new HttpMethod(method), "http://127.0.0.1:" + port + path);
        req.Version = HttpVersion.Version11;
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (bodyBytes != null)
        {
            var content = new ByteArrayContent(bodyBytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            req.Content = content;
        }
        using var cts = new CancellationTokenSource(Math.Max(1, timeoutMs));
        try
        {
            return BridgeHttpClient.Send(req, HttpCompletionOption.ResponseContentRead, cts.Token);
        }
        catch (HttpRequestException ex)
        {
            throw new IOException("桥接 HTTP 请求失败：" + ex.Message, ex);
        }
        catch (TaskCanceledException ex)
        {
            throw new IOException("桥接 HTTP 请求超时：" + ex.Message, ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new IOException("桥接 HTTP 请求取消：" + ex.Message, ex);
        }
    }

    private static bool TryGetBridgeHealthz(int port, int timeoutMs, out string err)
    {
        err = "";
        int maxAttempts = timeoutMs >= 2000 ? 2 : 1;
        int perAttemptMs = timeoutMs >= 2000 ? Math.Min(2500, timeoutMs) : Math.Min(1200, timeoutMs);
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                using var resp = SendBridgeRawRequest("GET", port, "/healthz", null, perAttemptMs);
                int code = (int)resp.StatusCode;
                if (code < 200 || code >= 300)
                {
                    err = "healthz 返回 HTTP " + code;
                    return false;
                }
                using var stream = resp.Content != null ? resp.Content.ReadAsStream() : Stream.Null;
                using var sr = new StreamReader(stream, Encoding.UTF8);
                string body = sr.ReadToEnd();
                using var doc = JsonDocument.Parse(body.TrimStart('\uFEFF'));
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("ok", out var okEl) &&
                    okEl.ValueKind == JsonValueKind.True)
                {
                    return true;
                }
                err = "healthz 响应未确认 ok=true";
                return false;
            }
            catch (Exception ex) when (ex is IOException or WebException or JsonException or ObjectDisposedException)
            {
                err = "healthz 探测失败：" + ex.Message;
                bool isTransientTimeout = ex.InnerException is TaskCanceledException or OperationCanceledException;
                if (attempt + 1 < maxAttempts && isTransientTimeout)
                {
                    Thread.Sleep(250);
                    continue;
                }
                return false;
            }
        }
        return false;
    }

    private static string ExtractJsonStringOrNumber(JsonElement el)
    {
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString() ?? "",
            JsonValueKind.Number => el.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => ""
        };
    }

    private static bool TryExtractJsonInt64(JsonElement el, out long value)
    {
        value = 0;
        if (el.ValueKind == JsonValueKind.Number) return el.TryGetInt64(out value);
        if (el.ValueKind == JsonValueKind.String)
            return long.TryParse((el.GetString() ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        return false;
    }

    private sealed class BridgeRpcResponse : IDisposable
    {
        public bool Ok;
        public string Error = "";
        public JsonDocument Doc;
        public JsonElement Result;
        public bool HasResult;

        public void Dispose()
        {
            Doc?.Dispose();
        }
    }

    private static BridgeRpcResponse CallBridgeRpc(int port, string method, object[] paramsList, int timeoutMs)
    {
        var payload = new Dictionary<string, object>
        {
            { "method", method },
            { "params", paramsList ?? Array.Empty<object>() }
        };
        byte[] bodyBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        using var resp = SendBridgeRawRequest("POST", port, "/rpc", bodyBytes, timeoutMs);
        int httpCode = (int)resp.StatusCode;
        using var stream = resp.Content != null ? resp.Content.ReadAsStream() : Stream.Null;
        using var sr = new StreamReader(stream, Encoding.UTF8);
        string raw = sr.ReadToEnd();
        if (httpCode < 200 || httpCode >= 300)
            throw new IOException("桥接 RPC HTTP " + httpCode + "（" + method + "）");
        var doc = JsonDocument.Parse(raw.TrimStart('\uFEFF'));
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            doc.Dispose();
            throw new InvalidDataException("桥接 RPC 响应非 JSON 对象");
        }
        bool ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
        string err = "";
        if (root.TryGetProperty("error", out var errEl))
        {
            if (errEl.ValueKind == JsonValueKind.String) err = errEl.GetString() ?? "";
            else if (errEl.ValueKind == JsonValueKind.Object && errEl.TryGetProperty("message", out var msgEl))
                err = ExtractJsonStringOrNumber(msgEl);
            else err = errEl.GetRawText();
        }
        var res = new BridgeRpcResponse { Ok = ok, Error = err, Doc = doc };
        if (root.TryGetProperty("result", out var resultEl))
        {
            res.Result = resultEl;
            res.HasResult = true;
        }
        return res;
    }

    private static bool VerifyBridgePortCandidate(
        int port,
        Dictionary<int, MacProcess> trustedByPid,
        string expectedSelfUin,
        int timeoutMs,
        out string reason)
    {
        reason = "";
        if (!IsValidBridgePortCandidate(port))
        {
            reason = "端口不在允许范围内";
            return false;
        }
        if (trustedByPid == null || trustedByPid.Count == 0)
        {
            reason = "未检测到活跃的 QCE 进程";
            return false;
        }
        var ownerPids = NativeMethods.GetTcpOwnerPids(port);
        if (ownerPids.Count == 0)
        {
            reason = "端口未监听或无法确认进程归属";
            return false;
        }
        foreach (int pid in ownerPids)
        {
            if (!trustedByPid.TryGetValue(pid, out var proc) || !IsSameMacProcessAlive(proc))
            {
                reason = "端口监听进程不属于当前信任的 QCE 实例";
                return false;
            }
        }
        if (!TryGetBridgeHealthz(port, timeoutMs, out string healthErr))
        {
            reason = healthErr;
            return false;
        }
        if (string.IsNullOrEmpty(expectedSelfUin) || !PureQqRe.IsMatch(expectedSelfUin))
        {
            reason = "当前在线 QQ 账号未知，无法核验桥接账号一致性";
            return false;
        }
        try
        {
            using var selfResp = CallBridgeRpc(port, "Core.selfInfo", Array.Empty<object>(), Math.Min(1500, timeoutMs));
            if (!selfResp.Ok || !selfResp.HasResult || selfResp.Result.ValueKind != JsonValueKind.Object)
            {
                reason = "Core.selfInfo 调用失败" + (selfResp.Error.Length > 0 ? "：" + selfResp.Error : "");
                return false;
            }
            string bridgeUin = "";
            foreach (string key in new[] { "uin", "selfUin", "account" })
            {
                if (selfResp.Result.TryGetProperty(key, out var uinEl))
                {
                    string cand = ExtractJsonStringOrNumber(uinEl).Trim();
                    if (PureQqRe.IsMatch(cand)) { bridgeUin = cand; break; }
                }
            }
            if (!string.Equals(bridgeUin, expectedSelfUin, StringComparison.Ordinal))
            {
                reason = "桥接登录账号与当前在线账号不一致";
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or WebException or JsonException or InvalidDataException)
        {
            reason = "Core.selfInfo 核验异常：" + ex.Message;
            return false;
        }
    }

    private static bool DiscoverAndVerifyMacQceBridge(
        string expectedSelfUin,
        int timeoutMs,
        out int bridgePort,
        out string rejectReason)
    {
        bridgePort = 0;
        rejectReason = "";
        var info = DetectQce(_config.qce_dir);
        if (!info.Exists || info.Edition != "macos" || string.IsNullOrEmpty(info.Dir))
        {
            rejectReason = "QCE 目录未配置或无效";
            return false;
        }
        if (_devMode && (MacQceTestRoot().Length == 0 || MacQcePort == 0))
        {
            rejectReason = "测试环境未启用受控 QCE 端口";
            return false;
        }
        if (string.IsNullOrEmpty(expectedSelfUin) || !PureQqRe.IsMatch(expectedSelfUin))
        {
            rejectReason = "QCE 未报告有效在线账号";
            return false;
        }

        var snapshot = MacQceProcessSnapshot();
        var qceProcs = MacQceProcesses(info, snapshot);
        if (qceProcs.Count == 0)
        {
            lock (MacBridgeVerifyLock)
            {
                _lastVerifiedBridgePort = 0;
                _lastVerifiedBridgeSelfUin = "";
            }
            rejectReason = "未检测到活跃的 QCE 进程";
            return false;
        }

        var trustedByPid = new Dictionary<int, MacProcess>();
        foreach (var proc in qceProcs) trustedByPid[proc.Pid] = proc;

        var candidates = CollectBridgePortCandidates(info, qceProcs, expectedSelfUin);
        if (candidates.Count == 0)
        {
            rejectReason = "未发现可用的 QCE 桥接监听端口";
            return false;
        }

        string lastReason = "";
        foreach (int cand in candidates)
        {
            if (VerifyBridgePortCandidate(cand, trustedByPid, expectedSelfUin, timeoutMs, out string candReason))
            {
                lock (MacBridgeVerifyLock)
                {
                    _lastVerifiedBridgePort = cand;
                    _lastVerifiedBridgeSelfUin = expectedSelfUin;
                }
                bridgePort = cand;
                rejectReason = "";
                return true;
            }
            if (!string.IsNullOrEmpty(candReason)) lastReason = candReason;
        }

        lock (MacBridgeVerifyLock)
        {
            _lastVerifiedBridgePort = 0;
            _lastVerifiedBridgeSelfUin = "";
        }
        rejectReason = lastReason.Length > 0 ? lastReason : "QCE 桥接核验未通过";
        return false;
    }

    private static void ProbeMacQceBridgeStatus(string onlineSelfUin, int telemetryPort, out bool bridgeReady, out int statusBridgePort)
    {
        bridgeReady = false;
        statusBridgePort = telemetryPort;
        if (!string.IsNullOrEmpty(onlineSelfUin) && PureQqRe.IsMatch(onlineSelfUin))
        {
            if (DiscoverAndVerifyMacQceBridge(onlineSelfUin, 800, out int verifiedPort, out _))
            {
                bridgeReady = true;
                statusBridgePort = verifiedPort;
            }
        }
    }

    private static bool IsMethodNotFoundRpcError(string err)
    {
        if (string.IsNullOrEmpty(err)) return false;
        return err.Contains("unknown", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("no such", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("does not exist", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("unsupported", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("not implemented", StringComparison.OrdinalIgnoreCase);
    }

    private static BridgeRpcResponse CallBridgeRpcWithAlias(
        int port,
        ref string chosenMethod,
        string primaryMethod,
        string fallbackMethod,
        object[] paramsList,
        int timeoutMs)
    {
        string first = !string.IsNullOrEmpty(chosenMethod) ? chosenMethod : primaryMethod;
        var resp = CallBridgeRpc(port, first, paramsList, timeoutMs);
        if (!resp.Ok && string.IsNullOrEmpty(chosenMethod) && !string.IsNullOrEmpty(fallbackMethod) && IsMethodNotFoundRpcError(resp.Error))
        {
            resp.Dispose();
            var second = CallBridgeRpc(port, fallbackMethod, paramsList, timeoutMs);
            if (second.Ok || !IsMethodNotFoundRpcError(second.Error))
                chosenMethod = fallbackMethod;
            return second;
        }
        if (resp.Ok && string.IsNullOrEmpty(chosenMethod))
            chosenMethod = first;
        return resp;
    }

    private static bool TryUnwrapBridgeMsgQueryResult(
        BridgeRpcResponse rpcResp,
        out int errCode,
        out string errMsg,
        out List<JsonElement> msgList)
    {
        errCode = 0;
        errMsg = "";
        msgList = new List<JsonElement>();
        if (rpcResp == null || !rpcResp.Ok)
        {
            errCode = -1;
            errMsg = rpcResp?.Error ?? "RPC 返回失败";
            return false;
        }
        if (!rpcResp.HasResult || rpcResp.Result.ValueKind == JsonValueKind.Null)
            return true;

        JsonElement container = rpcResp.Result;
        if (container.ValueKind == JsonValueKind.Object &&
            !container.TryGetProperty("msgList", out _) &&
            !container.TryGetProperty("messages", out _) &&
            !container.TryGetProperty("list", out _) &&
            container.TryGetProperty("data", out var dataEl) &&
            (dataEl.ValueKind == JsonValueKind.Object || dataEl.ValueKind == JsonValueKind.Array))
        {
            if (container.TryGetProperty("result", out var outerRc) && TryExtractJsonInt64(outerRc, out long orc) && orc != 0)
            {
                errCode = (int)orc;
                if (container.TryGetProperty("errMsg", out var em)) errMsg = ExtractJsonStringOrNumber(em);
                else if (container.TryGetProperty("message", out var mm)) errMsg = ExtractJsonStringOrNumber(mm);
                return false;
            }
            if (container.TryGetProperty("errCode", out var outerEc) && TryExtractJsonInt64(outerEc, out long oec) && oec != 0)
            {
                errCode = (int)oec;
                if (container.TryGetProperty("errMsg", out var em)) errMsg = ExtractJsonStringOrNumber(em);
                else if (container.TryGetProperty("message", out var mm)) errMsg = ExtractJsonStringOrNumber(mm);
                return false;
            }
            container = dataEl;
        }

        if (container.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in container.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object) msgList.Add(item);
            return true;
        }
        if (container.ValueKind != JsonValueKind.Object)
        {
            errCode = -1;
            errMsg = "桥接 msgList 结构无效";
            return false;
        }

        foreach (string codeProp in new[] { "result", "errCode" })
        {
            if (container.TryGetProperty(codeProp, out var codeEl) && TryExtractJsonInt64(codeEl, out long cval) && cval != 0)
            {
                errCode = (int)cval;
                foreach (string mProp in new[] { "errMsg", "message", "msg" })
                {
                    if (container.TryGetProperty(mProp, out var mEl))
                    {
                        errMsg = ExtractJsonStringOrNumber(mEl);
                        if (errMsg.Length > 0) break;
                    }
                }
                return false;
            }
        }

        foreach (string arrProp in new[] { "msgList", "messages", "list" })
        {
            if (container.TryGetProperty(arrProp, out var arrEl) && arrEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arrEl.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object) msgList.Add(item);
                return true;
            }
        }
        return true;
    }

    private static string GetJsonPropStr(JsonElement obj, params string[] names)
    {
        if (obj.ValueKind != JsonValueKind.Object) return "";
        foreach (string name in names)
        {
            if (obj.TryGetProperty(name, out var val))
            {
                string s = ExtractJsonStringOrNumber(val);
                if (!string.IsNullOrEmpty(s)) return s;
            }
        }
        return "";
    }

    private static long GetRawMsgTime(JsonElement msg)
    {
        string tsRaw = GetJsonPropStr(msg, "msgTime", "timestamp");
        string timeStr = GetJsonPropStr(msg, "time");
        return ParseTimestampOrTime(tsRaw, timeStr);
    }

    private static long GetRawMsgSeq(JsonElement msg)
    {
        string s = GetJsonPropStr(msg, "msgSeq", "seq");
        return long.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) && v > 0 ? v : 0;
    }

    private static string GetRawMsgId(JsonElement msg)
    {
        return GetJsonPropStr(msg, "msgId", "id").Trim();
    }

    private static long ResolveRawMsgSenderUin(JsonElement msg, QceTarget target, string selfUin)
    {
        string direct = GetJsonPropStr(msg, "senderUin", "sender_uin");
        if (long.TryParse(direct.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long uin) && uin > 0)
            return uin;
        if (msg.TryGetProperty("sender", out var senderEl) && senderEl.ValueKind == JsonValueKind.Object)
        {
            string su = GetJsonPropStr(senderEl, "uin");
            if (long.TryParse(su.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long suin) && suin > 0)
                return suin;
        }
        string suid = GetJsonPropStr(msg, "senderUid");
        if (PureQqRe.IsMatch(suid) && long.TryParse(suid, out long uidNum) && uidNum > 0)
            return uidNum;
        if (target != null && target.IsFriend && !string.IsNullOrEmpty(suid) &&
            string.Equals(suid, target.PeerUid, StringComparison.Ordinal) &&
            PureQqRe.IsMatch(target.PeerUin) && long.TryParse(target.PeerUin, out long pUin))
        {
            return pUin;
        }
        return 0;
    }

    private static JsonElement? MatchReplyRecord(JsonElement msg, JsonElement replyEl)
    {
        if (!msg.TryGetProperty("records", out var recordsEl) || recordsEl.ValueKind != JsonValueKind.Array)
            return null;
        string sourceId = GetJsonPropStr(replyEl, "sourceMsgIdInRecords");
        string replayId = GetJsonPropStr(replyEl, "replayMsgId", "replyMsgId");
        JsonElement? singleFallback = null;
        int count = 0;
        foreach (var rec in recordsEl.EnumerateArray())
        {
            if (rec.ValueKind != JsonValueKind.Object) continue;
            count++;
            if (count == 1) singleFallback = rec;
            string recId = GetRawMsgId(rec);
            if (!string.IsNullOrEmpty(sourceId) && string.Equals(recId, sourceId, StringComparison.Ordinal))
                return rec;
            if (!string.IsNullOrEmpty(replayId) && string.Equals(recId, replayId, StringComparison.Ordinal))
                return rec;
        }
        return count == 1 ? singleFallback : null;
    }

    private static bool TryExtractBridgeElementMedia(
        JsonElement el,
        out string md5,
        out long fileSize,
        out string fileExt,
        out bool matched)
    {
        md5 = "";
        fileSize = 0;
        fileExt = "";
        matched = false;

        if (el.TryGetProperty("picElement", out var picEl) && picEl.ValueKind == JsonValueKind.Object)
        {
            matched = true;
            md5 = ResolveImageMd5(
                GetJsonPropStr(picEl, "fileName", "filename", "name"), "",
                GetJsonPropStr(picEl, "md5HexStr", "originImageMd5", "md5"),
                GetJsonPropStr(picEl, "fileSize", "file_size", "size"),
                false, out _, out _);
            return md5.Length == 32;
        }
        if (el.TryGetProperty("fileElement", out var fileEl) && fileEl.ValueKind == JsonValueKind.Object)
        {
            matched = true;
            md5 = ResolveImageMd5(
                GetJsonPropStr(fileEl, "fileName", "filename", "name"),
                GetJsonPropStr(fileEl, "mimeType", "mime"),
                GetJsonPropStr(fileEl, "fileMd5", "md5", "file_md5"),
                GetJsonPropStr(fileEl, "fileSize", "file_size", "size"),
                true, out fileSize, out fileExt);
            return md5.Length == 32;
        }
        string type = GetJsonPropStr(el, "type");
        if (type.Equals("image", StringComparison.OrdinalIgnoreCase) || type.Equals("file", StringComparison.OrdinalIgnoreCase))
        {
            matched = true;
            bool isFile = type.Equals("file", StringComparison.OrdinalIgnoreCase);
            var dataEl = el.TryGetProperty("data", out var pd) && pd.ValueKind == JsonValueKind.Object ? pd : el;
            md5 = ResolveImageMd5(
                GetJsonPropStr(dataEl, "filename", "fileName", "name"),
                GetJsonPropStr(dataEl, "mimeType", "mime"),
                GetJsonPropStr(dataEl, "md5", "fileMd5", "file_md5"),
                GetJsonPropStr(dataEl, "fileSize", "file_size", "size"),
                isFile, out fileSize, out fileExt);
            return md5.Length == 32;
        }
        return false;
    }

    private static void ExtractRawNtqqMessageToSourceImport(
        SourceImport ctx,
        QceTarget target,
        int bridgePort,
        Dictionary<string, object> peerObj,
        JsonElement msg,
        long forwarder,
        string rootMsgId,
        string outerMsgId,
        int depth,
        string parentElemPath,
        string selfUinStr,
        ref string multiMsgMethod)
    {
        if (ctx == null || msg.ValueKind != JsonValueKind.Object || depth > BridgeMaxForwardDepth) return;
        long uin = ResolveRawMsgSenderUin(msg, target, selfUinStr);
        if (uin <= 0) return;

        long t = GetRawMsgTime(msg);
        string rawId = GetRawMsgId(msg);
        if (string.IsNullOrEmpty(rawId) && forwarder == 0)
            rawId = "anon-" + uin.ToString(CultureInfo.InvariantCulture) + "-" + t.ToString(CultureInfo.InvariantCulture) + "-" + (++ctx.MsgSeq).ToString(CultureInfo.InvariantCulture);
        string msgId = (outerMsgId != null ? outerMsgId + "/" : "") + rawId;
        RecordVisitedMsgId(ctx, rawId, msgId);
        if (forwarder == 0) { ctx.Messages++; ctx.ValidMessages++; }

        string nick = GetJsonPropStr(msg, "sendNickName");
        string cardOrName = FirstNonEmpty(GetJsonPropStr(msg, "sendMemberName"), GetJsonPropStr(msg, "sendRemarkName"));
        if (msg.TryGetProperty("sender", out var senderEl) && senderEl.ValueKind == JsonValueKind.Object)
        {
            if (string.IsNullOrEmpty(nick)) nick = GetJsonPropStr(senderEl, "nickname", "nick");
            if (string.IsNullOrEmpty(cardOrName)) cardOrName = GetJsonPropStr(senderEl, "name");
        }
        SourceImportAddPerson(ctx, uin, cardOrName, nick, t, nick.Length == 0);

        long selfUin = ctx.SelfUin;
        if (long.TryParse(GetJsonPropStr(msg, "selfUin", "self_uin"), out long msgSelf) && msgSelf > 0)
            selfUin = msgSelf;

        JsonElement elementsEl = default;
        bool hasElements = msg.TryGetProperty("elements", out elementsEl) && elementsEl.ValueKind == JsonValueKind.Array;
        if (!hasElements && msg.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.Object)
            hasElements = contentEl.TryGetProperty("elements", out elementsEl) && elementsEl.ValueKind == JsonValueKind.Array;

        if (hasElements)
        {
            int idx = -1;
            foreach (var el in elementsEl.EnumerateArray())
            {
                idx++;
                if (el.ValueKind != JsonValueKind.Object) continue;
                string elemPath = string.IsNullOrEmpty(parentElemPath)
                    ? "e" + idx.ToString(CultureInfo.InvariantCulture)
                    : parentElemPath + "/e" + idx.ToString(CultureInfo.InvariantCulture);

                // 1) Raw NTQQ picElement / 2) Raw NTQQ fileElement
                if ((el.TryGetProperty("picElement", out var pEl) && pEl.ValueKind == JsonValueKind.Object) ||
                    (el.TryGetProperty("fileElement", out var fEl) && fEl.ValueKind == JsonValueKind.Object))
                {
                    if (TryExtractBridgeElementMedia(el, out string elMd5, out long elSize, out string elExt, out _))
                        AddSighting(ctx, elMd5, uin, t, forwarder > 0 ? 'f' : 'd', forwarder, msgId, elSize, elExt, selfUin, elemPath);
                    continue;
                }

                // 3) Raw NTQQ replyElement
                if (el.TryGetProperty("replyElement", out var replyEl) && replyEl.ValueKind == JsonValueKind.Object)
                {
                    var quotedRec = MatchReplyRecord(msg, replyEl);
                    if (quotedRec.HasValue)
                    {
                        var rec = quotedRec.Value;
                        long orig = ResolveRawMsgSenderUin(rec, target, selfUinStr);
                        if (orig > 0)
                        {
                            long origTime = GetRawMsgTime(rec);
                            if (origTime == 0)
                            {
                                string rTime = GetJsonPropStr(replyEl, "replyMsgTime");
                                origTime = ParseTimestampOrTime(rTime, "");
                            }
                            string origNick = FirstNonEmpty(
                                GetJsonPropStr(rec, "sendNickName"),
                                GetJsonPropStr(rec, "sendMemberName"),
                                GetJsonPropStr(replyEl, "senderName"));
                            SourceImportAddPerson(ctx, orig, origNick, GetJsonPropStr(rec, "sendNickName"), origTime, true);

                            if (rec.TryGetProperty("elements", out var recEls) && recEls.ValueKind == JsonValueKind.Array)
                            {
                                int pIdx = -1;
                                foreach (var pe in recEls.EnumerateArray())
                                {
                                    pIdx++;
                                    if (pe.ValueKind != JsonValueKind.Object) continue;
                                    if (TryExtractBridgeElementMedia(pe, out string qMd5, out long qSize, out string qExt, out _))
                                        AddSighting(ctx, qMd5, orig, origTime, 'q', uin, msgId, qSize, qExt, selfUin, elemPath + "/p" + pIdx.ToString(CultureInfo.InvariantCulture));
                                }
                            }
                        }
                    }
                    continue;
                }

                // 4) Raw NTQQ multiForwardMsgElement -> expand via getMultiMsg (bounded depth <= 4)
                if (el.TryGetProperty("multiForwardMsgElement", out var mfEl) && mfEl.ValueKind == JsonValueKind.Object)
                {
                    if (depth < BridgeMaxForwardDepth && bridgePort > 0 && peerObj != null &&
                        !string.IsNullOrEmpty(rootMsgId) && !string.IsNullOrEmpty(rawId))
                    {
                        try
                        {
                            using var fwdResp = CallBridgeRpcWithAlias(
                                bridgePort, ref multiMsgMethod,
                                "MsgService.getMultiMsg", "MsgApi.getMultiMsg",
                                new object[] { peerObj, rootMsgId, rawId }, 2500);
                            if (TryUnwrapBridgeMsgQueryResult(fwdResp, out int fwdErrCode, out string fwdErrMsg, out var innerMsgs))
                            {
                                if (innerMsgs.Count > 0)
                                {
                                    long fwd = forwarder > 0 ? forwarder : uin;
                                    for (int j = 0; j < innerMsgs.Count; j++)
                                    {
                                        ExtractRawNtqqMessageToSourceImport(
                                            ctx, target, bridgePort, peerObj, innerMsgs[j], fwd,
                                            rootMsgId, msgId, depth + 1,
                                            elemPath + "/m" + j.ToString(CultureInfo.InvariantCulture),
                                            selfUinStr, ref multiMsgMethod);
                                    }
                                }
                            }
                            else if (IsQceRetryLimitError(fwdErrMsg) || fwdErrCode == 2004007)
                            {
                                throw new BridgeDropException("合并转发展开触发桥接限流（" + fwdErrMsg + "）");
                            }
                            else
                            {
                                throw new BridgeDropException("合并转发展开失败（" + fwdErrCode + "）：" + fwdErrMsg);
                            }
                        }
                        catch (Exception ex)
                        {
                            if (ex is BridgeDropException) throw;
                            if (ex is IOException || ex is WebException || ex is JsonException || ex is InvalidDataException)
                                throw new BridgeDropException("合并转发展开桥接中断：" + ex.Message);
                            throw new BridgeDropException("合并转发展开异常（" + ex.GetType().Name + "）：" + ex.Message);
                        }
                    }
                    continue;
                }

                // 5) Already-formatted QCE element fallback inside bridge responses
                string type = GetJsonPropStr(el, "type");
                if (type.Length == 0 || !el.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.Object)
                    continue;

                if (type.Equals("reply", StringComparison.OrdinalIgnoreCase))
                {
                    long.TryParse(GetJsonPropStr(dataEl, "senderUin"), out long orig);
                    long origTime = ParseTimestampOrTime(GetJsonPropStr(dataEl, "timestamp"), GetJsonPropStr(dataEl, "time"));
                    if (orig > 0) SourceImportAddPerson(ctx, orig, GetJsonPropStr(dataEl, "senderName"), "", origTime, true);
                    if (orig > 0 && dataEl.TryGetProperty("previewElements", out var pesEl) && pesEl.ValueKind == JsonValueKind.Array)
                    {
                        int j = -1;
                        foreach (var pe in pesEl.EnumerateArray())
                        {
                            j++;
                            if (pe.ValueKind != JsonValueKind.Object) continue;
                            if (TryExtractBridgeElementMedia(pe, out string md5, out long psize, out string pext, out _))
                                AddSighting(ctx, md5, orig, origTime, 'q', uin, msgId, psize, pext, selfUin, elemPath + "/p" + j.ToString(CultureInfo.InvariantCulture));
                        }
                    }
                }
                else if (type.Equals("forward", StringComparison.OrdinalIgnoreCase))
                {
                    if (dataEl.TryGetProperty("messages", out var innerEl) && innerEl.ValueKind == JsonValueKind.Array)
                    {
                        long fwd = forwarder > 0 ? forwarder : uin;
                        int j = -1;
                        foreach (var innerMsg in innerEl.EnumerateArray())
                        {
                            j++;
                            ExtractRawNtqqMessageToSourceImport(
                                ctx, target, bridgePort, peerObj, innerMsg, fwd,
                                rootMsgId, msgId, depth + 1,
                                elemPath + "/m" + j.ToString(CultureInfo.InvariantCulture),
                                selfUinStr, ref multiMsgMethod);
                        }
                    }
                }
                else if (type.Equals("image", StringComparison.OrdinalIgnoreCase) || type.Equals("file", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryExtractBridgeElementMedia(el, out string md5, out long fsize, out string fext, out _))
                        AddSighting(ctx, md5, uin, t, forwarder > 0 ? 'f' : 'd', forwarder, msgId, fsize, fext, selfUin, elemPath);
                }
            }
        }
    }

    private static SourceImport CreateBridgeBatchImport(QceTarget target, string selfUin)
    {
        var ctx = new SourceImport
        {
            IsGroup = !target.IsFriend,
            GroupName = target.Name ?? ""
        };
        if (!target.IsFriend)
        {
            if (long.TryParse(target.PeerUid, out long g) && g > 0) ctx.Group = g;
        }
        else
        {
            string rawUin = FirstNonEmpty(target.PeerUin, PureQqRe.IsMatch(target.ConfigKey) ? target.ConfigKey : "");
            if (long.TryParse(rawUin, out long p) && p >= 2) ctx.Group = -p;
            else if (!string.IsNullOrEmpty(target.PeerUid)) ctx.Group = DmPeerHashId(target.PeerUid);
        }
        SourceImportSetSelfUin(ctx, selfUin);
        return ctx;
    }

    private sealed class BridgeDropException : IOException
    {
        public BridgeDropException(string message) : base(message) { }
    }

    private static void MergeBridgeExtractedToBatch(Dictionary<string, string> extracted)
    {
        if (extracted == null || extracted.Count == 0) return;
        lock (_qceSyncLock)
        {
            if (_qceBatchQqMap == null)
                _qceBatchQqMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in extracted)
                _qceBatchQqMap[kv.Key] = kv.Value;
            _qceBatchFiles++;
        }
    }

    private static bool TryCommitBridgeBatch(
        SourceImport batchCtx,
        QceExportStateData state,
        QceTarget target,
        ChunkRunProgress cp,
        long batchStart,
        long batchEnd,
        int pageMessages,
        long minSeqSeen,
        long maxSeqSeen,
        RecleanseStaging recleanseStaging)
    {
        if (recleanseStaging != null)
        {
            recleanseStaging.Append(batchCtx);
        }
        else
        {
            var batchExtracted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            CommitSourceImport(batchCtx, "bridge://" + (target.IsFriend ? "friend/" : "group/") + target.StateKey, batchExtracted);
            if (SourcePendingRowCount() > 0)
            {
                cp.HadFailure = true;
                cp.FatalErr = "来源档案写入磁盘失败（image_sources.tsv 可能被占用）";
                return false;
            }
            MergeBridgeExtractedToBatch(batchExtracted);
            cp.BridgeCommitted = true;
        }

        cp.ChunksSucceeded++;
        cp.SessionMsgs += pageMessages;
        cp.TotalMsgs += pageMessages;

        if (maxSeqSeen > cp.LatestSeq) cp.LatestSeq = maxSeqSeen;
        if (minSeqSeen > 0 && (cp.EarliestSeq == 0 || minSeqSeen < cp.EarliestSeq)) cp.EarliestSeq = minSeqSeen;

        if (batchEnd > batchStart)
        {
            if (cp.ContiguousBase > 0)
            {
                if (batchStart > cp.ContiguousBase)
                {
                    cp.PendingGapStart = cp.ActiveWindowStart;
                    cp.PendingGapEnd = batchStart;
                    if (batchEnd > cp.PendingTailEnd) cp.PendingTailEnd = batchEnd;
                }
                else
                {
                    long promoted = Math.Max(batchEnd, cp.PendingTailEnd);
                    if (promoted > cp.LatestDone) cp.LatestDone = promoted;
                    if (cp.HasPendingGap) cp.GapClearedThisRun = true;
                    cp.PendingGapStart = 0;
                    cp.PendingGapEnd = 0;
                    cp.PendingTailEnd = 0;
                    if (batchStart > 0 && (cp.EarliestDone == 0 || batchStart < cp.EarliestDone)) cp.EarliestDone = batchStart;
                }
            }
            else
            {
                if (batchStart > 0 && (cp.EarliestDone == 0 || batchStart < cp.EarliestDone)) cp.EarliestDone = batchStart;
                if (batchEnd > cp.LatestDone && !cp.HasPendingGap) cp.LatestDone = batchEnd;
            }
        }
        cp.LastExport = UnixNow();
        if (recleanseStaging == null)
            SaveTargetCheckpoint(state, target, cp, false, cp.ActiveMidRunError ?? "");
        return true;
    }

    private static BridgeRpcResponse InvokeBridgeWithRetry(
        int port,
        ref string chosenMethod,
        string primaryMethod,
        string fallbackMethod,
        object[] paramsList,
        int timeoutMs,
        QceJob job,
        out int errCode,
        out string errMsg,
        out List<JsonElement> msgList)
    {
        for (int attempt = 0; attempt <= BridgeRateLimitMaxRetries; attempt++)
        {
            if (job.Cancel)
            {
                errCode = 0; errMsg = ""; msgList = new List<JsonElement>();
                return null;
            }
            BridgeRpcResponse resp;
            try
            {
                resp = CallBridgeRpcWithAlias(port, ref chosenMethod, primaryMethod, fallbackMethod, paramsList, timeoutMs);
            }
            catch (Exception ex) when (ex is IOException or WebException or JsonException or InvalidDataException)
            {
                throw new BridgeDropException("桥接通信失败：" + ex.Message);
            }
            if (TryUnwrapBridgeMsgQueryResult(resp, out errCode, out errMsg, out msgList))
                return resp;
            resp.Dispose();
            if (IsQceRetryLimitError(errMsg) || errCode == 2004007)
            {
                if (attempt < BridgeRateLimitMaxRetries)
                {
                    Thread.Sleep(_devMode ? 50 * (attempt + 1) : 1500 * (attempt + 1));
                    continue;
                }
                throw new BridgeDropException("桥接触发限流（" + errMsg + "）");
            }
            if (IsQceNoMoreMsgError(errMsg) || errCode == 2004000)
            {
                errCode = 2004000;
                msgList = new List<JsonElement>();
                return null;
            }
            throw new BridgeDropException("桥接查询返回错误（" + errCode + "）：" + errMsg);
        }
        throw new BridgeDropException("桥接查询重试超限");
    }

    private sealed class BridgePullSession
    {
        public QceJob Job;
        public QceTarget Target;
        public int BridgePort;
        public Dictionary<string, object> PeerObj;
        public QceExportStateData State;
        public ChunkRunProgress Cp;
        public long RangeStart;
        public long RangeEnd;
        public int PageSize;
        public RecleanseStaging RecleanseStaging;
        public readonly HashSet<string> SeenMsgIds = new HashSet<string>(StringComparer.Ordinal);
        public string LatestMethod = "";
        public string SeqMethod = "";
        public string HistoryMethod = "";
        public string MultiMsgMethod = "";
        public long CoveredHighBoundary;
        public long OldestCommittedTime;
        public string OldestSeenMsgId = "";
    }

    private struct BridgePageStats
    {
        public long MinSeq;
        public long MaxSeq;
        public long MinTime;
        public long MaxTime;
        public string OldestMsgId;
        public int RawCount;
        public int NewCount;
        public bool StoppedAtWatermark;
    }

    private static bool TryRunMacQceBridgeWindow(
        QceJob job,
        QceTarget target,
        QceExportStateData state,
        ChunkRunProgress cp,
        long rangeStart,
        long rangeEnd,
        RecleanseStaging recleanseStaging,
        out long resumeFallbackEnd,
        out string fallbackReason)
    {
        resumeFallbackEnd = rangeEnd;
        fallbackReason = "";
        if (!DiscoverAndVerifyMacQceBridge(cp.SelfUin, 2500, out int bridgePort, out string rejectReason))
        {
            fallbackReason = rejectReason;
            return false;
        }

        var session = new BridgePullSession
        {
            Job = job,
            Target = target,
            BridgePort = bridgePort,
            PeerObj = new Dictionary<string, object>
            {
                { "chatType", target.IsFriend ? 1 : 2 },
                { "peerUid", target.PeerUid },
                { "guildId", "" }
            },
            State = state,
            Cp = cp,
            RangeStart = rangeStart,
            RangeEnd = rangeEnd,
            PageSize = GetMacBridgePageSize(),
            RecleanseStaging = recleanseStaging,
            CoveredHighBoundary = rangeEnd
        };

        try
        {
            bool hasFirstBatch = false;
            long nextAnchorSeq = 0;
            string nextAnchorMsgId = "";
            long lastQueriedSeq = long.MaxValue;

            // Backfill optimization: if resuming strictly older than existing earliest_seq, start right at earliest_seq
            bool startFromEarliestSeq = !target.IsFriend && rangeStart < cp.EarliestDone && cp.EarliestSeq > 0 && rangeEnd <= cp.EarliestDone + 5;
            if (startFromEarliestSeq)
            {
                nextAnchorSeq = cp.EarliestSeq;
            }
            else
            {
                using var firstResp = InvokeBridgeWithRetry(
                    session.BridgePort, ref session.LatestMethod,
                    "MsgService.getAioFirstViewLatestMsgs", "MsgApi.getAioFirstViewLatestMsgs",
                    new object[] { session.PeerObj, session.PageSize }, 15000, job,
                    out int fCode, out string fErr, out var firstMsgs);
                if (job.Cancel) return true;
                if (firstResp == null && fCode == 2004000)
                {
                    if (rangeStart == 0) cp.HitNoMoreFloor = true;
                    return true;
                }
                if (firstMsgs.Count == 0)
                {
                    if (rangeStart == 0) cp.HitNoMoreFloor = true;
                    return true;
                }
                hasFirstBatch = true;
                ProcessBridgePage(session, firstMsgs, out var firstStats);

                if (job.Cancel || cp.HadFailure) return true;
                if (!string.IsNullOrEmpty(firstStats.OldestMsgId)) session.OldestSeenMsgId = firstStats.OldestMsgId;
                if (firstStats.StoppedAtWatermark) return true;

                if (!target.IsFriend)
                {
                    if (firstStats.MinSeq <= 0)
                    {
                        if (!string.IsNullOrEmpty(session.OldestSeenMsgId))
                        {
                            bool probedOlder = TryProbeAcrossSeqGapViaMsgId(
                                session, session.OldestSeenMsgId,
                                out long recoveredMinSeq, out string recoveredOldestMsgId, out bool gapHitWatermark);
                            if (job.Cancel || cp.HadFailure) return true;
                            if (gapHitWatermark) return true;
                            if (probedOlder && recoveredMinSeq > 0)
                            {
                                session.OldestSeenMsgId = recoveredOldestMsgId;
                                nextAnchorSeq = recoveredMinSeq > 1 ? recoveredMinSeq - 1 : 1;
                            }
                            else
                            {
                                throw new BridgeDropException("群消息缺少有效的 msgSeq，触发标准 HTTP 导出校验");
                            }
                        }
                        else
                        {
                            throw new BridgeDropException("群消息缺少有效的 msgSeq，触发标准 HTTP 导出校验");
                        }
                    }
                    else if (firstStats.RawCount >= session.PageSize && firstStats.MinSeq > 0 &&
                             (firstStats.MaxSeq == firstStats.MinSeq || firstStats.MinSeq == 1))
                    {
                        // Congestion right on the very first page (including seq == 1 tail)! Drain via bounded msgId cursor.
                        if (!DrainSameSeqCongestion(
                            session, firstStats.MinSeq, session.OldestSeenMsgId,
                            out long afterCongestionMinSeq, out bool hitFloor, out bool hitWatermark))
                        {
                            return false;
                        }
                        if (job.Cancel || cp.HadFailure) return true;
                        if (hitWatermark) return true;
                        if (hitFloor) { if (rangeStart == 0) cp.HitNoMoreFloor = true; return true; }
                        nextAnchorSeq = (afterCongestionMinSeq > 0 ? afterCongestionMinSeq : firstStats.MinSeq) - 1;
                    }
                    else if (firstStats.RawCount >= session.PageSize && firstStats.MinSeq > 1)
                    {
                        nextAnchorSeq = firstStats.MinSeq;
                    }
                    else
                    {
                        nextAnchorSeq = firstStats.MinSeq - 1;
                    }
                    if (nextAnchorSeq <= 0 && !target.IsFriend && firstStats.MinSeq > 0)
                    {
                        if (rangeStart == 0) cp.HitNoMoreFloor = true;
                        return true;
                    }
                }
                else
                {
                    nextAnchorMsgId = session.OldestSeenMsgId;
                    if (string.IsNullOrEmpty(nextAnchorMsgId) || firstStats.NewCount == 0)
                    {
                        if (rangeStart == 0) cp.HitNoMoreFloor = true;
                        return true;
                    }
                }
            }

            if (!target.IsFriend)
            {
                int zeroProgressIters = 0;
                while (!job.Cancel && !cp.HadFailure && nextAnchorSeq > 0)
                {
                    long curAnchor = nextAnchorSeq;
                    using var seqResp = InvokeBridgeWithRetry(
                        session.BridgePort, ref session.SeqMethod,
                        "MsgApi.getMsgsBySeqAndCount", "MsgService.getMsgsBySeqAndCount",
                        new object[] { session.PeerObj, curAnchor.ToString(CultureInfo.InvariantCulture), session.PageSize, true, true },
                        15000, job, out int sCode, out string sErr, out var msgs);
                    if (job.Cancel) return true;

                    if ((seqResp == null && sCode == 2004000) || msgs.Count == 0)
                    {
                        // Verify via getMsgsIncludeSelf if we have an anchor msgId to distinguish intermediate gap vs authoritative floor
                        if (!string.IsNullOrEmpty(session.OldestSeenMsgId))
                        {
                            bool probedOlder = TryProbeAcrossSeqGapViaMsgId(
                                session, session.OldestSeenMsgId,
                                out long recoveredMinSeq, out string recoveredOldestMsgId, out bool gapHitWatermark);
                            if (job.Cancel || cp.HadFailure) return true;
                            if (gapHitWatermark) return true;
                            if (probedOlder)
                            {
                                session.OldestSeenMsgId = recoveredOldestMsgId;
                                if (recoveredMinSeq > 1)
                                {
                                    nextAnchorSeq = recoveredMinSeq - 1;
                                    zeroProgressIters = 0;
                                    continue;
                                }
                                if (rangeStart == 0) cp.HitNoMoreFloor = true;
                                return true;
                            }
                        }
                        if (rangeStart == 0) cp.HitNoMoreFloor = true;
                        return true;
                    }

                    ProcessBridgePage(session, msgs, out var pageStats);
                    if (job.Cancel || cp.HadFailure) return true;
                    if (!string.IsNullOrEmpty(pageStats.OldestMsgId)) session.OldestSeenMsgId = pageStats.OldestMsgId;
                    if (pageStats.StoppedAtWatermark) return true;

                    if (pageStats.RawCount >= session.PageSize && pageStats.MinSeq > 0 &&
                        (pageStats.MaxSeq == pageStats.MinSeq || pageStats.MinSeq == 1 || (curAnchor == lastQueriedSeq && pageStats.NewCount == 0)))
                    {
                        if (!DrainSameSeqCongestion(
                            session, pageStats.MinSeq, session.OldestSeenMsgId,
                            out long afterCongestionMinSeq, out bool hitFloor, out bool hitWatermark))
                        {
                            return false;
                        }
                        if (job.Cancel || cp.HadFailure) return true;
                        if (hitWatermark) return true;
                        if (hitFloor) { if (rangeStart == 0) cp.HitNoMoreFloor = true; return true; }
                        nextAnchorSeq = (afterCongestionMinSeq > 0 ? afterCongestionMinSeq : pageStats.MinSeq) - 1;
                        lastQueriedSeq = curAnchor;
                        zeroProgressIters = 0;
                        continue;
                    }

                    if (pageStats.NewCount == 0 && pageStats.MinSeq >= curAnchor)
                    {
                        zeroProgressIters++;
                        if (zeroProgressIters >= 2)
                        {
                            if (curAnchor <= 1) { if (rangeStart == 0) cp.HitNoMoreFloor = true; return true; }
                            nextAnchorSeq = curAnchor - 1;
                            zeroProgressIters = 0;
                            lastQueriedSeq = curAnchor;
                            continue;
                        }
                    }
                    else
                    {
                        zeroProgressIters = 0;
                    }

                    lastQueriedSeq = curAnchor;
                    if (pageStats.MinSeq <= 0)
                    {
                        if (!string.IsNullOrEmpty(session.OldestSeenMsgId))
                        {
                            bool probedOlder = TryProbeAcrossSeqGapViaMsgId(
                                session, session.OldestSeenMsgId,
                                out long recoveredMinSeq, out string recoveredOldestMsgId, out bool gapHitWatermark);
                            if (job.Cancel || cp.HadFailure) return true;
                            if (gapHitWatermark) return true;
                            if (probedOlder && recoveredMinSeq > 0)
                            {
                                session.OldestSeenMsgId = recoveredOldestMsgId;
                                if (recoveredMinSeq > 1)
                                    nextAnchorSeq = recoveredMinSeq - 1;
                                else if (curAnchor > 1)
                                    nextAnchorSeq = 1;
                                else
                                {
                                    if (rangeStart == 0) cp.HitNoMoreFloor = true;
                                    return true;
                                }
                                zeroProgressIters = 0;
                                lastQueriedSeq = curAnchor;
                                continue;
                            }
                        }
                        throw new BridgeDropException("群分页缺少有效的 msgSeq，触发标准 HTTP 导出校验");
                    }
                    else if (pageStats.RawCount >= session.PageSize && pageStats.MinSeq < curAnchor)
                    {
                        nextAnchorSeq = pageStats.MinSeq;
                    }
                    else
                    {
                        nextAnchorSeq = pageStats.MinSeq - 1;
                    }
                }
                if (!job.Cancel && !cp.HadFailure && nextAnchorSeq <= 0 && rangeStart == 0)
                    cp.HitNoMoreFloor = true;
                return true;
            }
            else
            {
                // Friend DM opaque msgId cursor pull
                if (!hasFirstBatch && string.IsNullOrEmpty(nextAnchorMsgId))
                    nextAnchorMsgId = "0";
                string lastCursor = "";
                while (!job.Cancel && !cp.HadFailure && !string.IsNullOrEmpty(nextAnchorMsgId))
                {
                    if (string.Equals(nextAnchorMsgId, lastCursor, StringComparison.Ordinal)) break;
                    lastCursor = nextAnchorMsgId;
                    using var dmResp = InvokeBridgeWithRetry(
                        session.BridgePort, ref session.HistoryMethod,
                        "MsgService.getMsgsIncludeSelf", "MsgApi.getMsgHistory",
                        new object[] { session.PeerObj, nextAnchorMsgId, session.PageSize, true },
                        15000, job, out int dCode, out string dErr, out var msgs);
                    if (job.Cancel) return true;
                    if ((dmResp == null && dCode == 2004000) || msgs.Count == 0)
                    {
                        if (rangeStart == 0) cp.HitNoMoreFloor = true;
                        return true;
                    }

                    ProcessBridgePage(session, msgs, out var dmStats, anchorMsgIdUsed: nextAnchorMsgId);
                    if (job.Cancel || cp.HadFailure) return true;
                    if (dmStats.StoppedAtWatermark) return true;

                    if (dmStats.NewCount == 0 || string.IsNullOrEmpty(dmStats.OldestMsgId))
                    {
                        if (rangeStart == 0) cp.HitNoMoreFloor = true;
                        return true;
                    }
                    nextAnchorMsgId = dmStats.OldestMsgId;
                }
                return true;
            }
        }
        catch (BridgeDropException bdex)
        {
            fallbackReason = bdex.Message;
            resumeFallbackEnd = session.OldestCommittedTime > 0 ? Math.Min(rangeEnd, session.OldestCommittedTime + 1) : rangeEnd;
            return false;
        }
    }

    private static void ProcessBridgePage(
        BridgePullSession s,
        List<JsonElement> msgs,
        out BridgePageStats stats,
        string anchorMsgIdUsed = "")
    {
        stats = new BridgePageStats
        {
            MinSeq = long.MaxValue,
            MinTime = long.MaxValue,
            OldestMsgId = "",
            RawCount = msgs.Count
        };

        // Detect list direction: NTQQ returns ascending [oldest..newest], but tolerate descending [newest..oldest].
        bool descending = false;
        if (msgs.Count >= 2)
        {
            long tFirst = GetRawMsgTime(msgs[0]);
            long tLast = GetRawMsgTime(msgs[msgs.Count - 1]);
            if (IsValidChatUnixTime(tFirst) && IsValidChatUnixTime(tLast))
            {
                if (tFirst > tLast) descending = true;
                else if (tFirst < tLast) descending = false;
            }
            if (!descending && !string.IsNullOrEmpty(anchorMsgIdUsed))
            {
                string firstId = GetRawMsgId(msgs[0]);
                string lastId = GetRawMsgId(msgs[msgs.Count - 1]);
                if (string.Equals(firstId, anchorMsgIdUsed, StringComparison.Ordinal) &&
                    !string.Equals(lastId, anchorMsgIdUsed, StringComparison.Ordinal))
                {
                    descending = true;
                }
            }
        }

        var ordered = descending ? msgs.AsEnumerable().Reverse().ToList() : msgs;
        var batchCtx = CreateBridgeBatchImport(s.Target, s.Cp.SelfUin);
        long batchMinTime = long.MaxValue;
        long batchMinSeq = long.MaxValue;
        long batchMaxSeq = 0;
        int batchMsgs = 0;

        foreach (var m in ordered)
        {
            string mid = GetRawMsgId(m);
            long mSeq = GetRawMsgSeq(m);
            long mTime = GetRawMsgTime(m);

            if (mSeq > 0)
            {
                if (mSeq < stats.MinSeq) stats.MinSeq = mSeq;
                if (mSeq > stats.MaxSeq) stats.MaxSeq = mSeq;
            }
            if (IsValidChatUnixTime(mTime))
            {
                if (mTime < stats.MinTime) stats.MinTime = mTime;
                if (mTime > stats.MaxTime) stats.MaxTime = mTime;
            }

            if (!string.IsNullOrEmpty(mid) && !s.SeenMsgIds.Add(mid))
                continue;

            stats.NewCount++;
            if (string.IsNullOrEmpty(stats.OldestMsgId) && !string.IsNullOrEmpty(mid))
                stats.OldestMsgId = mid;

            // Skip messages newer than rangeEnd (e.g. during older backfill windows)
            if (s.RangeEnd > 0 && IsValidChatUnixTime(mTime) && mTime > s.RangeEnd)
                continue;

            // If rangeStart > 0, stop ingesting messages older than rangeStart - 30s safety margin
            if (s.RangeStart > 0 && IsValidChatUnixTime(mTime) && mTime < Math.Max(0, s.RangeStart - 30))
                continue;

            ExtractRawNtqqMessageToSourceImport(
                batchCtx, s.Target, s.BridgePort, s.PeerObj, m, 0,
                mid, null, 0, "", s.Cp.SelfUin, ref s.MultiMsgMethod);
            batchMsgs++;
            if (mSeq > 0)
            {
                if (mSeq < batchMinSeq) batchMinSeq = mSeq;
                if (mSeq > batchMaxSeq) batchMaxSeq = mSeq;
            }
            if (IsValidChatUnixTime(mTime) && mTime < batchMinTime)
                batchMinTime = mTime;
        }

        if (stats.MinSeq == long.MaxValue) stats.MinSeq = 0;
        if (stats.MinTime == long.MaxValue) stats.MinTime = 0;
        if (batchMinSeq == long.MaxValue) batchMinSeq = 0;
        if (batchMinTime == long.MaxValue) batchMinTime = 0;

        long commitLow = batchMinTime > 0 ? batchMinTime : (stats.MinTime > 0 ? Math.Max(s.RangeStart, stats.MinTime) : s.CoveredHighBoundary);
        long commitHigh = s.CoveredHighBoundary;
        if (commitLow > commitHigh) commitLow = commitHigh;

        bool hitWatermark = false;
        if (s.RangeStart > 0 && stats.MaxTime > 0 && stats.MaxTime < s.RangeStart)
            hitWatermark = true;
        else if (s.RangeStart > 0 && stats.MinTime > 0 && stats.MinTime < Math.Max(0, s.RangeStart - 60) &&
                 (s.Cp.LatestSeq <= 0 || stats.MinSeq <= s.Cp.LatestSeq))
            hitWatermark = true;

        if (hitWatermark && s.RangeStart > 0 && commitLow > s.RangeStart && (batchMsgs > 0 || stats.MaxTime < s.RangeStart))
            commitLow = s.RangeStart;

        if (batchMsgs > 0 || hitWatermark)
        {
            if (!TryCommitBridgeBatch(
                batchCtx, s.State, s.Target, s.Cp,
                commitLow, commitHigh, batchMsgs,
                batchMinSeq, batchMaxSeq, s.RecleanseStaging))
            {
                return;
            }
            if (batchMinTime > 0 && (s.OldestCommittedTime == 0 || batchMinTime < s.OldestCommittedTime))
                s.OldestCommittedTime = batchMinTime;
            if (commitLow > 0 && commitLow < s.CoveredHighBoundary)
                s.CoveredHighBoundary = commitLow;
        }
        else if (stats.MinTime > 0 && (s.OldestCommittedTime == 0 || stats.MinTime < s.OldestCommittedTime))
        {
            s.OldestCommittedTime = stats.MinTime;
        }

        SetJob(s.Job, null, "正在直拉「" + s.Target.DisplayName + "」（" + (s.Job.Done + s.Job.Failed + 1) + "/" + s.Job.Total + " · " + s.Cp.SessionMsgs + " 条）");
        stats.StoppedAtWatermark = hitWatermark;
    }

    private static bool DrainSameSeqCongestion(
        BridgePullSession s,
        long congestedSeq,
        string startMsgId,
        out long minSeqSeen,
        out bool hitFloor,
        out bool hitWatermark)
    {
        minSeqSeen = congestedSeq;
        hitFloor = false;
        hitWatermark = false;
        string cursor = startMsgId;
        int maxRounds = GetMacBridgeMaxCongestionRounds();
        int lastRawCount = 0;
        int lastNewCount = 0;
        long lastPMinSeq = congestedSeq;
        bool drainedPastCongestion = false;
        for (int round = 0; round < maxRounds && !s.Job.Cancel && !s.Cp.HadFailure; round++)
        {
            if (string.IsNullOrEmpty(cursor)) { drainedPastCongestion = true; break; }
            using var resp = InvokeBridgeWithRetry(
                s.BridgePort, ref s.HistoryMethod,
                "MsgService.getMsgsIncludeSelf", "MsgApi.getMsgHistory",
                new object[] { s.PeerObj, cursor, s.PageSize, true },
                15000, s.Job, out int code, out string err, out var msgs);
            if (s.Job.Cancel) return true;
            if ((resp == null && code == 2004000) || msgs.Count == 0)
            {
                hitFloor = true;
                return true;
            }

            ProcessBridgePage(s, msgs, out var pageStats, anchorMsgIdUsed: cursor);
            lastRawCount = pageStats.RawCount;
            lastNewCount = pageStats.NewCount;
            lastPMinSeq = pageStats.MinSeq > 0 ? pageStats.MinSeq : lastPMinSeq;
            if (s.Job.Cancel || s.Cp.HadFailure) return true;
            if (!string.IsNullOrEmpty(pageStats.OldestMsgId)) s.OldestSeenMsgId = pageStats.OldestMsgId;
            if (pageStats.MinSeq > 0 && pageStats.MinSeq < minSeqSeen) minSeqSeen = pageStats.MinSeq;
            if (pageStats.StoppedAtWatermark) { hitWatermark = true; return true; }
            if (pageStats.NewCount == 0 || string.IsNullOrEmpty(pageStats.OldestMsgId) || string.Equals(pageStats.OldestMsgId, cursor, StringComparison.Ordinal))
            {
                drainedPastCongestion = true;
                break;
            }
            cursor = pageStats.OldestMsgId;
            if (pageStats.MinSeq > 0 && pageStats.MinSeq < congestedSeq)
            {
                drainedPastCongestion = true;
                break;
            }
        }
        if (!s.Job.Cancel && !s.Cp.HadFailure && !drainedPastCongestion &&
            lastRawCount >= s.PageSize && lastNewCount > 0 && lastPMinSeq >= congestedSeq)
        {
            throw new BridgeDropException("同序号刷屏超过窄游标安全上限，降级标准导出");
        }
        if (lastRawCount >= s.PageSize && minSeqSeen > 1 && minSeqSeen < congestedSeq)
            minSeqSeen++; // Caller subtracts 1 so we overlap cleanly on minSeqSeen in case it was split at page edge
        return true;
    }

    private static bool TryProbeAcrossSeqGapViaMsgId(
        BridgePullSession s,
        string anchorMsgId,
        out long recoveredMinSeq,
        out string recoveredOldestMsgId,
        out bool hitWatermark)
    {
        recoveredMinSeq = 0;
        recoveredOldestMsgId = anchorMsgId;
        hitWatermark = false;
        BridgeRpcResponse resp;
        int code;
        string err;
        List<JsonElement> msgs;
        try
        {
            resp = InvokeBridgeWithRetry(
                s.BridgePort, ref s.HistoryMethod,
                "MsgService.getMsgsIncludeSelf", "MsgApi.getMsgHistory",
                new object[] { s.PeerObj, anchorMsgId, s.PageSize, true },
                8000, s.Job, out code, out err, out msgs);
        }
        catch (BridgeDropException ex)
        {
            if (IsMethodNotFoundRpcError(ex.Message)) return false;
            throw;
        }
        using (resp)
        {
            if (s.Job.Cancel) return false;
            if ((resp == null && code == 2004000) || msgs.Count == 0) return false;

            ProcessBridgePage(s, msgs, out var pageStats, anchorMsgIdUsed: anchorMsgId);
            hitWatermark = pageStats.StoppedAtWatermark;
            recoveredMinSeq = pageStats.MinSeq;
            if (!string.IsNullOrEmpty(pageStats.OldestMsgId)) recoveredOldestMsgId = pageStats.OldestMsgId;
            return pageStats.NewCount > 0;
        }
    }
}

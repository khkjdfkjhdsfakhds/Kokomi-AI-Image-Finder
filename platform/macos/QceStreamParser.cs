using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace TiefseeFilterApp;

internal static partial class Program
{
    private const int QceStreamInitialBytes = 64 * 1024;
    private const int QceStreamMaxTokenBytes = 16 * 1024 * 1024;

    private sealed class QcePreviewNode
    {
        public string Type = "";
        public string Md5 = "";
        public string FileName = "";
        public string MimeType = "";
        public string FileSizeRaw = "";
    }

    private sealed class QceElementNode
    {
        public string Type = "";
        public string ElementId = "";
        public string ResourceId = "";
        public string SenderUin = "";
        public string SenderName = "";
        public string TimestampRaw = "";
        public string TimeStr = "";
        public string Md5 = "";
        public string FileName = "";
        public string MimeType = "";
        public string FileSizeRaw = "";
        public List<QcePreviewNode> PreviewElements;
        public List<QceMsgNode> ForwardMessages;
    }

    private sealed class QceResourceNode
    {
        public string Type = "";
        public string ElementId = "";
        public string ResourceId = "";
        public string Md5 = "";
        public string FileName = "";
        public string MimeType = "";
        public string FileSizeRaw = "";
    }

    private sealed class QceMsgNode
    {
        public string Id = "";
        public string TimestampRaw = "";
        public string TimeStr = "";
        public string SenderUin = "";
        public string SenderNick = "";
        public string SenderName = "";
        public long SelfUin;
        public bool HasElementsArray;
        public bool HasReplyOrForward;
        public List<QceElementNode> Elements;
        public List<QceResourceNode> Resources;
    }

    private sealed class QceChatInfoDraft
    {
        public string Type = "";
        public string PeerUid = "";
        public string PeerUin = "";
        public string GroupId = "";
        public string GroupCode = "";
        public string Uin = "";
        public string Name = "";
        public string GroupName = "";
        public string SelfUin = "";
    }

    private sealed class QceManifestDraft
    {
        public bool HasChatInfo;
        public QceChatInfoDraft ChatInfo;
        public string SelfUin = "";
        public bool HasChunks;
        public readonly List<string> Chunks = new();
    }

    private enum QceFrameKind
    {
        RootObject,
        RootArray,
        ChatInfoObject,
        SelfInfoObject,
        MessagesArray,
        MessageObject,
        SenderObject,
        ContentObject,
        ElementsArray,
        ElementObject,
        ElementDataObject,
        PreviewElementsArray,
        PreviewElementObject,
        PreviewElementDataObject,
        ResourcesArray,
        ResourceObject,
        ManifestObject,
        ManifestChunksArray,
        ManifestChunkObject,
        SkipValue
    }

    private sealed class QceParseFrame
    {
        public QceFrameKind Kind;
        public string Prop;
        public int SkipDepth;
        public int ForwardDepth;
        public QceChatInfoDraft ChatInfo;
        public QceMsgNode Msg;
        public QceElementNode Element;
        public QcePreviewNode Preview;
        public QceResourceNode Resource;
        public List<QceMsgNode> ForwardTarget;
        public string ChunkPath;
    }

    private sealed class Utf8ChunkSource : IDisposable
    {
        private readonly FileStream _fs;
        private readonly StreamReader _gbkReader;
        private readonly Encoder _utf8Encoder;
        private readonly char[] _charBuf;
        private int _charPos;
        private int _charLen;
        private bool _bomHandled;
        private bool _gbkFlushed;
        private readonly byte[] _probeBuf;
        private int _probePos;
        private int _probeLen;

        public Utf8ChunkSource(string path)
        {
            _fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, QceStreamInitialBytes);
            byte[] sample = new byte[QceStreamInitialBytes];
            int n = ReadExact(_fs, sample, 0, sample.Length);
            if (n == 0)
            {
                _probeBuf = Array.Empty<byte>();
                _probeLen = 0;
                _bomHandled = true;
                return;
            }
            int valid = TrimIncompleteUtf8Tail(sample, n);
            bool isUtf8 = true;
            try
            {
                new UTF8Encoding(false, true).GetString(sample, 0, valid);
            }
            catch
            {
                isUtf8 = false;
            }

            if (isUtf8)
            {
                _probeBuf = sample;
                _probeLen = n;
                if (_probeLen >= 3 && _probeBuf[0] == 0xEF && _probeBuf[1] == 0xBB && _probeBuf[2] == 0xBF)
                    _probePos = 3;
                _bomHandled = true;
            }
            else
            {
                _fs.Position = 0;
                _gbkReader = new StreamReader(_fs, Encoding.GetEncoding(936), true, QceStreamInitialBytes, leaveOpen: true);
                _utf8Encoder = Encoding.UTF8.GetEncoder();
                _charBuf = new char[16384];
                _bomHandled = true;
            }
        }

        public int Read(byte[] dest, int offset, int count)
        {
            if (count <= 0) return 0;
            if (_gbkReader == null)
            {
                int total = 0;
                if (_probePos < _probeLen)
                {
                    int take = Math.Min(count, _probeLen - _probePos);
                    Buffer.BlockCopy(_probeBuf, _probePos, dest, offset, take);
                    _probePos += take;
                    total += take;
                    if (total == count) return total;
                }
                while (total < count)
                {
                    int n = _fs.Read(dest, offset + total, count - total);
                    if (n <= 0) break;
                    if (!_bomHandled)
                    {
                        _bomHandled = true;
                    }
                    total += n;
                }
                return total;
            }
            else
            {
                int total = 0;
                while (total < count)
                {
                    if (_charPos >= _charLen)
                    {
                        _charLen = _gbkReader.Read(_charBuf, 0, _charBuf.Length);
                        _charPos = 0;
                        if (_charLen == 0)
                        {
                            if (!_gbkFlushed && count - total >= 4)
                            {
                                _utf8Encoder.Convert(ReadOnlySpan<char>.Empty, dest.AsSpan(offset + total, count - total), true, out _, out int flushed, out bool completed);
                                total += flushed;
                                if (completed) _gbkFlushed = true;
                            }
                            break;
                        }
                    }
                    // Reserve up to 4 bytes headroom so multi-byte UTF-8 doesn't get rejected by tiny space
                    if (count - total < 4 && total > 0) break;
                    _utf8Encoder.Convert(
                        _charBuf.AsSpan(_charPos, _charLen - _charPos),
                        dest.AsSpan(offset + total, count - total),
                        false,
                        out int charsUsed,
                        out int bytesUsed,
                        out _);
                    _charPos += charsUsed;
                    total += bytesUsed;
                    if (charsUsed == 0 && bytesUsed == 0) break;
                }
                return total;
            }
        }

        public void Dispose()
        {
            _gbkReader?.Dispose();
            _fs.Dispose();
        }
    }

    private sealed class QceStreamingJsonMachine
    {
        private readonly SourceImport _import;
        private readonly QceManifestDraft _manifest;
        private readonly Stack<QceParseFrame> _stack = new();
        private readonly bool _manifestMode;
        private bool _rootStarted;
        private bool _rootClosed;
        private bool _isRootArray;
        private bool _sawChatInfo;
        private bool _sawMessagesArray;
        private bool _sawMessageLikeRoot;
        private QceMsgNode _rootMsg;
        public int MessagesSeen { get; private set; }
        public bool HasChatInfo => _sawChatInfo;

        public QceStreamingJsonMachine(SourceImport import, QceManifestDraft manifest = null)
        {
            _import = import;
            _manifest = manifest;
            _manifestMode = manifest != null;
        }

        public void OnToken(ref Utf8JsonReader reader)
        {
            JsonTokenType tt = reader.TokenType;
            if (tt == JsonTokenType.None || tt == JsonTokenType.Comment) return;

            if (_stack.Count == 0)
            {
                if (_rootStarted)
                    throw new InvalidDataException("JSON 文件包含多余的根节点数据");
                _rootStarted = true;
                if (tt == JsonTokenType.StartObject)
                {
                    if (_manifestMode)
                    {
                        _stack.Push(new QceParseFrame { Kind = QceFrameKind.ManifestObject });
                    }
                    else
                    {
                        _rootMsg = new QceMsgNode();
                        _stack.Push(new QceParseFrame { Kind = QceFrameKind.RootObject, Msg = _rootMsg });
                    }
                    return;
                }
                if (tt == JsonTokenType.StartArray && !_manifestMode)
                {
                    _isRootArray = true;
                    _stack.Push(new QceParseFrame { Kind = QceFrameKind.RootArray });
                    return;
                }
                throw new InvalidDataException("JSON 根节点必须是对象或数组");
            }

            var top = _stack.Peek();
            if (top.Kind == QceFrameKind.SkipValue)
            {
                if (tt == JsonTokenType.StartObject || tt == JsonTokenType.StartArray)
                    top.SkipDepth++;
                else if (tt == JsonTokenType.EndObject || tt == JsonTokenType.EndArray)
                {
                    top.SkipDepth--;
                    if (top.SkipDepth <= 0) _stack.Pop();
                }
                return;
            }

            if (IsArrayFrame(top.Kind))
            {
                HandleArrayToken(top, ref reader, tt);
                return;
            }

            if (tt == JsonTokenType.PropertyName)
            {
                top.Prop = reader.GetString() ?? "";
                return;
            }

            if (tt == JsonTokenType.EndObject)
            {
                FinishObjectFrame(top);
                return;
            }

            HandleObjectPropertyValue(top, ref reader, tt);
        }

        public void VerifyComplete(bool requireStructuredRoot)
        {
            if (!_rootStarted || !_rootClosed || _stack.Count != 0)
                throw new InvalidDataException("JSON 文件不完整或尾部截断");
            if (requireStructuredRoot && !_manifestMode && !_isRootArray && !_sawChatInfo && !_sawMessagesArray && !_sawMessageLikeRoot)
                throw new InvalidDataException("未识别到有效的 QCE JSON 结构");
        }

        private static bool IsArrayFrame(QceFrameKind kind) => kind switch
        {
            QceFrameKind.RootArray => true,
            QceFrameKind.MessagesArray => true,
            QceFrameKind.ElementsArray => true,
            QceFrameKind.PreviewElementsArray => true,
            QceFrameKind.ResourcesArray => true,
            QceFrameKind.ManifestChunksArray => true,
            _ => false
        };

        private void HandleArrayToken(QceParseFrame top, ref Utf8JsonReader reader, JsonTokenType tt)
        {
            if (tt == JsonTokenType.EndArray)
            {
                _stack.Pop();
                if (_stack.Count == 0) _rootClosed = true;
                return;
            }

            switch (top.Kind)
            {
                case QceFrameKind.RootArray:
                case QceFrameKind.MessagesArray:
                    if (tt == JsonTokenType.Null) return;
                    if (tt != JsonTokenType.StartObject)
                        throw new InvalidDataException("messages 数组元素必须是 JSON 对象");
                    _stack.Push(new QceParseFrame
                    {
                        Kind = QceFrameKind.MessageObject,
                        ForwardDepth = top.ForwardDepth,
                        ForwardTarget = top.ForwardTarget,
                        Msg = new QceMsgNode()
                    });
                    return;

                case QceFrameKind.ElementsArray:
                    if (tt == JsonTokenType.Null) return;
                    if (tt != JsonTokenType.StartObject)
                        throw new InvalidDataException("elements 数组元素必须是 JSON 对象");
                    var el = new QceElementNode();
                    top.Msg.Elements ??= new List<QceElementNode>();
                    top.Msg.Elements.Add(el);
                    _stack.Push(new QceParseFrame
                    {
                        Kind = QceFrameKind.ElementObject,
                        Msg = top.Msg,
                        Element = el,
                        ForwardDepth = top.ForwardDepth
                    });
                    return;

                case QceFrameKind.PreviewElementsArray:
                    if (tt == JsonTokenType.Null) return;
                    if (tt != JsonTokenType.StartObject)
                        throw new InvalidDataException("previewElements 数组元素必须是 JSON 对象");
                    var pe = new QcePreviewNode();
                    top.Element.PreviewElements ??= new List<QcePreviewNode>();
                    top.Element.PreviewElements.Add(pe);
                    _stack.Push(new QceParseFrame { Kind = QceFrameKind.PreviewElementObject, Preview = pe });
                    return;

                case QceFrameKind.ResourcesArray:
                    if (tt == JsonTokenType.Null) return;
                    if (tt != JsonTokenType.StartObject)
                        throw new InvalidDataException("resources 数组元素必须是 JSON 对象");
                    var res = new QceResourceNode();
                    top.Msg.Resources ??= new List<QceResourceNode>();
                    top.Msg.Resources.Add(res);
                    _stack.Push(new QceParseFrame { Kind = QceFrameKind.ResourceObject, Resource = res });
                    return;

                case QceFrameKind.ManifestChunksArray:
                    if (tt == JsonTokenType.String)
                    {
                        string p = (reader.GetString() ?? "").Trim();
                        if (p.Length > 0) _manifest.Chunks.Add(p);
                        return;
                    }
                    if (tt == JsonTokenType.StartObject)
                    {
                        _stack.Push(new QceParseFrame { Kind = QceFrameKind.ManifestChunkObject, ChunkPath = "" });
                        return;
                    }
                    if (tt == JsonTokenType.Null) return;
                    throw new InvalidDataException("manifest chunks 元素无效");
            }
        }

        private void FinishObjectFrame(QceParseFrame top)
        {
            _stack.Pop();
            switch (top.Kind)
            {
                case QceFrameKind.RootObject:
                    _rootClosed = true;
                    if (!_sawMessagesArray && !_sawChatInfo && _sawMessageLikeRoot && _rootMsg != null)
                    {
                        MessagesSeen++;
                        EmitQceParsedMessage(_import, _rootMsg, 0, null, 0);
                    }
                    break;

                case QceFrameKind.ManifestObject:
                    _rootClosed = true;
                    break;

                case QceFrameKind.ManifestChunkObject:
                    if (string.IsNullOrEmpty(top.ChunkPath))
                        throw new InvalidDataException("manifest chunks 条目缺少路径");
                    _manifest.Chunks.Add(top.ChunkPath);
                    break;

                case QceFrameKind.ChatInfoObject:
                    if (_manifestMode)
                    {
                        _manifest.HasChatInfo = true;
                        _manifest.ChatInfo = top.ChatInfo;
                    }
                    else if (_import != null && top.ChatInfo != null)
                    {
                        SourceImportSetChatInfo(
                            _import,
                            top.ChatInfo.Type, top.ChatInfo.PeerUid, top.ChatInfo.PeerUin,
                            top.ChatInfo.GroupId, top.ChatInfo.GroupCode, top.ChatInfo.Uin,
                            top.ChatInfo.Name, top.ChatInfo.GroupName, top.ChatInfo.SelfUin);
                    }
                    break;

                case QceFrameKind.MessageObject:
                    if (top.ForwardDepth == 0)
                    {
                        MessagesSeen++;
                        EmitQceParsedMessage(_import, top.Msg, 0, null, 0);
                    }
                    else if (top.ForwardTarget != null)
                    {
                        top.ForwardTarget.Add(top.Msg);
                    }
                    break;

                case QceFrameKind.ElementObject:
                    if (top.Element != null)
                    {
                        if (string.Equals(top.Element.Type, "reply", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(top.Element.Type, "forward", StringComparison.OrdinalIgnoreCase))
                        {
                            top.Msg.HasReplyOrForward = true;
                        }
                    }
                    break;
            }
        }

        private void HandleObjectPropertyValue(QceParseFrame top, ref Utf8JsonReader reader, JsonTokenType tt)
        {
            string prop = top.Prop ?? "";
            top.Prop = null;

            if (tt == JsonTokenType.Null) return;

            switch (top.Kind)
            {
                case QceFrameKind.RootObject:
                    if (prop.Equals("chatInfo", StringComparison.OrdinalIgnoreCase))
                    {
                        if (tt != JsonTokenType.StartObject) throw new InvalidDataException("chatInfo 必须是 JSON 对象");
                        _sawChatInfo = true;
                        _stack.Push(new QceParseFrame { Kind = QceFrameKind.ChatInfoObject, ChatInfo = new QceChatInfoDraft() });
                        return;
                    }
                    if (prop.Equals("messages", StringComparison.OrdinalIgnoreCase))
                    {
                        if (tt != JsonTokenType.StartArray) throw new InvalidDataException("messages 必须是 JSON 数组");
                        _sawMessagesArray = true;
                        _stack.Push(new QceParseFrame { Kind = QceFrameKind.MessagesArray, ForwardDepth = 0 });
                        return;
                    }
                    if (prop.Equals("selfUin", StringComparison.OrdinalIgnoreCase) ||
                        prop.Equals("self_uin", StringComparison.OrdinalIgnoreCase) ||
                        prop.Equals("account", StringComparison.OrdinalIgnoreCase))
                    {
                        SourceImportSetSelfUin(_import, ReadScalarString(ref reader, tt));
                        return;
                    }
                    if (prop.Equals("selfInfo", StringComparison.OrdinalIgnoreCase) ||
                        prop.Equals("exportInfo", StringComparison.OrdinalIgnoreCase) ||
                        prop.Equals("user", StringComparison.OrdinalIgnoreCase))
                    {
                        if (tt == JsonTokenType.StartObject)
                            _stack.Push(new QceParseFrame { Kind = QceFrameKind.SelfInfoObject });
                        else if (tt == JsonTokenType.StartArray)
                            _stack.Push(new QceParseFrame { Kind = QceFrameKind.SkipValue, SkipDepth = 1 });
                        return;
                    }
                    if (TryHandleMessageProperty(top, prop, ref reader, tt, isRoot: true))
                    {
                        _sawMessageLikeRoot = true;
                        return;
                    }
                    SkipIfContainer(tt);
                    return;

                case QceFrameKind.ManifestObject:
                    if (prop.Equals("chatInfo", StringComparison.OrdinalIgnoreCase))
                    {
                        if (tt != JsonTokenType.StartObject) throw new InvalidDataException("manifest chatInfo 必须是 JSON 对象");
                        _sawChatInfo = true;
                        _stack.Push(new QceParseFrame { Kind = QceFrameKind.ChatInfoObject, ChatInfo = new QceChatInfoDraft() });
                        return;
                    }
                    if (prop.Equals("chunks", StringComparison.OrdinalIgnoreCase))
                    {
                        if (tt != JsonTokenType.StartArray) throw new InvalidDataException("manifest chunks 必须是 JSON 数组");
                        _manifest.HasChunks = true;
                        _stack.Push(new QceParseFrame { Kind = QceFrameKind.ManifestChunksArray });
                        return;
                    }
                    if (prop.Equals("selfUin", StringComparison.OrdinalIgnoreCase) ||
                        prop.Equals("self_uin", StringComparison.OrdinalIgnoreCase) ||
                        prop.Equals("account", StringComparison.OrdinalIgnoreCase))
                    {
                        _manifest.SelfUin = ReadScalarString(ref reader, tt);
                        return;
                    }
                    if (prop.Equals("selfInfo", StringComparison.OrdinalIgnoreCase) ||
                        prop.Equals("exportInfo", StringComparison.OrdinalIgnoreCase) ||
                        prop.Equals("user", StringComparison.OrdinalIgnoreCase))
                    {
                        if (tt == JsonTokenType.StartObject)
                            _stack.Push(new QceParseFrame { Kind = QceFrameKind.SelfInfoObject });
                        else if (tt == JsonTokenType.StartArray)
                            _stack.Push(new QceParseFrame { Kind = QceFrameKind.SkipValue, SkipDepth = 1 });
                        return;
                    }
                    SkipIfContainer(tt);
                    return;

                case QceFrameKind.ManifestChunkObject:
                    if (prop.Equals("path", StringComparison.OrdinalIgnoreCase) ||
                        prop.Equals("file", StringComparison.OrdinalIgnoreCase) ||
                        prop.Equals("filename", StringComparison.OrdinalIgnoreCase) ||
                        prop.Equals("fileName", StringComparison.OrdinalIgnoreCase) ||
                        prop.Equals("name", StringComparison.OrdinalIgnoreCase))
                    {
                        string val = ReadScalarString(ref reader, tt).Trim();
                        if (val.Length > 0 && string.IsNullOrEmpty(top.ChunkPath))
                            top.ChunkPath = val;
                        return;
                    }
                    SkipIfContainer(tt);
                    return;

                case QceFrameKind.ChatInfoObject:
                    ReadChatInfoProp(top.ChatInfo, prop, ref reader, tt);
                    return;

                case QceFrameKind.SelfInfoObject:
                    if (prop.Equals("uin", StringComparison.OrdinalIgnoreCase) ||
                        prop.Equals("selfUin", StringComparison.OrdinalIgnoreCase) ||
                        prop.Equals("self_uin", StringComparison.OrdinalIgnoreCase))
                    {
                        string val = ReadScalarString(ref reader, tt);
                        if (_manifestMode) _manifest.SelfUin = FirstNonEmpty(_manifest.SelfUin, val);
                        else SourceImportSetSelfUin(_import, val);
                        return;
                    }
                    SkipIfContainer(tt);
                    return;

                case QceFrameKind.MessageObject:
                    if (!TryHandleMessageProperty(top, prop, ref reader, tt, isRoot: false))
                        SkipIfContainer(tt);
                    return;

                case QceFrameKind.SenderObject:
                    if (prop.Equals("uin", StringComparison.OrdinalIgnoreCase))
                        top.Msg.SenderUin = ReadScalarString(ref reader, tt);
                    else if (prop.Equals("nickname", StringComparison.OrdinalIgnoreCase))
                        top.Msg.SenderNick = ReadScalarString(ref reader, tt);
                    else if (prop.Equals("name", StringComparison.OrdinalIgnoreCase))
                        top.Msg.SenderName = ReadScalarString(ref reader, tt);
                    else
                        SkipIfContainer(tt);
                    return;

                case QceFrameKind.ContentObject:
                    if (prop.Equals("elements", StringComparison.OrdinalIgnoreCase))
                    {
                        if (tt == JsonTokenType.StartArray)
                        {
                            top.Msg.HasElementsArray = true;
                            _stack.Push(new QceParseFrame
                            {
                                Kind = QceFrameKind.ElementsArray,
                                Msg = top.Msg,
                                ForwardDepth = top.ForwardDepth
                            });
                            return;
                        }
                    }
                    SkipIfContainer(tt);
                    return;

                case QceFrameKind.ElementObject:
                    if (prop.Equals("type", StringComparison.OrdinalIgnoreCase))
                        top.Element.Type = ReadScalarString(ref reader, tt);
                    else if (prop.Equals("elementId", StringComparison.OrdinalIgnoreCase) ||
                             prop.Equals("id", StringComparison.OrdinalIgnoreCase))
                        top.Element.ElementId = FirstNonEmpty(top.Element.ElementId, ReadScalarString(ref reader, tt));
                    else if (prop.Equals("data", StringComparison.OrdinalIgnoreCase))
                    {
                        if (tt == JsonTokenType.StartObject)
                            _stack.Push(new QceParseFrame
                            {
                                Kind = QceFrameKind.ElementDataObject,
                                Element = top.Element,
                                ForwardDepth = top.ForwardDepth
                            });
                        else
                            SkipIfContainer(tt);
                    }
                    else
                        SkipIfContainer(tt);
                    return;

                case QceFrameKind.ElementDataObject:
                    HandleElementDataProp(top, prop, ref reader, tt);
                    return;

                case QceFrameKind.PreviewElementObject:
                    if (prop.Equals("data", StringComparison.OrdinalIgnoreCase))
                    {
                        if (tt == JsonTokenType.StartObject)
                            _stack.Push(new QceParseFrame { Kind = QceFrameKind.PreviewElementDataObject, Preview = top.Preview });
                        else
                            SkipIfContainer(tt);
                    }
                    else
                        ReadPreviewProp(top.Preview, prop, ref reader, tt);
                    return;

                case QceFrameKind.PreviewElementDataObject:
                    ReadPreviewProp(top.Preview, prop, ref reader, tt);
                    return;

                case QceFrameKind.ResourceObject:
                    ReadResourceProp(top.Resource, prop, ref reader, tt);
                    return;
            }
        }

        private bool TryHandleMessageProperty(QceParseFrame top, string prop, ref Utf8JsonReader reader, JsonTokenType tt, bool isRoot)
        {
            if (prop.Equals("id", StringComparison.OrdinalIgnoreCase))
            {
                if (!isRoot) top.Msg.Id = ReadScalarString(ref reader, tt);
                else { top.Msg.Id = ReadScalarString(ref reader, tt); return false; }
                return true;
            }
            if (prop.Equals("timestamp", StringComparison.OrdinalIgnoreCase))
            {
                top.Msg.TimestampRaw = ReadScalarString(ref reader, tt);
                return !isRoot;
            }
            if (prop.Equals("time", StringComparison.OrdinalIgnoreCase))
            {
                top.Msg.TimeStr = ReadScalarString(ref reader, tt);
                return !isRoot;
            }
            if (!isRoot && (prop.Equals("selfUin", StringComparison.OrdinalIgnoreCase) || prop.Equals("self_uin", StringComparison.OrdinalIgnoreCase)))
            {
                if (long.TryParse(ReadScalarString(ref reader, tt), out long su) && su > 0)
                    top.Msg.SelfUin = su;
                return true;
            }
            if (prop.Equals("sender", StringComparison.OrdinalIgnoreCase))
            {
                if (tt == JsonTokenType.StartObject)
                {
                    _stack.Push(new QceParseFrame { Kind = QceFrameKind.SenderObject, Msg = top.Msg });
                    return true;
                }
                SkipIfContainer(tt);
                return false;
            }
            if (prop.Equals("content", StringComparison.OrdinalIgnoreCase))
            {
                if (tt == JsonTokenType.StartObject)
                {
                    _stack.Push(new QceParseFrame
                    {
                        Kind = QceFrameKind.ContentObject,
                        Msg = top.Msg,
                        ForwardDepth = top.ForwardDepth
                    });
                    return true;
                }
                SkipIfContainer(tt);
                return false;
            }
            if (prop.Equals("elements", StringComparison.OrdinalIgnoreCase))
            {
                if (tt == JsonTokenType.StartArray)
                {
                    top.Msg.HasElementsArray = true;
                    _stack.Push(new QceParseFrame
                    {
                        Kind = QceFrameKind.ElementsArray,
                        Msg = top.Msg,
                        ForwardDepth = top.ForwardDepth
                    });
                    return true;
                }
                SkipIfContainer(tt);
                return false;
            }
            if (prop.Equals("resources", StringComparison.OrdinalIgnoreCase))
            {
                if (tt == JsonTokenType.StartArray)
                {
                    _stack.Push(new QceParseFrame { Kind = QceFrameKind.ResourcesArray, Msg = top.Msg });
                    return true;
                }
                SkipIfContainer(tt);
                return false;
            }
            return false;
        }

        private void HandleElementDataProp(QceParseFrame top, string prop, ref Utf8JsonReader reader, JsonTokenType tt)
        {
            var el = top.Element;
            if (prop.Equals("previewElements", StringComparison.OrdinalIgnoreCase))
            {
                if (tt == JsonTokenType.StartArray)
                {
                    _stack.Push(new QceParseFrame { Kind = QceFrameKind.PreviewElementsArray, Element = el });
                    return;
                }
                SkipIfContainer(tt);
                return;
            }
            if (prop.Equals("messages", StringComparison.OrdinalIgnoreCase))
            {
                if (tt == JsonTokenType.StartArray && top.ForwardDepth < 6)
                {
                    el.ForwardMessages ??= new List<QceMsgNode>();
                    _stack.Push(new QceParseFrame
                    {
                        Kind = QceFrameKind.MessagesArray,
                        ForwardDepth = top.ForwardDepth + 1,
                        ForwardTarget = el.ForwardMessages
                    });
                    return;
                }
                SkipIfContainer(tt);
                return;
            }
            if (tt == JsonTokenType.StartObject || tt == JsonTokenType.StartArray)
            {
                _stack.Push(new QceParseFrame { Kind = QceFrameKind.SkipValue, SkipDepth = 1 });
                return;
            }
            string val = ReadScalarString(ref reader, tt);
            if (prop.Equals("senderUin", StringComparison.OrdinalIgnoreCase)) el.SenderUin = val;
            else if (prop.Equals("senderName", StringComparison.OrdinalIgnoreCase)) el.SenderName = val;
            else if (prop.Equals("timestamp", StringComparison.OrdinalIgnoreCase)) el.TimestampRaw = val;
            else if (prop.Equals("time", StringComparison.OrdinalIgnoreCase)) el.TimeStr = val;
            else if (prop.Equals("md5", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("fileMd5", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("file_md5", StringComparison.OrdinalIgnoreCase))
                el.Md5 = FirstNonEmpty(el.Md5, val);
            else if (prop.Equals("filename", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("fileName", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("name", StringComparison.OrdinalIgnoreCase))
                el.FileName = FirstNonEmpty(el.FileName, val);
            else if (prop.Equals("mimeType", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("mime", StringComparison.OrdinalIgnoreCase))
                el.MimeType = FirstNonEmpty(el.MimeType, val);
            else if (prop.Equals("fileSize", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("file_size", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("size", StringComparison.OrdinalIgnoreCase))
                el.FileSizeRaw = FirstNonEmpty(el.FileSizeRaw, val);
            else if (prop.Equals("elementId", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("id", StringComparison.OrdinalIgnoreCase))
                el.ElementId = FirstNonEmpty(el.ElementId, val);
            else if (prop.Equals("resourceId", StringComparison.OrdinalIgnoreCase))
                el.ResourceId = FirstNonEmpty(el.ResourceId, val);
        }

        private void ReadChatInfoProp(QceChatInfoDraft info, string prop, ref Utf8JsonReader reader, JsonTokenType tt)
        {
            if (tt == JsonTokenType.StartObject || tt == JsonTokenType.StartArray)
            {
                _stack.Push(new QceParseFrame { Kind = QceFrameKind.SkipValue, SkipDepth = 1 });
                return;
            }
            string val = ReadScalarString(ref reader, tt);
            if (prop.Equals("type", StringComparison.OrdinalIgnoreCase)) info.Type = val;
            else if (prop.Equals("peerUid", StringComparison.OrdinalIgnoreCase)) info.PeerUid = val;
            else if (prop.Equals("peerUin", StringComparison.OrdinalIgnoreCase)) info.PeerUin = val;
            else if (prop.Equals("groupId", StringComparison.OrdinalIgnoreCase)) info.GroupId = val;
            else if (prop.Equals("groupCode", StringComparison.OrdinalIgnoreCase)) info.GroupCode = val;
            else if (prop.Equals("uin", StringComparison.OrdinalIgnoreCase)) info.Uin = val;
            else if (prop.Equals("name", StringComparison.OrdinalIgnoreCase)) info.Name = val;
            else if (prop.Equals("groupName", StringComparison.OrdinalIgnoreCase)) info.GroupName = val;
            else if (prop.Equals("selfUin", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("self_uin", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("account", StringComparison.OrdinalIgnoreCase))
                info.SelfUin = FirstNonEmpty(info.SelfUin, val);
        }

        private void ReadPreviewProp(QcePreviewNode pe, string prop, ref Utf8JsonReader reader, JsonTokenType tt)
        {
            if (tt == JsonTokenType.StartObject || tt == JsonTokenType.StartArray)
            {
                _stack.Push(new QceParseFrame { Kind = QceFrameKind.SkipValue, SkipDepth = 1 });
                return;
            }
            string val = ReadScalarString(ref reader, tt);
            if (prop.Equals("type", StringComparison.OrdinalIgnoreCase)) pe.Type = val;
            else if (prop.Equals("md5", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("fileMd5", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("file_md5", StringComparison.OrdinalIgnoreCase))
                pe.Md5 = FirstNonEmpty(pe.Md5, val);
            else if (prop.Equals("filename", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("fileName", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("name", StringComparison.OrdinalIgnoreCase))
                pe.FileName = FirstNonEmpty(pe.FileName, val);
            else if (prop.Equals("mimeType", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("mime", StringComparison.OrdinalIgnoreCase))
                pe.MimeType = FirstNonEmpty(pe.MimeType, val);
            else if (prop.Equals("fileSize", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("file_size", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("size", StringComparison.OrdinalIgnoreCase))
                pe.FileSizeRaw = FirstNonEmpty(pe.FileSizeRaw, val);
        }

        private void ReadResourceProp(QceResourceNode res, string prop, ref Utf8JsonReader reader, JsonTokenType tt)
        {
            if (tt == JsonTokenType.StartObject || tt == JsonTokenType.StartArray)
            {
                _stack.Push(new QceParseFrame { Kind = QceFrameKind.SkipValue, SkipDepth = 1 });
                return;
            }
            string val = ReadScalarString(ref reader, tt);
            if (prop.Equals("type", StringComparison.OrdinalIgnoreCase)) res.Type = val;
            else if (prop.Equals("elementId", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("id", StringComparison.OrdinalIgnoreCase))
                res.ElementId = FirstNonEmpty(res.ElementId, val);
            else if (prop.Equals("resourceId", StringComparison.OrdinalIgnoreCase))
                res.ResourceId = FirstNonEmpty(res.ResourceId, val);
            else if (prop.Equals("md5", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("fileMd5", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("file_md5", StringComparison.OrdinalIgnoreCase))
                res.Md5 = FirstNonEmpty(res.Md5, val);
            else if (prop.Equals("filename", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("fileName", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("name", StringComparison.OrdinalIgnoreCase))
                res.FileName = FirstNonEmpty(res.FileName, val);
            else if (prop.Equals("mimeType", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("mime", StringComparison.OrdinalIgnoreCase))
                res.MimeType = FirstNonEmpty(res.MimeType, val);
            else if (prop.Equals("fileSize", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("file_size", StringComparison.OrdinalIgnoreCase) ||
                     prop.Equals("size", StringComparison.OrdinalIgnoreCase))
                res.FileSizeRaw = FirstNonEmpty(res.FileSizeRaw, val);
        }

        private void SkipIfContainer(JsonTokenType tt)
        {
            if (tt == JsonTokenType.StartObject || tt == JsonTokenType.StartArray)
                _stack.Push(new QceParseFrame { Kind = QceFrameKind.SkipValue, SkipDepth = 1 });
        }

        private static string ReadScalarString(ref Utf8JsonReader reader, JsonTokenType tt)
        {
            switch (tt)
            {
                case JsonTokenType.String:
                    return reader.GetString() ?? "";
                case JsonTokenType.Number:
                    if (reader.TryGetInt64(out long whole))
                        return whole.ToString(CultureInfo.InvariantCulture);
                    return reader.HasValueSequence
                        ? Encoding.UTF8.GetString(reader.ValueSequence.ToArray())
                        : Encoding.UTF8.GetString(reader.ValueSpan);
                case JsonTokenType.True:
                    return "true";
                case JsonTokenType.False:
                    return "false";
                default:
                    return "";
            }
        }
    }

    private static string ResolveStreamElementMd5WithEnrichment(
        QceElementNode el, bool isFile, bool allowNameEnrich,
        List<QceResourceNode> resources, out long fileSize, out string fileExt)
    {
        string md5 = ResolveImageMd5(el.FileName, el.MimeType, el.Md5, el.FileSizeRaw, isFile, out fileSize, out fileExt);
        if (resources == null || resources.Count == 0) return md5;

        QceResourceNode matchedRes = null;
        if (!string.IsNullOrEmpty(el.ElementId) || !string.IsNullOrEmpty(el.ResourceId))
        {
            for (int i = 0; i < resources.Count; i++)
            {
                var r = resources[i];
                if ((!string.IsNullOrEmpty(el.ElementId) && string.Equals(el.ElementId, r.ElementId, StringComparison.Ordinal)) ||
                    (!string.IsNullOrEmpty(el.ResourceId) && string.Equals(el.ResourceId, r.ResourceId, StringComparison.Ordinal)))
                {
                    matchedRes = r;
                    break;
                }
            }
        }
        if (matchedRes == null && md5.Length == 32)
        {
            for (int i = 0; i < resources.Count; i++)
            {
                var r = resources[i];
                if (!string.IsNullOrEmpty(r.Md5) && string.Equals(r.Md5.Trim(), md5, StringComparison.OrdinalIgnoreCase))
                {
                    matchedRes = r;
                    break;
                }
            }
        }
        if (matchedRes == null && md5.Length != 32 && allowNameEnrich && !string.IsNullOrEmpty(el.FileName))
        {
            int hits = 0;
            for (int i = 0; i < resources.Count; i++)
            {
                var r = resources[i];
                if (string.Equals(r.FileName, el.FileName, StringComparison.OrdinalIgnoreCase))
                {
                    matchedRes = r;
                    hits++;
                }
            }
            if (hits != 1) matchedRes = null;
        }
        if (matchedRes == null) return md5;

        string eName = FirstNonEmpty(el.FileName, matchedRes.FileName);
        string eMime = FirstNonEmpty(el.MimeType, matchedRes.MimeType);
        string eMd5 = FirstNonEmpty(el.Md5, matchedRes.Md5);
        string eSize = FirstNonEmpty(el.FileSizeRaw, matchedRes.FileSizeRaw);
        return ResolveImageMd5(eName, eMime, eMd5, eSize, isFile, out fileSize, out fileExt);
    }

    private static void EmitQceParsedMessage(SourceImport ctx, QceMsgNode msg, long forwarder, string outerMsgId, int depth, string parentElemPath = "")
    {
        if (ctx == null || msg == null || depth > 6) return;
        if (!long.TryParse(msg.SenderUin, out long uin) || uin <= 0)
        {
            if (forwarder == 0 && HasValidArchiveMsgId(msg.Id) &&
                (!string.IsNullOrEmpty(msg.TimestampRaw) || !string.IsNullOrEmpty(msg.TimeStr) || (msg.Elements != null && msg.Elements.Count > 0)))
                ctx.ValidMessages++;
            return;
        }
        long t = ParseTimestampOrTime(msg.TimestampRaw, msg.TimeStr);
        long msgSelf = msg.SelfUin;
        string rawId = msg.Id;
        if (string.IsNullOrEmpty(rawId) && forwarder == 0)
            rawId = "anon-" + uin.ToString(CultureInfo.InvariantCulture) + "-" + t.ToString(CultureInfo.InvariantCulture) + "-" + (++ctx.MsgSeq).ToString(CultureInfo.InvariantCulture);
        string msgId = (outerMsgId != null ? outerMsgId + "/" : "") + rawId;
        RecordVisitedMsgId(ctx, rawId, msgId);
        if (forwarder == 0) { ctx.Messages++; ctx.ValidMessages++; }
        SourceImportAddPerson(ctx, uin, msg.SenderName, msg.SenderNick, t, msg.SenderNick.Length == 0);

        if (msg.Elements != null)
        {
            for (int i = 0; i < msg.Elements.Count; i++)
            {
                var el = msg.Elements[i];
                string elemPath = string.IsNullOrEmpty(parentElemPath)
                    ? "e" + i.ToString(CultureInfo.InvariantCulture)
                    : parentElemPath + "/e" + i.ToString(CultureInfo.InvariantCulture);
                if (string.Equals(el.Type, "reply", StringComparison.OrdinalIgnoreCase))
                {
                    long.TryParse(el.SenderUin, out long orig);
                    long origTime = ParseTimestampOrTime(el.TimestampRaw, el.TimeStr);
                    if (orig > 0) SourceImportAddPerson(ctx, orig, el.SenderName, "", origTime, true);
                    if (orig > 0 && el.PreviewElements != null)
                    {
                        for (int j = 0; j < el.PreviewElements.Count; j++)
                        {
                            var pe = el.PreviewElements[j];
                            bool isPeFile = string.Equals(pe.Type, "file", StringComparison.OrdinalIgnoreCase);
                            string md5 = ResolveImageMd5(pe.FileName, pe.MimeType, pe.Md5, pe.FileSizeRaw, isPeFile, out long psize, out string pext);
                            if (md5.Length == 32)
                                AddSighting(ctx, md5, orig, origTime, 'q', uin, msgId, psize, pext, msgSelf, elemPath + "/p" + j.ToString(CultureInfo.InvariantCulture));
                        }
                    }
                }
                else if (string.Equals(el.Type, "forward", StringComparison.OrdinalIgnoreCase))
                {
                    if (el.ForwardMessages != null)
                    {
                        long fwd = forwarder > 0 ? forwarder : uin;
                        for (int j = 0; j < el.ForwardMessages.Count; j++)
                            EmitQceParsedMessage(ctx, el.ForwardMessages[j], fwd, msgId, depth + 1, elemPath + "/m" + j.ToString(CultureInfo.InvariantCulture));
                    }
                }
                else if (string.Equals(el.Type, "image", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(el.Type, "file", StringComparison.OrdinalIgnoreCase))
                {
                    bool isFile = string.Equals(el.Type, "file", StringComparison.OrdinalIgnoreCase);
                    string md5 = ResolveStreamElementMd5WithEnrichment(el, isFile, !msg.HasReplyOrForward, msg.Resources, out long fsize, out string fext);
                    if (md5.Length == 32)
                        AddSighting(ctx, md5, uin, t, forwarder > 0 ? 'f' : 'd', forwarder, msgId, fsize, fext, msgSelf, elemPath);
                }
            }
        }

        if (!msg.HasElementsArray && !msg.HasReplyOrForward && forwarder == 0 && msg.Resources != null)
        {
            for (int i = 0; i < msg.Resources.Count; i++)
            {
                var r = msg.Resources[i];
                bool isFileRes = string.Equals(r.Type, "file", StringComparison.OrdinalIgnoreCase);
                string md5 = ResolveImageMd5(r.FileName, r.MimeType, r.Md5, r.FileSizeRaw, isFileRes, out long fsize, out string fext);
                if (md5.Length == 32)
                    AddSighting(ctx, md5, uin, t, 'd', 0, msgId, fsize, fext, msgSelf, "r" + i.ToString(CultureInfo.InvariantCulture));
            }
        }
    }

    private static void StreamJsonUtf8Chunks(Utf8ChunkSource source, QceStreamingJsonMachine machine, bool requireStructuredRoot)
    {
        byte[] buffer = new byte[QceStreamInitialBytes];
        int leftovers = 0;
        var state = new JsonReaderState(new JsonReaderOptions
        {
            MaxDepth = 200,
            CommentHandling = JsonCommentHandling.Disallow,
            AllowTrailingCommas = false
        });

        while (true)
        {
            int read = source.Read(buffer, leftovers, buffer.Length - leftovers);
            bool isFinalBlock = read == 0;
            int validBytes = leftovers + read;
            if (validBytes == 0 && isFinalBlock) break;

            var reader = new Utf8JsonReader(buffer.AsSpan(0, validBytes), isFinalBlock, state);
            while (reader.Read())
                machine.OnToken(ref reader);

            state = reader.CurrentState;
            int consumed = (int)reader.BytesConsumed;
            leftovers = validBytes - consumed;
            if (isFinalBlock) break;
            if (consumed == 0)
            {
                if (buffer.Length >= QceStreamMaxTokenBytes)
                    throw new InvalidDataException("JSON 单个字段或记录超过 16 MB 安全上限");
                Array.Resize(ref buffer, Math.Min(QceStreamMaxTokenBytes, buffer.Length * 2));
            }
            else if (leftovers > 0)
            {
                Buffer.BlockCopy(buffer, consumed, buffer, 0, leftovers);
            }
        }

        machine.VerifyComplete(requireStructuredRoot);
    }

    private static void ParseMacQceJsonStream(string filePath, Dictionary<string, string> extracted, RecleanseStaging staging = null)
    {
        var import = BeginSourceImport(filePath);
        using var source = new Utf8ChunkSource(filePath);
        var machine = new QceStreamingJsonMachine(import);
        StreamJsonUtf8Chunks(source, machine, requireStructuredRoot: true);
        if (staging != null) staging.Append(import);
        else CommitSourceImport(import, filePath, extracted);
    }

    private static void StreamJsonlFileIntoImport(string filePath, SourceImport import, bool allowEmptyFile)
    {
        using var source = new Utf8ChunkSource(filePath);
        byte[] readBuf = new byte[QceStreamInitialBytes];
        byte[] lineBuf = new byte[QceStreamInitialBytes];
        int lineLen = 0;
        int validLines = 0;
        bool hasStructuredHeader = false;
        var readerOpts = new JsonReaderOptions
        {
            MaxDepth = 200,
            CommentHandling = JsonCommentHandling.Disallow,
            AllowTrailingCommas = false
        };

        void ProcessLine(ReadOnlySpan<byte> span)
        {
            int start = 0;
            int end = span.Length;
            while (start < end && (span[start] == (byte)' ' || span[start] == (byte)'\t' || span[start] == (byte)'\r')) start++;
            if (end - start >= 3 && span[start] == 0xEF && span[start + 1] == 0xBB && span[start + 2] == 0xBF)
            {
                start += 3;
                while (start < end && (span[start] == (byte)' ' || span[start] == (byte)'\t' || span[start] == (byte)'\r')) start++;
            }
            while (end > start && (span[end - 1] == (byte)' ' || span[end - 1] == (byte)'\t' || span[end - 1] == (byte)'\r')) end--;
            if (end > start && span[end - 1] == (byte)',')
            {
                end--;
                while (end > start && (span[end - 1] == (byte)' ' || span[end - 1] == (byte)'\t' || span[end - 1] == (byte)'\r')) end--;
            }
            if (end <= start) return;

            var trimmed = span.Slice(start, end - start);
            byte[] wrappedBuf = null;
            if (trimmed.StartsWith("\"chatInfo\""u8))
            {
                int afterKey = "\"chatInfo\""u8.Length;
                while (afterKey < trimmed.Length && (trimmed[afterKey] == (byte)' ' || trimmed[afterKey] == (byte)'\t')) afterKey++;
                if (afterKey >= trimmed.Length || trimmed[afterKey] != (byte)':')
                    throw new InvalidDataException("无效的 chatInfo 行");
                wrappedBuf = ArrayPool<byte>.Shared.Rent(trimmed.Length + 2);
                wrappedBuf[0] = (byte)'{';
                trimmed.CopyTo(wrappedBuf.AsSpan(1));
                wrappedBuf[trimmed.Length + 1] = (byte)'}';
                trimmed = wrappedBuf.AsSpan(0, trimmed.Length + 2);
            }
            try
            {
                var machine = new QceStreamingJsonMachine(import);
                var reader = new Utf8JsonReader(trimmed, isFinalBlock: true, new JsonReaderState(readerOpts));
                while (reader.Read())
                    machine.OnToken(ref reader);
                machine.VerifyComplete(requireStructuredRoot: true);
                validLines++;
                if (machine.HasChatInfo) hasStructuredHeader = true;
            }
            finally
            {
                if (wrappedBuf != null) ArrayPool<byte>.Shared.Return(wrappedBuf);
            }
        }

        while (true)
        {
            int n = source.Read(readBuf, 0, readBuf.Length);
            if (n <= 0) break;
            int pos = 0;
            while (pos < n)
            {
                int nl = Array.IndexOf(readBuf, (byte)'\n', pos, n - pos);
                int segEnd = nl >= 0 ? nl : n;
                int segLen = segEnd - pos;
                if (segLen > 0)
                {
                    if (lineLen + segLen > QceStreamMaxTokenBytes)
                        throw new InvalidDataException("JSONL 单行超过 16 MB 安全上限");
                    if (lineLen + segLen > lineBuf.Length)
                    {
                        int nextSize = lineBuf.Length;
                        while (nextSize < lineLen + segLen)
                            nextSize = Math.Min(QceStreamMaxTokenBytes, nextSize * 2);
                        Array.Resize(ref lineBuf, nextSize);
                    }
                    Buffer.BlockCopy(readBuf, pos, lineBuf, lineLen, segLen);
                    lineLen += segLen;
                }
                if (nl >= 0)
                {
                    ProcessLine(lineBuf.AsSpan(0, lineLen));
                    lineLen = 0;
                    pos = nl + 1;
                }
                else
                {
                    pos = n;
                }
            }
        }

        if (lineLen > 0)
            ProcessLine(lineBuf.AsSpan(0, lineLen));

        if (!allowEmptyFile && validLines == 0 && !hasStructuredHeader)
            throw new InvalidDataException("JSONL 文件没有有效的 QCE 记录");
    }

    private static void ParseMacQceJsonlStream(string filePath, Dictionary<string, string> extracted, RecleanseStaging staging = null)
    {
        var import = BeginSourceImport(filePath);
        StreamJsonlFileIntoImport(filePath, import, allowEmptyFile: false);
        if (staging != null) staging.Append(import);
        else CommitSourceImport(import, filePath, extracted);
    }

    private static int CompareNaturalNames(string a, string b)
    {
        int ia = 0, ib = 0;
        while (ia < a.Length && ib < b.Length)
        {
            char ca = a[ia], cb = b[ib];
            if (char.IsDigit(ca) && char.IsDigit(cb))
            {
                while (ia < a.Length && a[ia] == '0') ia++;
                while (ib < b.Length && b[ib] == '0') ib++;
                int sa = ia, sb = ib;
                while (ia < a.Length && char.IsDigit(a[ia])) ia++;
                while (ib < b.Length && char.IsDigit(b[ib])) ib++;
                int lenCmp = (ia - sa).CompareTo(ib - sb);
                if (lenCmp != 0) return lenCmp;
                for (int k = 0; k < ia - sa; k++)
                {
                    int d = a[sa + k].CompareTo(b[sb + k]);
                    if (d != 0) return d;
                }
            }
            else
            {
                int c = char.ToLowerInvariant(ca).CompareTo(char.ToLowerInvariant(cb));
                if (c != 0) return c;
                ia++; ib++;
            }
        }
        return a.Length.CompareTo(b.Length);
    }

    private static string ResolveBundleChunkPath(string canonBundleDir, string entry)
    {
        string rel = (entry ?? "").Trim().Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        if (string.IsNullOrEmpty(rel))
            throw new InvalidDataException("manifest.json 包含空分片路径");
        if (Path.IsPathRooted(rel))
            throw new InvalidDataException("manifest.json 分片路径不能为绝对路径：" + entry);

        string bundlePrefix = DirectoryPrefix(canonBundleDir);
        string cand = Path.GetFullPath(Path.Combine(canonBundleDir, rel));
        if (!cand.StartsWith(bundlePrefix, PathComparison))
            throw new InvalidDataException("manifest.json 分片路径越界：" + entry);

        if (!File.Exists(cand) && rel.IndexOf(Path.DirectorySeparatorChar) < 0)
        {
            string subCand = Path.GetFullPath(Path.Combine(canonBundleDir, "chunks", rel));
            if (subCand.StartsWith(bundlePrefix, PathComparison) && File.Exists(subCand))
                cand = subCand;
        }
        if (!File.Exists(cand))
            throw new FileNotFoundException("缺失分片文件：" + entry, cand);

        string canonChunk = NativeMethods.ResolveExistingPath(cand);
        if (!canonChunk.StartsWith(bundlePrefix, PathComparison))
            throw new InvalidDataException("manifest.json 分片符号链接越界：" + entry);
        return canonChunk;
    }

    private static void ParseMacQceBundleStream(string bundleDir, Dictionary<string, string> extracted, RecleanseStaging staging = null)
    {
        string canonBundle = NativeMethods.ResolveExistingPath(bundleDir);
        string manifestPath = Path.Combine(canonBundle, "manifest.json");
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException("导出包缺少 manifest.json", manifestPath);

        var manifest = new QceManifestDraft();
        using (var source = new Utf8ChunkSource(manifestPath))
        {
            var machine = new QceStreamingJsonMachine(null, manifest);
            StreamJsonUtf8Chunks(source, machine, requireStructuredRoot: false);
        }
        if (!manifest.HasChatInfo && !manifest.HasChunks)
            throw new InvalidDataException("manifest.json 缺少有效的 chatInfo 或 chunks 字段");

        var import = BeginSourceImport(canonBundle);
        if (manifest.HasChatInfo && manifest.ChatInfo != null)
        {
            SourceImportSetChatInfo(
                import,
                manifest.ChatInfo.Type, manifest.ChatInfo.PeerUid, manifest.ChatInfo.PeerUin,
                manifest.ChatInfo.GroupId, manifest.ChatInfo.GroupCode, manifest.ChatInfo.Uin,
                manifest.ChatInfo.Name, manifest.ChatInfo.GroupName, manifest.ChatInfo.SelfUin);
        }
        if (!string.IsNullOrEmpty(manifest.SelfUin))
            SourceImportSetSelfUin(import, manifest.SelfUin);

        var chunkFiles = new List<string>();
        if (manifest.HasChunks)
        {
            foreach (string c in manifest.Chunks)
                chunkFiles.Add(ResolveBundleChunkPath(canonBundle, c));
        }
        else
        {
            string chunksDir = Path.Combine(canonBundle, "chunks");
            if (!Directory.Exists(chunksDir))
                throw new DirectoryNotFoundException("导出包缺少 chunks 目录：" + chunksDir);
            var rawFiles = Directory.GetFiles(chunksDir)
                .Where(f => !string.IsNullOrEmpty(Path.GetFileName(f)) &&
                            !Path.GetFileName(f).StartsWith(".", StringComparison.Ordinal) &&
                            Path.GetExtension(f).Equals(".jsonl", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => Path.GetFileName(f), Comparer<string>.Create(CompareNaturalNames))
                .ToList();
            foreach (string rf in rawFiles)
                chunkFiles.Add(ResolveBundleChunkPath(canonBundle, Path.Combine("chunks", Path.GetFileName(rf))));
        }

        foreach (string chunk in chunkFiles)
            StreamJsonlFileIntoImport(chunk, import, allowEmptyFile: true);

        if (staging != null) staging.Append(import);
        else CommitSourceImport(import, canonBundle, extracted);
    }
}

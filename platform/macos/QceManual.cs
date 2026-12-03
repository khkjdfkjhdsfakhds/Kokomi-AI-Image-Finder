using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace TiefseeFilterApp;

internal static partial class Program
{
    private const string MacQceGuide = "macOS 版支持导入 QCE 聊天记录。请在可用的 QCE 中导出包含图片文件名或 MD5 的记录，将文件复制到 Mac，选择导出目录同步，或手动导入 JSON、HTML、TXT、CSV。Windows 版 QCE / NapCat 的 QQ 自动开关和导出控制在 macOS 上不可用。";

    private static Dictionary<string, object> MacQceUnsupported()
        => new() { { "code", "unsupported_platform" }, { "error", MacQceGuide }, { "export_dir", _config.qce_export_dir } };

    private static Dictionary<string, object> GetQceStatus() => new()
    {
        { "configured", Directory.Exists(_config.qce_export_dir) }, { "dir", _config.qce_export_dir ?? "" },
        { "edition", "manual" }, { "running", false }, { "api_ok", false }, { "port_up", false },
        { "auto_control", false }, { "export_dir", _config.qce_export_dir ?? "" }, { "guidance", MacQceGuide },
        { "accounts", Array.Empty<string>() }, { "job", new Dictionary<string, object> { { "running", false } } }
    };

    private static Dictionary<string, object> FindQceForUi()
        => new() { { "ok", true }, { "edition", "manual" }, { "guidance", MacQceGuide },
            { "export_dir", _config.qce_export_dir }, { "candidates", Array.Empty<object>() } };

    private static Dictionary<string, object> SaveQceSettings(Dictionary<string, object> body)
    {
        if (body.ContainsKey("qce_export_dir") || body.ContainsKey("export_dir"))
        {
            string path = GetBodyStr(body, "qce_export_dir", GetBodyStr(body, "export_dir", "")).Trim();
            if (path.Length > 0 && (!Path.IsPathRooted(path) || !Directory.Exists(path)))
                return new() { { "error", "请选择存在的 QCE 导出目录。" } };
            _config.qce_export_dir = path.Length > 0 ? NormDir(path) : DefaultQceExportsDir;
        }
        if (body.ContainsKey("auto_sync_qce")) _config.auto_sync_qce = GetBodyBool(body, "auto_sync_qce", true);
        _config.qce_auto_control = false;
        SaveConfig();
        return new() { { "ok", true }, { "status", GetQceStatus() }, { "export_dir", _config.qce_export_dir }, { "auto_control", false } };
    }

    private static Dictionary<string, object> GetQceGroupsForUi()
    {
        List<object> groups;
        lock (_srcLock)
        {
            EnsureSourcesLoadedLocked();
            groups = _groups.Where(group => group.Key > 0).OrderBy(group => group.Value.Name)
                .Select(group => (object)new Dictionary<string, object>
                {
                    { "code", group.Key.ToString(CultureInfo.InvariantCulture) }, { "name", group.Value.Name },
                    { "known", true }, { "in_qce", false }, { "checked", false }, { "last_export", "" }
                }).ToList();
        }
        return new() { { "api_up", false }, { "groups", groups }, { "guidance", MacQceGuide } };
    }
}

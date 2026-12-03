using System;
using System.IO;
using System.Text.RegularExpressions;

namespace TiefseeFilterApp;

internal static partial class Program
{
    private static readonly Regex MacNtAccount = new(@"^nt_qq(?:_[A-Za-z0-9_-]{1,120})?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex MacNtPic = new(
        @"(?:^|/)(?:(?<qq>[1-9]\d{4,11})/)?(?<account>nt_qq(?:_[A-Za-z0-9_-]{1,120})?)/nt_data/Pic(?:/(?<month>\d{4}-\d{2}))?(?:/|$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static string MacPicDirOf(string root, string account)
    {
        string dir = Path.Combine(root, account);
        return MacNtAccount.IsMatch(account) ? Path.Combine(dir, "nt_data", "Pic") :
            Path.Combine(dir, "nt_qq", "nt_data", "Pic");
    }

    private static bool IsMacQqAccount(string account)
        => QqAccountDirRe.IsMatch(account) || MacNtAccount.IsMatch(account);

    private static string NormalizeMacQqRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)) return null;
        string root = NormDir(path);
        if (!Directory.Exists(root)) return null;
        var pic = MacNtPic.Match(root);
        if (pic.Success)
        {
            root = root.Substring(0, pic.Index + (pic.Value.StartsWith("/") ? 1 : 0));
            return QqAccountsUnder(root).Count > 0 ? TrimDirectoryEnd(root) : null;
        }

        if (QqAccountsUnder(root).Count > 0) return root;
        string parent = Path.GetDirectoryName(root);
        if (IsMacQqAccount(Path.GetFileName(root)) && parent != null && QqAccountsUnder(parent).Count > 0) return parent;
        string inside = Path.Combine(root, "Tencent Files");
        return QqAccountsUnder(inside).Count > 0 ? inside : null;
    }

    private static void AddMacQqRoots(Action<string, string> add)
    {
        string library = Path.Combine(UserHome, "Library");
        string container = Path.Combine(library, "Containers", "com.tencent.qq", "Data");
        add(Path.Combine(container, "Library", "Application Support", "QQ"), "macOS QQ 容器");
        add(Path.Combine(container, "Documents", "Tencent Files"), "macOS QQ 容器");
        add(Path.Combine(container, "Documents", "QQ"), "macOS QQ 容器");
        add(Path.Combine(library, "Application Support", "QQ"), "macOS QQ 数据");
        add(Path.Combine(UserHome, "Documents", "Tencent Files"), "文稿中的 Tencent Files");
        add(Path.Combine(UserHome, "Tencent Files"), "用户目录中的 Tencent Files");
    }

    private static bool ParseMacQqPicPath(string path, out string qq, out string month)
    {
        var match = MacNtPic.Match(path ?? "");
        qq = match.Groups["qq"].Success ? match.Groups["qq"].Value : match.Groups["account"].Value;
        month = match.Groups["month"].Value;
        return match.Success;
    }

    private static string MacQqAccountLabel(string account, string nickname)
    {
        if (QqAccountDirRe.IsMatch(account)) return nickname.Length > 0 ? nickname + "（" + account + "）" : "QQ " + account;
        return "QQ 容器账号 · " + (account.Length > 15 ? account.Substring(7, 8) : account);
    }
}

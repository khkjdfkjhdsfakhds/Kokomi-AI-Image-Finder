using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace TiefseeFilterApp;

internal static partial class Program
{
    private static readonly Regex MacNtAccount = new(@"^nt_qq(?:_[A-Za-z0-9_-]{1,120})?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex MacNtPic = new(
        @"(?:^|/)(?:(?<qq>[1-9]\d{4,11})/)?(?<account>nt_qq(?:_[A-Za-z0-9_-]{1,120})?)/nt_data/Pic(?:/(?<month>\d{4}-\d{2}))?(?:/|$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex MacNtDataPathRe = new(
        @"(?:^|/)(?:(?<qq>[1-9]\d{4,11})(?:/nt_qq)?|(?<account>nt_qq(?:_[A-Za-z0-9_-]{1,120})?))/nt_data/(?<kind>Pic|File|dataline)(?:/(?<subpath>.*))?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex MacNtAccountRootRe = new(
        @"(?:^|/)(?:(?<qq>[1-9]\d{4,11})(?:/nt_qq)?|(?<account>nt_qq(?:_[A-Za-z0-9_-]{1,120})?))(?:/(?<ntdata>nt_data))?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static string MacNtDataDirOf(string root, string account)
    {
        string dir = Path.Combine(root, account);
        return MacNtAccount.IsMatch(account) ? Path.Combine(dir, "nt_data") :
            Path.Combine(dir, "nt_qq", "nt_data");
    }

    private static string MacPicDirOf(string root, string account)
    {
        return Path.Combine(MacNtDataDirOf(root, account), "Pic");
    }

    private static bool IsMacQqAccount(string account)
        => QqAccountDirRe.IsMatch(account) || MacNtAccount.IsMatch(account);

    private static string[] ReadMacQqDirectories(string path, Action onPermissionDenied)
    {
        try { return Directory.GetDirectories(path); }
        catch (UnauthorizedAccessException) { onPermissionDenied?.Invoke(); }
        catch (IOException) { }
        catch (ArgumentException) { }
        return null;
    }

    private static List<string> ResolveMacAccountSubRoots(string root, string account, Action onPermissionDenied = null)
    {
        var list = new List<string>(3);
        if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(account)) return list;
        string ntData = MacNtDataDirOf(root, account);
        if (Directory.Exists(ntData) && ReadMacQqDirectories(ntData, onPermissionDenied) == null)
            return list;
        foreach (string subName in new[] { "Pic", "File", "dataline" })
        {
            string sub = Path.Combine(ntData, subName);
            if (!Directory.Exists(sub)) continue;
            if (ReadMacQqDirectories(sub, onPermissionDenied) != null)
                list.Add(NormDir(sub));
        }
        return list;
    }

    private static List<string> QqAccountsUnder(string root, Action onPermissionDenied = null)
    {
        var accounts = new List<string>();
        foreach (string path in ReadMacQqDirectories(root, onPermissionDenied) ?? Array.Empty<string>())
        {
            string account = Path.GetFileName(path);
            if (IsMacQqAccount(account) && ResolveMacAccountSubRoots(root, account, onPermissionDenied).Count > 0)
                accounts.Add(account);
        }
        return accounts;
    }

    private static string NormalizeMacQqRoot(string path, Action onPermissionDenied = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)) return null;
        string root = NormDir(path);
        var dataMatch = MacNtDataPathRe.Match(root);
        if (dataMatch.Success)
        {
            root = root.Substring(0, dataMatch.Index + (dataMatch.Value.StartsWith("/") ? 1 : 0));
            return QqAccountsUnder(root, onPermissionDenied).Count > 0 ? TrimDirectoryEnd(root) : null;
        }
        var acctMatch = MacNtAccountRootRe.Match(root);
        if (acctMatch.Success)
        {
            string candidateContainer = TrimDirectoryEnd(root.Substring(0, acctMatch.Index + (acctMatch.Value.StartsWith("/") ? 1 : 0)));
            if (!string.IsNullOrEmpty(candidateContainer) && QqAccountsUnder(candidateContainer, onPermissionDenied).Count > 0)
                return candidateContainer;
        }

        if (QqAccountsUnder(root, onPermissionDenied).Count > 0) return root;
        string parent = Path.GetDirectoryName(root);
        if (IsMacQqAccount(Path.GetFileName(root)) && parent != null && QqAccountsUnder(parent, onPermissionDenied).Count > 0) return parent;
        foreach (string inside in new[]
        {
            Path.Combine(root, "Tencent Files"),
            Path.Combine(root, "Library", "Application Support", "QQ"),
            Path.Combine(root, "Documents", "Tencent Files"),
            Path.Combine(root, "Documents", "QQ"),
            Path.Combine(root, "Data", "Library", "Application Support", "QQ"),
            Path.Combine(root, "Data", "Documents", "Tencent Files"),
            Path.Combine(root, "Data", "Documents", "QQ")
        })
            if (QqAccountsUnder(inside, onPermissionDenied).Count > 0) return inside;
        return null;
    }

    private sealed class MacQqProbeResult
    {
        public string Root;
        public bool Denied;
    }

    private static readonly ConcurrentDictionary<string, Task<MacQqProbeResult>> _macRootProbes = new(PathComparer);

    private static string NormalizeMacQqRootBounded(string path, int timeoutMs, Action onPermissionDenied)
    {
        string key = NormDir(path);
        bool reused = false;
        Task<MacQqProbeResult> task;
        if (_macRootProbes.TryGetValue(key, out var existing) && !existing.IsCompleted)
        {
            task = existing;
            reused = true;
        }
        else
        {
            task = Task.Run(() =>
            {
                bool denied = false;
                string root = NormalizeMacQqRoot(path, () => denied = true);
                return new MacQqProbeResult { Root = root, Denied = denied };
            });
            _macRootProbes[key] = task;
        }

        int waitMs = reused ? Math.Min(timeoutMs, 300) : timeoutMs;
        if (task.Wait(waitMs))
        {
            ((ICollection<KeyValuePair<string, Task<MacQqProbeResult>>>)_macRootProbes)
                .Remove(new KeyValuePair<string, Task<MacQqProbeResult>>(key, task));
            var result = task.Result;
            if (result.Denied) onPermissionDenied?.Invoke();
            return result.Root;
        }

        task.ContinueWith(
            t => ((ICollection<KeyValuePair<string, Task<MacQqProbeResult>>>)_macRootProbes)
                .Remove(new KeyValuePair<string, Task<MacQqProbeResult>>(key, t)),
            TaskContinuationOptions.ExecuteSynchronously);
        LogWarn("探测 QQ 目录超时（可能正在等待系统文件访问授权）：" + path);
        onPermissionDenied?.Invoke();
        return null;
    }

    private static void AddMacQqRoots(Action<string, string> addRoot, Action onPermissionDenied)
    {
        // Keep discovery relative to the supplied home, even when that home has no QQ data.
        // In particular, don't fall back to the login user's home in an isolated run.
        string home = Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrEmpty(home) || !Path.IsPathFullyQualified(home)) return;

        string library = Path.Combine(home, "Library");
        string container = Path.Combine(library, "Containers", "com.tencent.qq", "Data");
        foreach (string path in new[]
        {
            Path.Combine(container, "Library", "Application Support", "QQ"),
            Path.Combine(container, "Documents", "Tencent Files"),
            Path.Combine(container, "Documents", "QQ")
        })
            addRoot(NormalizeMacQqRoot(path, onPermissionDenied), "macOS QQ 容器");

        addRoot(NormalizeMacQqRoot(Path.Combine(library, "Application Support", "QQ"), onPermissionDenied), "macOS QQ 数据");
        addRoot(NormalizeMacQqRootBounded(Path.Combine(home, "Documents", "Tencent Files"), 2500, onPermissionDenied), "文稿中的 Tencent Files");
        addRoot(NormalizeMacQqRoot(Path.Combine(home, "Tencent Files"), onPermissionDenied), "用户目录中的 Tencent Files");
    }

    private static bool ParseMacQqDataPath(string path, out string containerRoot, out string account, out string dataKind, out string month, out string subpath)
    {
        containerRoot = ""; account = ""; dataKind = ""; month = ""; subpath = "";
        if (string.IsNullOrWhiteSpace(path)) return false;
        string norm = TrimDirectoryEnd(path.Trim()).Replace('\\', '/');
        var m = MacNtDataPathRe.Match(norm);
        if (m.Success)
        {
            containerRoot = TrimDirectoryEnd(norm.Substring(0, m.Index + (m.Value.StartsWith("/") ? 1 : 0)));
            account = m.Groups["qq"].Success ? m.Groups["qq"].Value : m.Groups["account"].Value;
            dataKind = m.Groups["kind"].Value.ToLowerInvariant();
            subpath = m.Groups["subpath"].Value;
            if (dataKind == "pic" && subpath.Length >= 7 && PicMonthRe.IsMatch(subpath.Substring(0, 7)) && (subpath.Length == 7 || subpath[7] == '/'))
                month = subpath.Substring(0, 7);
            return true;
        }
        var am = MacNtAccountRootRe.Match(norm);
        if (am.Success)
        {
            containerRoot = TrimDirectoryEnd(norm.Substring(0, am.Index + (am.Value.StartsWith("/") ? 1 : 0)));
            account = am.Groups["qq"].Success ? am.Groups["qq"].Value : am.Groups["account"].Value;
            dataKind = am.Groups["ntdata"].Success ? "nt_data" : "account";
            return true;
        }
        return false;
    }

    private static bool TryGetMacQqNtDataParent(string root, out string ntDataDir, out string accountId)
    {
        ntDataDir = ""; accountId = "";
        if (string.IsNullOrWhiteSpace(root)) return false;
        if (!ParseMacQqDataPath(root, out string containerRoot, out string account, out string dataKind, out _, out string subpath))
            return false;
        if (string.IsNullOrEmpty(containerRoot) || string.IsNullOrEmpty(account)) return false;
        if ((dataKind == "pic" || dataKind == "file" || dataKind == "dataline") && string.IsNullOrEmpty(subpath))
        {
            ntDataDir = NormDir(MacNtDataDirOf(containerRoot, account));
            accountId = account;
            return !string.IsNullOrEmpty(ntDataDir);
        }
        if (dataKind == "nt_data")
        {
            ntDataDir = NormDir(MacNtDataDirOf(containerRoot, account));
            accountId = account;
            return !string.IsNullOrEmpty(ntDataDir);
        }
        return false;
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
        if (account != null && account.StartsWith("nt_qq_", StringComparison.OrdinalIgnoreCase))
            return "QQ 容器账号 · " + (account.Length >= 14 ? account.Substring(6, 8) : account);
        return account ?? "";
    }

    private static readonly Regex FavAccountSuffixRe = new(@"\s*·\s*(?:全部月份|\d{4}-\d{2})$", RegexOptions.Compiled);

    private static string FriendlyQqAccountLabel(string account, string picPath, string nickname)
    {
        string normPic = NormDir(picPath);
        string fallback = MacQqAccountLabel(account, nickname);
        var favs = FolderFavsSnapshot();
        string secondaryCandidate = "";
        foreach (var fav in favs)
        {
            if (fav == null || string.IsNullOrEmpty(fav.name) || string.Equals(fav.kind, "qq_all", StringComparison.OrdinalIgnoreCase) || string.Equals(fav.kind, "qq_multi", StringComparison.OrdinalIgnoreCase)) continue;
            string cleaned = FavAccountSuffixRe.Replace(fav.name.Trim(), "").Trim();
            if (cleaned.Length == 0 || cleaned.StartsWith("QQ 容器账号 · ", StringComparison.Ordinal)) continue;
            if (!string.IsNullOrEmpty(normPic) && string.Equals(NormDir(fav.path), normPic, PathComparison))
                return cleaned;
            if (secondaryCandidate.Length == 0 && !string.IsNullOrEmpty(account))
            {
                if (string.Equals(fav.qq, account, StringComparison.OrdinalIgnoreCase))
                    secondaryCandidate = cleaned;
                else if (ParseMacQqDataPath(fav.path, out _, out string favAcc, out _, out _, out _) && string.Equals(favAcc, account, StringComparison.OrdinalIgnoreCase))
                    secondaryCandidate = cleaned;
            }
        }
        return secondaryCandidate.Length > 0 ? secondaryCandidate : fallback;
    }

    private static AccountDescriptor ResolveAccountDescriptorForRoot(string root)
    {
        string norm = NormDir(root);
        if (ParseMacQqDataPath(norm, out string cRoot, out string acctId, out _, out _, out _))
        {
            string picRef = string.IsNullOrEmpty(cRoot) ? norm : NormDir(MacPicDirOf(cRoot, acctId));
            string nick = QqNickOf(acctId);
            return new AccountDescriptor
            {
                Id = acctId,
                Label = FriendlyQqAccountLabel(acctId, picRef, nick),
                Root = norm,
                Prefix = DirectoryPrefix(norm)
            };
        }
        string name = Path.GetFileName(norm);
        if (string.IsNullOrEmpty(name)) name = norm;
        return new AccountDescriptor
        {
            Id = norm,
            Label = name,
            Root = norm,
            Prefix = DirectoryPrefix(norm)
        };
    }
}

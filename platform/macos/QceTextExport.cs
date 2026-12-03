using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.VisualBasic.FileIO;

namespace TiefseeFilterApp;

internal static partial class Program
{
    private static readonly Regex QceTextSender = new(
        @"^\s*(?<time>\d{4}[-/]\d{1,2}[-/]\d{1,2}\s+\d{1,2}:\d{2}(?::\d{2})?)\s+(?<nick>.*?)\s*[（(<](?<qq>[1-9]\d{4,11})(?:@qq\.com)?[）)>]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex QceHtmlAttribute = new(
        @"\bdata-(?<key>nick(?:name)?|name|time(?:stamp)?|uin|qq)\s*=\s*[""'](?<value>[^""']*)[""']",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static void ParseMacQceText(string path, Dictionary<string, string> extracted)
    {
        var context = BeginSourceImport(path);
        if (Path.GetExtension(path).Equals(".csv", StringComparison.OrdinalIgnoreCase) &&
            ParseMacQceCsv(path, context, extracted))
        {
            CommitSourceImport(context, path);
            return;
        }
        using var reader = OpenReaderAutoEncoding(path);
        string qq = "", nickname = "", date = "";
        bool inScript = false;
        int lineNumber = 0;
        string line;
        while ((line = reader.ReadLine()) != null)
        {
            lineNumber++;
            if (line.IndexOf("<script", StringComparison.OrdinalIgnoreCase) >= 0 ||
                line.IndexOf("<style", StringComparison.OrdinalIgnoreCase) >= 0) inScript = true;
            if (inScript)
            {
                if (line.IndexOf("</script>", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    line.IndexOf("</style>", StringComparison.OrdinalIgnoreCase) >= 0) inScript = false;
                continue;
            }
            var header = QceTextSender.Match(line);
            if (header.Success)
            {
                qq = header.Groups["qq"].Value;
                nickname = header.Groups["nick"].Value;
                date = header.Groups["time"].Value;
            }
            else
            {
                var sender = KeyQqRe.Match(line);
                if (!sender.Success && (line.IndexOf("sender", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    line.IndexOf("nickname", StringComparison.OrdinalIgnoreCase) >= 0))
                    sender = ParenQqRe.Match(line);
                if (sender.Success && !IsLikelyDate(sender.Groups[1].Value))
                {
                    qq = sender.Groups[1].Value;
                    nickname = date = "";
                }
                foreach (Match attribute in QceHtmlAttribute.Matches(line))
                {
                    string value = WebUtility.HtmlDecode(attribute.Groups["value"].Value);
                    switch (attribute.Groups["key"].Value.ToLowerInvariant())
                    {
                        case "nick": case "nickname": case "name": nickname = value; break;
                        case "time": case "timestamp": date = value; break;
                    }
                }
            }
            AddTextSightings(context, extracted, qq, nickname, date, line, lineNumber);
        }
        CommitSourceImport(context, path);
    }

    private static bool ParseMacQceCsv(string path, SourceImport context, Dictionary<string, string> extracted)
    {
        using var reader = OpenReaderAutoEncoding(path);
        using var csv = new TextFieldParser(reader);
        csv.SetDelimiters(",");
        csv.HasFieldsEnclosedInQuotes = true;
        string[] header = csv.ReadFields();
        if (header == null) return false;
        int qq = FindCsvColumn(header, "sender_qq", "senderUin", "uin", "qq", "发送者QQ", "QQ号");
        int nick = FindCsvColumn(header, "sender_name", "nickname", "senderName", "昵称", "发送者");
        int date = FindCsvColumn(header, "time", "timestamp", "date", "时间", "发送时间");
        int group = FindCsvColumn(header, "group_id", "groupId", "groupCode", "群号");
        int groupName = FindCsvColumn(header, "group_name", "groupName", "群名");
        if (qq < 0) return false;
        int row = 0;
        var contexts = new Dictionary<long, SourceImport>();
        while (!csv.EndOfData)
        {
            row++;
            string[] fields;
            try { fields = csv.ReadFields(); }
            catch (MalformedLineException) { continue; }
            if (fields == null) continue;
            var target = context;
            if (long.TryParse(CsvValue(fields, group), out long id) && id > 0 && id != context.Group)
            {
                if (!contexts.TryGetValue(id, out target))
                    contexts.Add(id, target = new SourceImport { Group = id, GroupName = CsvValue(fields, groupName) });
            }
            else if (target.GroupName.Length == 0) target.GroupName = CsvValue(fields, groupName);
            AddTextSightings(target, extracted, CsvValue(fields, qq), CsvValue(fields, nick), CsvValue(fields, date),
                string.Join(" ", fields), row);
        }
        foreach (var entry in contexts.Values) CommitSourceImport(entry, path);
        return true;
    }

    private static int FindCsvColumn(string[] header, params string[] names)
        => Array.FindIndex(header, value => names.Contains(value.Trim(), StringComparer.OrdinalIgnoreCase));

    private static string CsvValue(string[] row, int column)
        => column >= 0 && column < row.Length ? row[column] : "";

    private static void AddTextSightings(SourceImport context, Dictionary<string, string> extracted,
        string qq, string nickname, string date, string line, int row)
    {
        if (!PureQqRe.IsMatch(qq) || !long.TryParse(qq, out long sender)) return;
        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ExtractImageKeysFromString(line, qq, keys);
        if (keys.Count == 0) return;
        foreach (var key in keys) extracted[key.Key] = key.Value;

        long time = 0;
        if (long.TryParse(date, out long unix)) time = unix > 100000000000L ? unix / 1000 : unix;
        else if (DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var stamp))
            time = stamp.ToUnixTimeSeconds();
        UpdatePerson(sender, context.Group, nickname, nickname, time, nickname.Length == 0);
        context.Messages++;
        foreach (string key in keys.Keys)
            if (key.Length == 32 && Hex32Re.IsMatch(key))
                AddSighting(context, key.ToLowerInvariant(), sender, time, 'd', 0, $"export-{context.Group}-{time}-{row}");
    }
}

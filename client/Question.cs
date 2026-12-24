using System;
using System.Text.RegularExpressions;
using System.Linq;
using System.Collections.Generic;

namespace Desk;

public record BankItem(int id, string name);
public record Question(string type, string stem, string[] options, int blanks = 0)
{
    static readonly string[] Kinds = { "", "single", "multi", "judge", "blank", "short" };
    static readonly string[] Names = { "", "单选", "多选", "判断", "填空", "简答" };
    public static Question ParseOcr(string text, int selected)
    {
        var q = Parse(text, selected);
        if (q.type != "blank") return q;
        // OCR can render one blank as one or more underscores or empty brackets.
        string stem = Regex.Replace(q.stem, @"_{2,}|(?<![A-Za-z0-9])_(?![A-Za-z0-9])|[（(]\s*[）)]", "____");
        return q with { stem = stem };
    }

    public static Question Parse(string text, int selected)
    {
        string kind = Kinds[selected];
        string stem = "";
        var opts = new List<string>();
        foreach (string raw in text.Replace("\r", "").Split('\n'))
        {
            string s = Regex.Replace(raw.Trim(), @"^[☑☐○●◯□√✓◎■◇]\s*", "").Trim();
            if (s.Length == 0 || Regex.IsMatch(s, @"^(?:上[一1]题|下一题|交卷|剩余时间|倒计时|答题卡|在这里作答|第\s*\d+\s*题\s*/|登录用户|考生姓名|载入中|提交答案)")) continue;
            s = Regex.Replace(s, @"^第\s*\d+\s*题\s*[：:、.]?\s*", "");
            var title = Regex.Match(s, @"^[【\[(（]?(单选|多选|判断|填空|简答)题[】\])）]?\s*[:：]?\s*(?:[（(]\s*\d+(?:\.\d+)?\s*分[）)])?\s*");
            if (title.Success) { if (kind == "") kind = Kinds[Array.IndexOf(Names, title.Groups[1].Value)]; s = s[title.Length..].Trim(); }
            if (s.Length == 0) continue;
            if (kind is "blank" or "short" && s.Contains("在这里作答")) continue;
            var m = Regex.Match(s, @"^(?:[口0O〇囗◉☒●☐]\s*)?([A-La-lＡ-Ｌ])(?:[.．、:：)）]\s*|\s+)(.+)$");
            if (m.Success)
            {
                int index = char.ToUpperInvariant(m.Groups[1].Value.Normalize(System.Text.NormalizationForm.FormKC)[0]) - 'A';
                if (index != opts.Count) throw new FormatException("选项序号不连续");
                opts.Add(m.Groups[2].Value.Trim());
            }
            else if (opts.Count > 0)
            {
                if (s is "正确" or "错误" or "对" or "错") opts.Add(s);
                else opts[^1] += s;
            }
            else if (kind == "judge" && s is "正确" or "错误" or "对" or "错") opts.Add(s);
            else if (!Regex.IsMatch(s, @"^[（(]?\d+(\.\d+)?\s*分[）)]?$")) stem += s;
        }
        if (kind == "") kind = opts.Count >= 2 ? "single" : stem.Contains("__") ? "blank" : "";
        if (kind == "" || stem.Length < 2 || (kind is "single" or "multi" && opts.Count < 2) || opts.Distinct().Count() != opts.Count || opts.Count > 12 ||
         (kind is "short" or "blank" && opts.Count > 0) || (kind == "judge" && opts.Count == 1))
            throw new FormatException("未识别到完整题目，请调整框选范围、指定题型或使用 AI 识图");
        return new(kind, stem, opts.ToArray());
    }
}
public record Result(Question question, string[] answers, string explanation, string source)
{
    public string Render(int view)
    {
        var q = question;
        string[] parts = answers.Select((a, i) =>
        {
            if (q.options.Length == 0) return answers.Length > 1 ? $"{i + 1}. {a}" : a;
            int at = Array.IndexOf(q.options, a);
            if (at < 0) throw new FormatException("选项无法对应，请重新识别");
            return ((char)('A' + at)).ToString() + (view == 0 ? "" : " " + a);
        }).ToArray();
        string text = string.Join(view == 0 ? "、" : "\n", parts);
        return view switch { 2 => text + "\n" + explanation + "\n来源 · " + source, 3 => q.stem + "\n" + text, _ => text };
    }
}

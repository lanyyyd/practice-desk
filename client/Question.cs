#nullable enable
using System;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using System.Linq;
using System.Collections.Generic;

namespace Desk;

public record BankItem(int id, string name);
public record Question(string type, string stem, string[] options, int blanks = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? kind = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool inferred = false)
{
    static readonly string[] Kinds = { "", "single", "multi", "judge", "blank", "short" };
    static readonly string[] Names = { "", "单选", "多选", "判断", "填空", "简答" };
    // Only discard recognizable page chrome. Keep the raw subject text,
    // negation, values, units and option bodies for the server's local match.
    static readonly Regex Header = new(
        @"^(?:(?:课程|章节|科目|试卷|练习|考试)(?:名称|标题)[：:]|(?:姓名|学号|准考证号|考生编号)[：:]|第[一二三四五六七八九十百\d]+[章节]\s+[^。？?]*$|.{0,120}\s[-–—]\s(?:Google Chrome|Microsoft Edge|Mozilla Firefox)$|.{0,60}(?:章节练习|单元测试|模拟试卷|在线练习|随堂测验)$|(?:收藏本题|标记本题|返回列表|清除选择|查看解析|重新作答)$)");
    static readonly Regex Trailing = new(
        @"(?:\s*(?:上一题|下一题|交卷|答题卡|收藏本题|提交答案|标记本题|返回列表|(?:剩余时间|倒计时)\s*[:：]?\s*\d{1,2}[:：]\d{2}(?:[:：]\d{2})?|[（(【\[]\s*(?:本题\s*)?\d+(?:\.\d+)?\s*分\s*[）)】\]]))+$");
    static readonly Regex Number = new(
        @"^(?:第\s*\d+\s*题\s*[：:、.]?|[\[【（(]\d{1,3}[\]】）)]|\d{1,3}\s*[、．.](?!\d))\s*");
    static readonly Regex Leading = new(
        @"^(?:(?:(?:剩余时间|倒计时)\s*[:：]?\s*\d{1,2}[:：]\d{2}(?:[:：]\d{2})?|第\s*\d+\s*题\s*[/／]\s*(?:共\s*)?\d+\s*题?|上一题|下一题|答题卡)[\s|｜·]*)+");

    public static Question ParseOcr(string text, int selected, bool missing = false)
    {
        var q = Parse(text, selected, lookup: true, missing: missing);
        if (q.type != "blank") return q;
        // OCR can render one blank as one or more underscores or empty brackets.
        string stem = Regex.Replace(q.stem, @"_{2,}|(?<![A-Za-z0-9])_(?![A-Za-z0-9])|[（(]\s*[）)]", "____");
        return q with { stem = stem };
    }

    public static Question Parse(string text, int selected, bool lookup = false, bool missing = false)
    {
        string kind = Kinds[selected];
        string stem = "";
        var opts = new List<string>();
        int lastOption = -1;
        bool partial = missing;
        // Text copied from some pages puts the whole exercise on one line.
        // Require both A and B markers before introducing line breaks.
        if (Regex.IsMatch(text, @"(?:^|\s|[。？?])[AＡ][.．、:：)）]") &&
            Regex.IsMatch(text, @"\s[BＢ][.．、:：)）]"))
            text = Regex.Replace(text, @"(?:[ \t]+|(?<=[。？?]))(?=[A-LＡ-Ｌ][.．、:：)）])", "\n");
        foreach (string raw in text.Replace("\r", "").Split('\n'))
        {
            string s = Regex.Replace(raw.Trim(), @"^[☑☐○●◯□√✓◎■◇]\s*", "").Trim();
            s = Leading.Replace(s, "");
            if (s.Length == 0 || Regex.IsMatch(s, @"^(?:上[一1]题|下一题|交卷|剩余时间|倒计时|答题卡|在这里作答|第\s*\d+\s*题\s*/|登录用户|考生姓名|载入中|提交答案)")) continue;
            if (Header.IsMatch(s)) continue;
            s = Trailing.Replace(s, "").Trim();
            if (opts.Count > 0 && Regex.IsMatch(s, @"^第\s*\d+\s*题"))
                throw new FormatException("请只框选一道题目");
            if (opts.Count == 0)
            {
                var marker = Number.Match(s);
                // A preceding line may be an unknown course title. Keep the
                // boundary for the server instead of joining it to the stem.
                if (lookup && marker.Success && stem.Length > 0)
                    stem += " " + marker.Value;
                s = s[marker.Length..];
            }
            var title = Regex.Match(s, @"^[【\[(（]?(单选|多选|判断|填空|简答)题[】\])）]?\s*[:：]?\s*(?:[（(]\s*(?:本题\s*)?\d+(?:\.\d+)?\s*分[）)])?\s*");
            if (title.Success)
            {
                if (opts.Count > 0) throw new FormatException("请只框选一道题目");
                if (kind == "") kind = Kinds[Array.IndexOf(Names, title.Groups[1].Value)];
                s = Number.Replace(s[title.Length..].Trim(), "");
            }
            if (s.Length == 0) continue;
            if (kind is "blank" or "short" && s.Contains("在这里作答")) continue;
            var m = Regex.Match(s, @"^(?:[口0O〇囗◉☒●☐]\s*)?([A-La-lＡ-Ｌ])(?:[.．、:：)）]\s*|\s+)(.+)$");
            if (m.Success)
            {
                int index = char.ToUpperInvariant(m.Groups[1].Value.Normalize(System.Text.NormalizationForm.FormKC)[0]) - 'A';
                if (index <= lastOption || (!lookup && index != opts.Count))
                    throw new FormatException("选项序号不连续");
                if (index != opts.Count) partial = true;
                lastOption = index;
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
        // A partial list is evidence only. Never assign a replacement letter
        // or convert it into a question that can be learned as a new exercise.
        if (lookup && (partial || opts.Count == 1 || stem.Length < 2 && opts.Count >= 3))
        {
            if ((stem.Length < 2 && opts.Count < 3) || opts.Count > 12 || opts.Distinct().Count() != opts.Count)
                throw new FormatException("题干或选项不足");
            return new("partial", stem, opts.ToArray(), kind: kind == "" ? "stem" : kind);
        }
        bool inferred = lookup && kind == "" && (opts.Count >= 2 || stem.Contains("__"));
        if (kind == "") kind = opts.Count >= 2 ? "single" : stem.Contains("__") ? "blank" : "stem";
        if (stem.Length < 2 || opts.Count == 1 || opts.Distinct().Count() != opts.Count || opts.Count > 12 ||
         (kind is "short" or "blank" && opts.Count > 0))
            throw new FormatException("未识别到完整题目，请调整框选范围、指定题型或使用 AI 识图");
        return new(kind, stem, opts.ToArray(), inferred: inferred);
    }
}
public record Result(Question question, string[] answers, string explanation, string source,
    string[]? ai_answers = null, string? ai_explanation = null, bool? answers_match = null,
    bool options_from_bank = false, bool review_pending = false, double? match_score = null,
    Question? submitted_question = null, bool text_only = false, BankItem? matched_bank = null)
{
    [JsonIgnore]
    public bool Disagrees => ai_answers is { Length: > 0 } && answers_match == false;

    // A bank hit keeps its own answers even when the AI agrees. A miss or
    // shared AI job returns the model's answer in the primary field instead.
    [JsonIgnore]
    public string[]? AiAnswers => review_pending ? null : source switch
    {
        "题库" => ai_answers,
        "AI" or "合并" => answers,
        _ => null
    };

    internal string Format(string[] values, int view)
    {
        var q = question;
        string[] parts = values.Select((a, i) =>
        {
            if (text_only) return a;
            if (q.options.Length == 0) return values.Length > 1 ? $"{i + 1}. {a}" : a;
            int at = Array.IndexOf(q.options, a);
            if (at < 0) throw new FormatException("选项无法对应，请重新识别");
            // Without page options a bare bank letter can refer to the wrong item.
            return ((char)('A' + at)).ToString() + (view == 0 && !options_from_bank ? "" : " " + a);
        }).ToArray();
        return string.Join(view == 0 ? "、" : "\n", parts);
    }

    public string Render(int view)
    {
        string Detail(string? value) => view == 2 && !string.IsNullOrWhiteSpace(value) ? "\n" + value : "";
        string text = Format(answers, view);
        if (Disagrees)
            text = "题库答案：" + text + Detail(explanation) +
                "\nAI答案：" + Format(ai_answers!, view) + Detail(ai_explanation);
        else if (view == 2)
            text += Detail(string.IsNullOrWhiteSpace(explanation) ? ai_explanation : explanation) +
                "\n来源 · " + (answers_match == true ? "题库与 AI 一致" : source);
        return view == 3 ? question.stem + "\n" + text : text;
    }
}

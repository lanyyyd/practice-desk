#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;

namespace Desk;

// Only this text snapshot goes to disk. A screenshot, a session token and
// transient UI state never become part of the conversation.
internal sealed record HistoryTurn(DateTimeOffset SentAt, BankItem Bank, Question? Submitted,
    Result? Reply, string? Model, string? Effort, EditedAnswer? Edited = null);

internal sealed record EditedAnswer(string Text, string Explanation, bool Shortened,
    string? Model, string? Effort);

internal sealed class HistoryEntry(HistoryTurn turn) : INotifyPropertyChanged
{
    public HistoryTurn Turn { get; private set; } = turn;
    Result? Reply => Turn.Reply;
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Notice { get; private set; } = "";
    public bool Busy { get; private set; }
    public bool Ready => !Busy && Reply is { review_pending: false };
    public bool IsShort => Reply?.question.type == "short";
    public bool HasBank => Reply?.source == "题库";
    public bool HasAi => Turn.Edited != null || Reply?.AiAnswers is { Length: > 0 };
    public bool HasOriginal => Turn.Edited != null && Reply?.AiAnswers is { Length: > 0 };
    public bool ShowQuestion => HasBank && (Turn.Submitted?.stem != Reply!.question.stem ||
        Reply.options_from_bank);
    public bool BankOrder => Reply?.options_from_bank == true;
    public string Header
    {
        get
        {
            string kind = Reply?.question.type switch
            {
                "single" => "单选题", "multi" => "多选题", "judge" => "判断题",
                "blank" => "填空题", "short" => "简答题", _ => "查询中"
            };
            return $"{Turn.SentAt.LocalDateTime:MM/dd HH:mm}    ·    {Turn.Bank.name}    ·    {kind}";
        }
    }

    static string QuestionText(Question q) => string.Join("\n", new[] { q.stem }.Concat(
        q.options.Select((text, i) => $"{(char)('A' + i)}. {text}")));
    public string SentText => Turn.Submitted is Question q ? QuestionText(q) : "正在识别截图…";
    public string MatchedText => ShowQuestion ? QuestionText(Reply!.question) : "";
    public string MatchLabel => Reply?.match_score is double score
        ? $"命中 · 相似度 {Math.Round(score * 100)}%" : "命中";
    public string BankText => HasBank ? Reply!.Format(Reply.answers, 1) : "";
    static string Detail(string? text) => string.IsNullOrWhiteSpace(text) ? "" : "解析  " + text;
    public string BankExplanation => HasBank ? Detail(Reply!.explanation) : "";
    public string OriginalText => Reply?.AiAnswers is { Length: > 0 } a ? Reply.Format(a, 1) : "";
    public string OriginalExplanation => Detail(HasBank ? Reply!.ai_explanation : Reply?.explanation);
    public string AiText => Turn.Edited?.Text ?? OriginalText;
    public string AiExplanation => Turn.Edited == null ? OriginalExplanation : Detail(Turn.Edited.Explanation);
    public string AiLabel => Turn.Edited switch
    {
        { Shortened: true } => "AI 答案 · 缩写",
        { Shortened: false } => "AI 答案 · 重新作答",
        _ => "AI 答案"
    };
    public string ModelLabel => string.Join(" · ", new[] {
        Turn.Edited?.Model ?? Turn.Model, Turn.Edited?.Effort ?? Turn.Effort
    }.Where(x => !string.IsNullOrWhiteSpace(x)));
    public string State => Reply switch
    {
        null => "正在查询…",
        { review_pending: true } => "AI 正在复核…",
        _ when !HasAi => "暂无 AI 答案",
        _ => ""
    };
    public string ShortenText => HasAi ? AiText : BankText;
    public string ShortenTip => HasAi ? "将当前 AI 答案缩写成编号要点" : "将题库答案缩写成编号要点";

    void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    internal void Receive(Result reply)
    {
        Turn = Turn with { Reply = reply, Submitted = Turn.Submitted ?? reply.submitted_question ?? reply.question };
        Notify();
    }

    public void ActionState(bool busy, string notice)
    {
        Busy = busy;
        Notice = notice;
        Notify();
    }

    internal void Revise(EditedAnswer answer)
    {
        Turn = Turn with { Edited = answer };
        Notify();
    }
}

internal sealed class AnswerHistory
{
    public const int Limit = 100;
    public ObservableCollection<HistoryEntry> Items { get; } = new();
    public event Action? Changed;

    public AnswerHistory(IEnumerable<HistoryTurn>? saved = null)
    {
        if (saved == null) return;
        foreach (var turn in saved.TakeLast(Limit))
        {
            if (turn.Reply == null || turn.Submitted == null) continue;
            Items.Add(new HistoryEntry(turn with { Reply = turn.Reply with { review_pending = false } }));
        }
    }

    public HistoryEntry Begin(BankItem bank, Question? submitted, string? model, string? effort)
    {
        var item = new HistoryEntry(new(DateTimeOffset.Now, bank, submitted, null, model, effort));
        Items.Add(item);
        return item;
    }

    // A pending hit and its AI review always share one entry. Do not recreate
    // cleared messages when the second line arrives late.
    public void Receive(HistoryEntry item, Result reply)
    {
        if (!Items.Contains(item)) return;
        item.Receive(reply);
        while (Items.Count > Limit) Items.RemoveAt(0);
        Changed?.Invoke();
    }

    public void Finish(HistoryEntry item)
    {
        if (!Items.Contains(item)) return;
        if (item.Turn.Reply == null) Items.Remove(item);
        else if (item.Turn.Reply.review_pending)
            Receive(item, item.Turn.Reply with { review_pending = false });
    }

    public void Revise(HistoryEntry item, EditedAnswer answer)
    {
        if (!Items.Contains(item)) return;
        item.Revise(answer);
        Changed?.Invoke();
    }

    public HistoryTurn[] Snapshot() => Items.Select(e => e.Turn)
        .Where(t => t.Reply != null).TakeLast(Limit).ToArray();

    public void Clear()
    {
        Items.Clear();
        Changed?.Invoke();
    }
}

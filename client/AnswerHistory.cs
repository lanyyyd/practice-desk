#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;

namespace Desk;

// Only this text snapshot goes to disk. A screenshot, a session token and
// transient UI state never become part of the conversation.
internal sealed record HistoryTurn(DateTimeOffset SentAt, BankItem Bank, Question? Submitted,
    Result? Reply, string? Model, string? Effort, EditedAnswer? Edited = null);

internal sealed record EditedAnswer(string Text, string Explanation, bool Shortened,
    string? Model, string? Effort);

// A chat message sent to or received from the configured model. Images are
// compressed data URLs (PNG/JPEG); the encrypted local record keeps them so
// later turns can include the same attachments in the conversation context.
internal sealed record ChatTurn(DateTimeOffset Time, bool IsUser, string Text, string[] Images)
{
    public string? Reasoning { get; init; }
}

internal sealed class ChatEntry : INotifyPropertyChanged
{
    public DateTimeOffset Time { get; }
    public bool IsUser { get; }
    public bool IsAssistant => !IsUser;
    public string Text { get; private set; }
    public string Reasoning { get; private set; }
    public string[] Images { get; }
    public string Header => Time.LocalDateTime.ToString("MM/dd HH:mm");
    public bool ShowText => !string.IsNullOrWhiteSpace(Text);
    public bool HasReasoning => !string.IsNullOrWhiteSpace(Reasoning);
    public bool HasImages => Images.Length > 0;
    public bool IsStreaming { get; private set; }
    public string Notice { get; private set; } = "";
    public string State => Notice.Length > 0 ? Notice
        : IsStreaming && !ShowText && !HasReasoning ? "AI 正在思考…" : "";
    public string ReasoningHeader => IsStreaming ? "思考中…" : "原始思考";
    public event PropertyChangedEventHandler? PropertyChanged;

    public ChatEntry(DateTimeOffset time, bool isUser, string text, string[] images,
        string reasoning = "", bool streaming = false)
    {
        Time = time;
        IsUser = isUser;
        Text = text;
        Images = images;
        Reasoning = reasoning;
        IsStreaming = streaming;
    }

    void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));

    public void AppendReasoning(string delta)
    {
        if (string.IsNullOrEmpty(delta)) return;
        Reasoning += delta;
        Notify();
    }

    public void AppendContent(string delta)
    {
        if (string.IsNullOrEmpty(delta)) return;
        Text += delta;
        Notify();
    }

    internal void Complete(string content, string reasoning)
    {
        IsStreaming = false;
        Notice = "";
        if (!string.IsNullOrEmpty(content)) Text = content;
        if (!string.IsNullOrEmpty(reasoning)) Reasoning = reasoning;
        Notify();
    }

    internal void Fail(string notice)
    {
        IsStreaming = false;
        Notice = notice;
        Notify();
    }
}

internal sealed class HistoryEntry(HistoryTurn turn) : INotifyPropertyChanged
{
    public HistoryTurn Turn { get; private set; } = turn;
    public DateTimeOffset Time => Turn.SentAt;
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
    public string OrderNote => Reply?.text_only == true
        ? "页面选项不完整，请按答案文字核对" : "字母按题库原顺序，请核对选项文字";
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

    static string QuestionText(Question q, bool textOnly = false) => string.Join("\n", new[] { q.stem }.Concat(
        q.options.Select((text, i) => textOnly || q.type == "partial" ? "· " + text : $"{(char)('A' + i)}. {text}")));
    public string SentText => Turn.Submitted is Question q ? QuestionText(q) : "正在识别截图…";
    public string MatchedText => ShowQuestion ? QuestionText(Reply!.question, Reply.text_only) : "";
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
    internal void UseImageTranscription()
    {
        // Replace an unusable OCR fragment in this same pending entry with
        // the transcription from the image response. Never retain pixels.
        if (Turn.Reply != null || Turn.Submitted == null) return;
        Turn = Turn with { Submitted = null };
        Notify();
    }

    internal void Receive(Result reply)
    {
        Turn = Turn with
        {
            Reply = reply, Bank = reply.matched_bank ?? Turn.Bank,
            Submitted = Turn.Submitted ?? reply.submitted_question ?? reply.question
        };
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
    public const int ChatLimit = 200;
    public const int ChatContextTokens = 1_000_000;
    public const int ChatBytes = 20_000_000;

    public ObservableCollection<HistoryEntry> Items { get; } = new();
    public ObservableCollection<ChatEntry> Chats { get; } = new();
    // History entries and chat messages merged in time order for the window.
    public ObservableCollection<object> Timeline { get; } = new();
    public event Action? Changed;

    public AnswerHistory(IEnumerable<HistoryTurn>? saved = null, IEnumerable<ChatTurn>? chats = null)
    {
        Items.CollectionChanged += TimelineSourceChanged;
        Chats.CollectionChanged += TimelineSourceChanged;
        if (saved != null)
        {
            foreach (var turn in saved.TakeLast(Limit))
            {
                if (turn.Reply == null || turn.Submitted == null) continue;
                Items.Add(new HistoryEntry(turn with { Reply = turn.Reply with { review_pending = false } }));
            }
        }
        if (chats != null)
        {
            foreach (var turn in chats.TakeLast(ChatLimit))
                Chats.Add(new ChatEntry(turn.Time, turn.IsUser, turn.Text ?? "", turn.Images ?? Array.Empty<string>(), turn.Reasoning ?? ""));
        }
        TrimChats();
    }

    static DateTimeOffset TimeOf(object item) => item switch
    {
        HistoryEntry entry => entry.Time,
        ChatEntry chat => chat.Time,
        _ => DateTimeOffset.MinValue
    };

    void TimelineSourceChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action is NotifyCollectionChangedAction.Reset)
        {
            RebuildTimeline();
            return;
        }
        if (e.Action is NotifyCollectionChangedAction.Add && e.NewItems != null)
        {
            foreach (var item in e.NewItems) InsertTimeline(item);
        }
        else if (e.Action is NotifyCollectionChangedAction.Remove && e.OldItems != null)
        {
            foreach (var item in e.OldItems) Timeline.Remove(item);
        }
        else
        {
            RebuildTimeline();
        }
    }

    void RebuildTimeline()
    {
        var all = Items.Cast<object>().Concat(Chats).OrderBy(TimeOf).ToArray();
        Timeline.Clear();
        foreach (var item in all) Timeline.Add(item);
    }

    void InsertTimeline(object item)
    {
        var time = TimeOf(item);
        int at = Timeline.Count;
        while (at > 0 && TimeOf(Timeline[at - 1]) > time) at--;
        Timeline.Insert(at, item);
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

    public ChatEntry AddChat(bool isUser, string text, string[] images)
    {
        var entry = new ChatEntry(DateTimeOffset.Now, isUser, text, images.Take(4).ToArray());
        Chats.Add(entry);
        TrimChats();
        Changed?.Invoke();
        return entry;
    }

    public ChatEntry BeginAssistantChat()
    {
        var entry = new ChatEntry(DateTimeOffset.Now, false, "", Array.Empty<string>(), "", streaming: true);
        Chats.Add(entry);
        TrimChats();
        return entry;
    }

    public void FinishChat(ChatEntry entry, string content, string reasoning)
    {
        if (!Chats.Contains(entry)) return;
        entry.Complete(content, reasoning);
        TrimChats();
        Changed?.Invoke();
    }

    public void FailChat(ChatEntry entry, string notice)
    {
        if (!Chats.Contains(entry)) return;
        entry.Fail(notice);
        Changed?.Invoke();
    }

    public void RemoveChat(ChatEntry entry)
    {
        if (Chats.Remove(entry)) Changed?.Invoke();
    }

    public IReadOnlyList<ChatMessage> ChatMessages() => Chats
        .Where(c => !c.IsStreaming && (c.ShowText || c.HasImages))
        .Select(c => new ChatMessage(c.IsUser ? "user" : "assistant", c.Text, c.Images))
        .ToArray();

    public ChatTurn[] SnapshotChats() => Chats
        .Where(c => c.ShowText || c.HasImages || c.HasReasoning)
        .TakeLast(ChatLimit)
        .Select(c => new ChatTurn(c.Time, c.IsUser, c.Text, c.Images)
        {
            Reasoning = string.IsNullOrEmpty(c.Reasoning) ? null : c.Reasoning
        }).ToArray();

    public static int EstimateTokens(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int ascii = 0;
        foreach (char ch in text) if (ch < 128) ascii++;
        return (ascii + 3) / 4 + (text.Length - ascii);
    }

    // Keep the newest messages that fit the same 1M token budget as the
    // server, plus a bounded local file size for images and very long text.
    void TrimChats()
    {
        int start = Chats.Count;
        long tokens = 0, bytes = 0;
        for (int i = Chats.Count - 1; i >= 0; i--)
        {
            var chat = Chats[i];
            long t = EstimateTokens(chat.Text) + 1500L * chat.Images.Length;
            long b = chat.Text.Length + chat.Reasoning.Length + chat.Images.Sum(x => (long)x.Length) + 64;
            if (i < Chats.Count - 1 && (tokens + t > ChatContextTokens || bytes + b > ChatBytes)) break;
            tokens += t;
            bytes += b;
            start = i;
        }
        start = Math.Max(start, Chats.Count - ChatLimit);
        for (int i = 0; i < start; i++) Chats.RemoveAt(0);
    }

    public HistoryTurn[] Snapshot() => Items.Select(e => e.Turn)
        .Where(t => t.Reply != null).TakeLast(Limit).ToArray();

    public void Clear()
    {
        Items.Clear();
        Chats.Clear();
        Changed?.Invoke();
    }
}

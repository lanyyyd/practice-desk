using System.Drawing;
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Desk;
static void Check(bool ok) { if(!ok)throw new Exception("Assertion failed"); }
var q=Question.Parse("第 2 题 / 共 5 题\n多选题\n以下哪些是直辖市?\n口A.上海\n口B.北京\n口C.广州\nD.成都\n下一题",0);
Check(q.type=="multi" && q.options.Length==4 && q.options[1]=="北京");
var a=new Result(q,["上海","北京"],"解析","题库");
Check(a.Render(0)=="A、B" && a.Render(1)=="A 上海\nB 北京" && a.Render(2).Contains("解析") && a.Render(3).Contains(q.stem));
Check(Question.Parse("判断题\n地球绕太阳公转。\nA.正确\nB.错误",0).type=="judge");
Check(Question.Parse("填空题\n一年有____个月。",0).type=="blank");
Check(Question.Parse("简答题\n请简述光合作用。",0).type=="short");
var one=Question.Parse("单选题\n中国的首都是哪里？\nA.上海\nB.广州\nC.北京\nD.深圳",0);
Check(new Result(one,["北京"],"","题库").Render(1)=="C 北京");
try{Question.Parse("单选题\n新题目\nA.一\nC.三",0);throw new Exception("Missing option accepted");}catch(FormatException){}
Check(Question.ParseOcr("填空题\n一年有___个月，一周有（ )天。", 0).stem=="一年有____个月，一周有____天。");
Check(Question.ParseOcr("简答题\n请解释变量 a_b。", 0).stem=="请解释变量 a_b。");
var revision=new Revision();
for(int i=0;i<100;i++){long old=revision.Current;revision.Next();Check(!revision.Accept(old)&&revision.Accept(old+1));}
const string body = "第一段，保留换行。\n第二段。";
var shortReply = new Result(new Question("short", "简述原理。", []), [body], "额外解析", "题库");
int writes = 0;
string copied = "";
void Store(string text) { writes++; copied = text; }
foreach (var source in new[] { "AI", "合并" })
{
    int before = writes;
    var reply = shortReply with { source = source };
    Check(AnswerCopy.TryCopy(reply, true, Store) == AnswerCopy.Outcome.Copied);
    for (int i = 0; i < 4; i++) Check(reply.Render(i).Contains(body));
    Check(copied == body && writes == before + 1);
}
foreach (var kind in new[] { "single", "multi", "judge", "blank" })
{
    var reply = shortReply with { question = shortReply.question with { type = kind }, ai_answers = ["仅测试"] };
    Check(AnswerCopy.TryCopy(reply, true, Store) == AnswerCopy.Outcome.Skipped);
}
var reviewed = shortReply with { ai_answers = ["第一段，保留换行。\n第二段"], answers_match = true };
Check(AnswerCopy.TryCopy(shortReply, true, Store) == AnswerCopy.Outcome.Skipped);
Check(AnswerCopy.TryCopy(reviewed, false, Store) == AnswerCopy.Outcome.Skipped);
Check(AnswerCopy.TryCopy(reviewed with { review_pending = true }, true, Store) == AnswerCopy.Outcome.Skipped);
Check(AnswerCopy.TryCopy(shortReply with { ai_answers = ["  "] }, true, Store) == AnswerCopy.Outcome.Skipped);
Check(AnswerCopy.TryCopy(shortReply with { ai_answers = [] }, true, Store) == AnswerCopy.Outcome.Skipped);
Check(AnswerCopy.TryCopy(reviewed, true, _ => throw new System.Runtime.InteropServices.COMException()) ==
      AnswerCopy.Outcome.Unavailable);
Check(AnswerCopy.TryCopy(reviewed, true, Store) == AnswerCopy.Outcome.Copied);
Check(writes == 3 && copied == reviewed.ai_answers[0] && copied != body);
Console.WriteLine("Client logic and short-answer copying OK");


var position = new PopupPlacement();
var display = new Rectangle(0, 0, 1920, 1080);
var work = new Rectangle(0, 0, 1920, 1040);
var small = new Size(100, 40);
Check(position.Locate(display, work, small) == new Point(910, 520));
Check(position.Locate(display, work, new Size(460, 340)) == new Point(730, 370));
position.BeginDrag(new Point(930, 530), new Point(910, 520));
Check(position.Dragging);
position.DragTo(new Point(1740, 960), work, small);
position.EndDrag();
Check(!position.Dragging);
for (int i = 0; i < 100; ++i)
{
    Check(position.Locate(display, work, small) == new Point(1720, 950));
    Check(position.Locate(display, work, new Size(460, 340)) == new Point(1460, 700));
}
position.DragTo(Point.Empty, work, small);
Check(position.Locate(display, work, small) == new Point(1720, 950));
position.Reset();
var leftScreen = new Rectangle(-2560, -280, 2560, 1440);
Check(position.Locate(leftScreen, leftScreen, new Size(150, 60)) == new Point(-1355, 410));
position.BeginDrag(new Point(-1350, 415), new Point(-1355, 410));
position.DragTo(new Point(-2560, -280), leftScreen, small);
position.EndDrag();
Check(position.Pin == new Point(-2560, -280));
Check(position.Locate(display, work, small) == new Point(0, 0));
position.Reset();
Check(position.Locate(display, work, small) == new Point(910, 520));
Console.WriteLine("Popup centering, drag offsets, resize, monitor bounds and reset OK");

var visibility = new AnswerVisibility();
visibility.Shown(10000);
Check(!visibility.ShouldRefresh(true, 10400));
Check(!visibility.ShouldRefresh(true, 11999));
Check(visibility.ShouldRefresh(true, 12000));
visibility.Shown(12200);
Check(!visibility.ShouldRefresh(true, 12300));
Check(!visibility.ShouldRefresh(false, 14199));
Check(!visibility.ShouldRefresh(true, 14200)); // A single changed frame.
Check(!visibility.ShouldRefresh(false, 14600));
Check(!visibility.ShouldRefresh(true, 15000));
Check(visibility.ShouldRefresh(true, 15400));
foreach (int ms in new[] { 1000, 1500, 2000, 2500, 3000, 3500, 4000, 4500, 5000 })
{
    visibility.MinimumMs = ms;
    visibility.Shown(20000);
    Check(!visibility.ShouldRefresh(true, 20000 + ms - 1));
    Check(visibility.ShouldRefresh(true, 20000 + ms));
    visibility.Shown(30000);
    Check(!visibility.ShouldRefresh(false, 30000 + ms + 400)); // no change, no expiry
}
visibility.Shown(40000);
visibility.MinimumMs = 6000;
Check(visibility.Protected(44999) && !visibility.Protected(45000));
visibility.MinimumMs = 0;
Check(visibility.Protected(40999) && !visibility.Protected(41000));
Console.WriteLine("Adjustable minimum display duration and bounds OK");
byte[] original = [255, 255, 255, 0, 50, 50, 50, 255];
Check(AnswerVisibility.SameExceptTint(original, [255, 241, 225, 255, 51, 48, 48, 0]));
Check(!AnswerVisibility.SameExceptTint(original, [255, 255, 255, 0, 50, 50, 255, 0]));
Check(!AnswerVisibility.SameExceptTint(original, [255, 255, 255, 0]));
Console.WriteLine("Two-second display, transient refresh and hover tint tests OK");

var tail = "设置浮动控制面板的颜色深浅。";
var noisy = Question.ParseOcr("图形设计 - Microsoft Edge\n章节练习\n姓名：示例\n倒计时 01:23:12 | 第 12 题 / 共 20 题 【单选题】（本题 1 分）" + tail +
    "\nA. 常规\nB. 单位与标尺\nC. 性能\nD. 用户界面 下一题", 0);
Check(noisy.type == "single" && !noisy.inferred && noisy.stem == tail && noisy.options[3] == "用户界面");
Check(Question.ParseOcr("3.14 是什么数？（2分）", 0).stem == "3.14 是什么数？");
Check(Question.ParseOcr("12. " + tail + "\nA. 常规\nB. 性能", 0).inferred);
var crop = Question.ParseOcr("单选题\n" + tail + "\nB. 常规\nD. 用户界面", 0);
Check(crop.type == "partial" && crop.kind == "single" && crop.options.Length == 2);
Check(Question.ParseOcr(tail + "\nC. 性能", 0).type == "partial");
Check(Question.ParseOcr("A. 常规\nB. 性能\nC. 用户界面", 0).type == "partial");
Check(Question.ParseOcr(tail, 0, missing: true).type == "partial");
foreach (string invalid in new[] { tail + "\nA. 甲\nB. 乙\nA. 丙", tail + "\nA. 甲\nB. 乙\n第2题 另一道题" })
{
    try { Question.ParseOcr(invalid, 0); throw new Exception("Mixed options accepted"); }
    catch (FormatException) { }
}
var fragment = Question.Parse(tail, 0);
Check(fragment.type == "stem" && fragment.stem == tail && fragment.options.Length == 0);
Check(Question.ParseOcr("单选题\n" + tail, 0).type == "single");
Check(Question.Parse(tail, 2).type == "multi");
var inline = Question.Parse(tail + " A. 单位与标尺 B. 用户界面 C. 常规 D. 性能", 0);
Check(inline.stem == tail && inline.type == "single" && inline.options.Length == 4 && inline.options[1] == "用户界面");
try { Question.Parse(tail + "\nA. 一项", 0); throw new Exception("Partial options accepted"); }
catch (FormatException) { }
var fromServer = System.Text.Json.JsonSerializer.Deserialize<Result>("""
    {"question":{"type":"single","stem":"执行___命令，可以设置浮动控制面板的颜色深浅。","options":["常规","用户界面","性能","单位与标尺"],"blanks":0},
     "source":"题库","answers":["用户界面"],"explanation":"题库说明","ai_answers":["用户界面"],
     "ai_explanation":"复核说明","answers_match":true,"options_from_bank":true}
    """)!;
Check(fromServer.Render(0) == "B 用户界面");
var split = fromServer with { ai_answers = ["常规"], answers_match = false, options_from_bank = false };
var noLetter = split with { options_from_bank = true, text_only = true, matched_bank = new BankItem(7, "设计") };
Check(noLetter.Render(0) == "题库答案：用户界面\nAI答案：常规");
var across = new AnswerHistory();
var partialEntry = across.Begin(new BankItem(0, "全题库"), crop, null, null);
across.Receive(partialEntry, noLetter);
Check(partialEntry.Header.Contains("设计") && partialEntry.Turn.Bank.id == 7 &&
      partialEntry.BankText == "用户界面" && partialEntry.AiText == "常规" &&
      partialEntry.SentText.Contains("· 常规") && !partialEntry.SentText.Contains("A.") &&
      !partialEntry.MatchedText.Contains("A.") && partialEntry.OrderNote.Contains("按答案文字"));
Console.WriteLine("Header cleanup, clipped options, inferred types, global history and safe answer labels OK");
Check(split.Render(0) == "题库答案：B\nAI答案：A");
Check(split.Render(1) == "题库答案：B 用户界面\nAI答案：A 常规");
Check(split.Render(2).Contains("题库说明") && split.Render(2).Contains("复核说明"));
for (int i=0; i<4; i++)
{
    var equal = fromServer.Render(i);
    Check(equal.Split("用户界面").Length == 2 && !equal.Contains("题库答案") && !equal.Contains("AI答案"));
    Check(split.Render(i).Contains("题库答案") && split.Render(i).Contains("AI答案"));
}
var splitMulti = a with { ai_answers = ["北京","广州"], answers_match = false };
Check(splitMulti.Render(0) == "题库答案：A、B\nAI答案：B、C");
var splitText = shortReply with { ai_answers = ["另一种解释"], answers_match = false };
Check(splitText.Render(1) == "题库答案：" + body + "\nAI答案：另一种解释");
Check(AnswerCopy.TryCopy(splitText, true, Store) == AnswerCopy.Outcome.Copied && copied == "另一种解释");
var oldServer = System.Text.Json.JsonSerializer.Deserialize<Result>("""
    {"question":{"type":"short","stem":"旧版题目","options":[]},"source":"题库","answers":["旧版答案"],"explanation":""}
    """)!;
Check(oldServer.Render(1) == "旧版答案");
Console.WriteLine("Partial queries and bank / independent AI rendering in all views OK");

visibility.BeginRequest();
Check(!visibility.RequestObsolete(true, 1000));
Check(!visibility.RequestObsolete(true, 1800));
Check(!visibility.RequestObsolete(false, 2000)); // blink ended before the response
Check(!visibility.RequestObsolete(true, 2200));
Check(!visibility.RequestObsolete(true, 3000));
Check(visibility.RequestObsolete(true, 3400)); // sustained page change
visibility.BeginRequest();
Check(!visibility.RequestObsolete(true, 3600));
Console.WriteLine("Pending answer survives transient changes and expires on a page turn");

// A bank answer must reach the UI before the slower AI review line arrives.
var streamFirst = JsonSerializer.Serialize(
    new Result(new Question("single", "流式测试题", ["广州", "北京"]), ["北京"], "", "题库", review_pending: true)) + "\n";
var streamLast = JsonSerializer.Serialize(
    new Result(new Question("single", "流式测试题", ["广州", "北京"]), ["北京"], "", "题库",
        ai_answers: ["广州"], answers_match: false)) + "\n";
using (var streamClient = new HttpClient(new FirstLineHandler(streamFirst, streamLast)) { BaseAddress = new Uri("http://localhost/") })
{
    var feed = AnswerFeed.Read(streamClient, 1, new Question("single", "流式测试题", ["广州", "北京"]),
        null, default, "model-a", "low").GetAsyncEnumerator();
    Check(feed.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult());
    Check(feed.Current.review_pending && feed.Current.ai_answers == null && feed.Current.Render(1) == "B 北京");
    FirstLineHandler.Release.SetResult();
    Check(feed.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult());
    Check(!feed.Current.review_pending && feed.Current.Render(1) == "题库答案：B 北京\nAI答案：A 广州");
    Check(!feed.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult());
    feed.DisposeAsync().AsTask().GetAwaiter().GetResult();
}
try
{
    AnswerFeed.CheckResponse(new HttpResponseMessage((HttpStatusCode)422)
    {
        Content = new StringContent("{\"detail\":\"截图内未包含题目\"}")
    }, default).GetAwaiter().GetResult();
    throw new Exception("Expected ApiException");
}
catch (ApiException ex)
{
    Check(ex.Status == 422 && ex.Message == "截图内未包含题目");
}
Console.WriteLine("Bank answer streams before AI review and API status is preserved");

// A bank-first stream is one conversation and triggers one AI-only clipboard write.
var history = new AnswerHistory();
var bankItem = new BankItem(1, "测试科目");
var entry = history.Begin(bankItem, null, "model-a", "high");
Check(!entry.Ready && history.Snapshot().Length == 0);
var pending = shortReply with { review_pending = true, submitted_question = fragment, match_score = 0.972 };
int beforeReview = writes;
history.Receive(entry, pending);
Check(!entry.Ready && entry.HasBank && !entry.HasAi && entry.BankText == body);
Check(entry.MatchLabel.Contains("97%") && entry.SentText == tail && entry.MatchedText == shortReply.question.stem);
Check(AnswerCopy.TryCopy(pending, true, Store) == AnswerCopy.Outcome.Skipped && writes == beforeReview);
history.Receive(entry, splitText with { ai_explanation = "AI 解析" });
history.Finish(entry);
Check(history.Items.Count == 1 && entry.Ready && entry.IsShort && entry.HasAi);
Check(entry.BankExplanation.EndsWith("额外解析") && entry.AiExplanation.EndsWith("AI 解析"));
Check(entry.ShortenText == "另一种解释" && entry.BankText == body);
Check(AnswerCopy.TryCopy(entry.Turn.Reply, true, Store) == AnswerCopy.Outcome.Copied);
Check(writes == beforeReview + 1 && copied == entry.AiText);
entry.ActionState(true, "正在缩写…");
Check(!entry.Ready);
history.Revise(entry, new("1. 简洁\n2. 清楚", "", true, "model-b", "max"));
entry.ActionState(false, "");
Check(entry.AiText == "1. 简洁\n2. 清楚" && entry.ShortenText == entry.AiText);
Check(entry.HasOriginal && entry.OriginalText == copied && entry.BankText == body && entry.ModelLabel == "model-b · max");
var saved = JsonSerializer.Serialize(history.Snapshot());
var loaded = new AnswerHistory(JsonSerializer.Deserialize<HistoryTurn[]>(saved));
Check(loaded.Items.Count == 1 && loaded.Items[0].AiText == entry.AiText && loaded.Items[0].BankText == body);
Check(loaded.Items[0].OriginalText == "另一种解释" && loaded.Items[0].SentText == tail);
var questionOnly = history.Begin(bankItem, fragment, null, null);
history.Receive(questionOnly, fromServer);
Check(!questionOnly.IsShort && questionOnly.HasAi && questionOnly.HasBank);
Check(questionOnly.BankText == "B 用户界面" && questionOnly.AiText == questionOnly.BankText && questionOnly.BankOrder);
Check(questionOnly.MatchedText.Contains("B. 用户界面") && questionOnly.SentText == tail);
var failed = history.Begin(bankItem, null, null, null);
history.Finish(failed);
Check(history.Items.Count == 2);
var interrupted = history.Begin(bankItem, shortReply.question, null, null);
history.Receive(interrupted, pending);
history.Finish(interrupted);
Check(interrupted.Ready && !interrupted.HasAi && interrupted.ShortenText == body);
for (int i=0; i<AnswerHistory.Limit; i++)
{
    var next = history.Begin(bankItem, shortReply.question, null, null);
    history.Receive(next, shortReply with { source = "AI" });
    Check(next.AiText == body && !next.HasBank && next.AiExplanation.EndsWith("额外解析"));
}
Check(history.Items.Count == AnswerHistory.Limit && !history.Items.Contains(entry));
var cleared = history.Begin(bankItem, null, null, null);
history.Clear();
history.Receive(cleared, fromServer);
Check(history.Items.Count == 0);
Console.WriteLine("Progressive history, AI-only copy, revisions, retention and clear OK");

using (var editClient = new HttpClient(new ReviseHandler()) { BaseAddress = new Uri("http://localhost/") })
{
    foreach (var text in new[] { "当前答案", null })
    {
        var edit = AnswerFeed.Revise(editClient, 1, shortReply.question, text, "model-a", "max", default)
            .GetAwaiter().GetResult();
        Check(edit.AiAnswers[0] == (text == null ? "刷新结果" : "1. 缩写结果"));
    }
}
Console.WriteLine("Short answer actions send only the selected question, answer and model preferences");

// Chat history keeps context, merges with answer entries and trims by tokens and count.
var chatHistory = new AnswerHistory();
var chatUser = chatHistory.AddChat(true, "你好", []);
chatHistory.AddChat(false, "回复", []);
Check(chatHistory.Chats.Count == 2 && chatHistory.Timeline.Count == 2 && chatHistory.Timeline[0] == chatUser);
Check(chatHistory.ChatMessages().Count == 2 && chatHistory.ChatMessages()[0].Role == "user" &&
      chatHistory.ChatMessages()[1].Role == "assistant" && chatHistory.ChatMessages()[1].Text == "回复");
Check(AnswerHistory.EstimateTokens("abcd") == 1 && AnswerHistory.EstimateTokens("你好") == 2);
var capped = new AnswerHistory();
for (int i = 0; i < AnswerHistory.ChatLimit + 5; i++) capped.AddChat(true, "m" + i, []);
Check(capped.Chats.Count == AnswerHistory.ChatLimit && capped.Chats[0].Text == "m5" &&
      capped.Timeline.Count == AnswerHistory.ChatLimit);
var tokenCapped = new AnswerHistory();
for (int i = 0; i < 4; i++) tokenCapped.AddChat(i % 2 == 0, new string('字', 300_000), []);
Check(tokenCapped.Chats.Count == 3 && tokenCapped.ChatMessages().Count == 3);
using (var chatClient = new HttpClient(new ChatHandler()) { BaseAddress = new Uri("http://localhost/") })
{
    var chatReply = AnswerFeed.Chat(chatClient, [new ChatMessage("user", "你好", [])], "model-b", "high", default)
        .GetAwaiter().GetResult();
    Check(chatReply.Content == "对话结果" && chatReply.Reasoning == "" &&
          chatReply.ContextLimit == 1000000 && chatReply.MaxOutput == 384000 &&
          chatReply.Truncated == 0 && chatReply.ContextTokens == 12);
}
using (var streamClient = new HttpClient(new StreamingChatHandler()) { BaseAddress = new Uri("http://localhost/") })
{
    var reasoning = new System.Text.StringBuilder();
    var content = new System.Text.StringBuilder();
    var streamed = AnswerFeed.Chat(streamClient, [new ChatMessage("user", "你好", [])], "model-b", "high", default,
        d => reasoning.Append(d), d => content.Append(d)).GetAwaiter().GetResult();
    Check(streamed.Content == "流式回答" && streamed.Reasoning == "先思考" &&
          reasoning.ToString() == "先思考" && content.ToString() == "流式回答" &&
          streamed.Truncated == 2 && streamed.ContextTokens == 50 &&
          streamed.ContextLimit == 1000000 && streamed.MaxOutput == 384000);
}
using (var errorClient = new HttpClient(new ErrorChatHandler()) { BaseAddress = new Uri("http://localhost/") })
{
    try
    {
        AnswerFeed.Chat(errorClient, [new ChatMessage("user", "你好", [])], null, null, default)
            .GetAwaiter().GetResult();
        throw new Exception("Stream error accepted");
    }
    catch (InvalidOperationException ex)
    {
        Check(ex.Message == "模型接口返回 500，请检查配置和额度");
    }
}
Console.WriteLine("Chat context, streaming reasoning, merging, limits and request payload OK");

OcrFallbackChecks.Run().GetAwaiter().GetResult();

sealed class ChatHandler : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.RequestUri!.AbsolutePath != "/api/chat") throw new InvalidDataException("Incorrect chat path");
        using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
        var data = doc.RootElement;
        var message = data.GetProperty("messages")[0];
        if (message.GetProperty("role").GetString() != "user" || message.GetProperty("text").GetString() != "你好" ||
            data.GetProperty("model").GetString() != "model-b" || data.GetProperty("effort").GetString() != "high" ||
            !data.GetProperty("stream").GetBoolean())
            throw new InvalidDataException("Incorrect chat payload");
        return new HttpResponseMessage
        {
            Content = new StringContent(
                "{\"role\":\"assistant\",\"content\":\"对话结果\",\"truncated\":0,\"context_tokens\":12,\"context_limit\":1000000,\"max_output\":384000}",
                System.Text.Encoding.UTF8, "application/json")
        };
    }
}

sealed class StreamingChatHandler : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
        if (!doc.RootElement.GetProperty("stream").GetBoolean() || request.RequestUri!.AbsolutePath != "/api/chat")
            throw new InvalidDataException("Chat was not streamed");
        string lines = string.Join("\n",
            "{\"type\":\"meta\",\"truncated\":2,\"context_tokens\":50,\"context_limit\":1000000,\"max_output\":384000}",
            "{\"type\":\"reasoning\",\"delta\":\"先思\"}",
            "{\"type\":\"reasoning\",\"delta\":\"考\"}",
            "{\"type\":\"content\",\"delta\":\"流式\"}",
            "{\"type\":\"content\",\"delta\":\"回答\"}",
            "{\"type\":\"done\",\"content\":\"流式回答\",\"reasoning\":\"先思考\"}") + "\n";
        return new HttpResponseMessage
        {
            Content = new StringContent(lines, System.Text.Encoding.UTF8, "application/x-ndjson")
        };
    }
}

sealed class ErrorChatHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        Task.FromResult(new HttpResponseMessage
        {
            Content = new StringContent(
                "{\"type\":\"meta\"}\n{\"type\":\"error\",\"detail\":\"模型接口返回 500，请检查配置和额度\"}\n",
                System.Text.Encoding.UTF8, "application/x-ndjson")
        });
}

sealed class ReviseHandler : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.RequestUri.AbsolutePath != "/api/short-answer" || request.Content.Headers.ContentLength is not > 0)
            throw new InvalidDataException("Incorrect history request");
        using var doc = JsonDocument.Parse(await request.Content.ReadAsStringAsync(token));
        var data = doc.RootElement;
        var question = data.GetProperty("question").Deserialize<Question>();
        bool shorten = data.GetProperty("action").GetString() == "shorten";
        if (data.GetProperty("bank").GetInt32() != 1 || data.GetProperty("model").GetString() != "model-a" ||
            data.GetProperty("effort").GetString() != "max" || question.stem != "简述原理。" ||
            data.TryGetProperty("answer", out var text) != shorten || (shorten && text.GetString() != "当前答案") ||
            (!shorten && data.GetProperty("action").GetString() != "refresh") || data.TryGetProperty("image", out _))
            throw new InvalidDataException("Incorrect history payload");
        return new HttpResponseMessage
        {
            Content = AnswerFeed.Json(new Result(question, [shorten ? "1. 缩写结果" : "刷新结果"], "", "AI"))
        };
    }
}

sealed class FirstLineHandler : HttpMessageHandler
{
    public static readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly byte[] first;
    readonly byte[] second;
    public FirstLineHandler(string first, string second)
    {
        this.first = System.Text.Encoding.UTF8.GetBytes(first);
        this.second = System.Text.Encoding.UTF8.GetBytes(second);
    }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var content = new StreamContent(new FirstLineStream(first, second, Release));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-ndjson");
        return Task.FromResult(new HttpResponseMessage { Content = content });
    }
}

sealed class FirstLineStream : Stream
{
    readonly byte[] first, second;
    readonly TaskCompletionSource released;
    int phase;
    public FirstLineStream(byte[] first, byte[] second, TaskCompletionSource released)
    {
        this.first = first;
        this.second = second;
        this.released = released;
    }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (phase == 0)
        {
            phase = 1;
            first.CopyTo(buffer);
            return first.Length;
        }
        if (phase == 1)
        {
            await released.Task.WaitAsync(cancellationToken);
            phase = 2;
            second.CopyTo(buffer);
            return second.Length;
        }
        return 0;
    }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

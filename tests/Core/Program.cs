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
foreach (var source in new[] { "AI", "题库", "合并" })
{
    int before = writes;
    var reply = shortReply with { source = source };
    Check(AnswerCopy.TryCopy(reply, true, Store) == AnswerCopy.Outcome.Copied);
    for (int i = 0; i < 4; i++) Check(reply.Render(i).Contains(body));
    Check(copied == body && writes == before + 1);
}
foreach (var kind in new[] { "single", "multi", "judge", "blank" })
{
    var reply = shortReply with { question = shortReply.question with { type = kind } };
    Check(AnswerCopy.TryCopy(reply, true, Store) == AnswerCopy.Outcome.Skipped);
}
Check(AnswerCopy.TryCopy(shortReply, false, Store) == AnswerCopy.Outcome.Skipped);
Check(AnswerCopy.TryCopy(shortReply with { answers = ["  "] }, true, Store) == AnswerCopy.Outcome.Skipped);
Check(AnswerCopy.TryCopy(shortReply with { answers = [] }, true, Store) == AnswerCopy.Outcome.Skipped);
Check(AnswerCopy.TryCopy(shortReply, true, _ => throw new System.Runtime.InteropServices.COMException()) ==
      AnswerCopy.Outcome.Unavailable);
Check(writes == 3);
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
byte[] original = [255, 255, 255, 0, 50, 50, 50, 255];
Check(AnswerVisibility.SameExceptTint(original, [255, 241, 225, 255, 51, 48, 48, 0]));
Check(!AnswerVisibility.SameExceptTint(original, [255, 255, 255, 0, 50, 50, 255, 0]));
Check(!AnswerVisibility.SameExceptTint(original, [255, 255, 255, 0]));
Console.WriteLine("Two-second display, transient refresh and hover tint tests OK");

var tail = "设置浮动控制面板的颜色深浅。";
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
Check(AnswerCopy.TryCopy(splitText, true, Store) == AnswerCopy.Outcome.Copied && copied == body);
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

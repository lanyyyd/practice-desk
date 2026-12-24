using System.Drawing;
using System;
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

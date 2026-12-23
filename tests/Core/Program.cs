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
var revision=new Revision();
for(int i=0;i<100;i++){long old=revision.Current;revision.Next();Check(!revision.Accept(old)&&revision.Accept(old+1));}
Console.WriteLine("Client logic OK");

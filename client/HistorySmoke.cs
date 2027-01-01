using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Desk;

public partial class MainWindow
{
    // Runs only on the disposable Windows CI desktop, with no external model.
    void CheckHistory()
    {
        void Flush() => Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        void WaitFor(Func<bool> ready)
        {
            long until = Environment.TickCount64 + 10000;
            while (!ready() && Environment.TickCount64 < until) Flush();
            if (!ready()) throw new TimeoutException("History self-check timed out");
            Flush();
        }
        static FrameworkElement? Find(DependencyObject parent, string name)
        {
            if (parent is FrameworkElement element && element.Name == name) return element;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                if (Find(VisualTreeHelper.GetChild(parent, i), name) is { } match) return match;
            return null;
        }

        if (history.Items.Count != 1 || history.Items[0].AiText != "A 广州" || history.Items[0].IsShort)
            throw new InvalidOperationException("Image review did not produce one choice record");
        var folder = Directory.CreateTempSubdirectory("PracticeDeskSmoke");
        var uri = new Uri("http://localhost/");
        var original = http;
        var handler = new ShortHistoryHandler();
        using var mock = new HttpClient(handler) { BaseAddress = uri };
        try
        {
            http = mock;
            historyStore = new HistoryStore(uri, "tester", folder.FullName);
            history = historyStore.History;
            WriteAnswer("原剪贴板");
            var query = Resolve(new Question("short", "简述光合作用。", []), null, revision.Current, false);
            WaitFor(() => query.IsCompleted);
            query.GetAwaiter().GetResult();
            if (history.Items.Count != 1 || Clipboard.GetText() != "AI 正文")
                throw new InvalidOperationException("Progressive AI-only clipboard failed: " + Status.Text);
            Stop();
            OpenHistory(this, new RoutedEventArgs());
            Flush();
            var window = historyWindow!;
            var item = history.Items[0];
            void CheckAndClick(string buttonName, string expected)
            {
                if (Find(window.Timeline, "AiBody") is not TextBox body || !body.IsVisible ||
                    body.Text != item.AiText || body.ActualWidth <= 0)
                    throw new InvalidOperationException("History answer is not readable");
                if (Find(window.Timeline, buttonName) is not Button button || !button.IsVisible || !button.IsEnabled)
                    throw new InvalidOperationException("Missing history action " + buttonName);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                WaitFor(() => item.Ready);
                if (item.AiText != expected || item.BankText != "题库正文" || item.OriginalText != "AI 正文")
                    throw new InvalidOperationException("Wrong history edit: " + item.Notice);
            }
            CheckAndClick("ShortenButton", "1. 要点");
            if (Clipboard.GetText() != "1. 要点") throw new InvalidOperationException("Shorten copy failed");
            AutoCopyShort.IsChecked = false;
            CheckAndClick("RefreshButton", "重答正文");
            if (Clipboard.GetText() != "1. 要点") throw new InvalidOperationException("Copy preference ignored");
            if (window.Width > 360 || window.Height > 420)
                throw new InvalidOperationException("History window was not compact");
            // Send typed text, then paste text and an image through the window.
            window.ChatInput.Text = "第一问";
            var typed = window.SendTypedAsync();
            WaitFor(() => typed.IsCompleted);
            typed.GetAwaiter().GetResult();
            if (history.Chats.Count != 2 || !history.Chats[0].IsUser || history.Chats[0].Text != "第一问" ||
                history.Chats[1].IsUser || history.Chats[1].Text != "回复：第一问" ||
                history.Chats[1].Reasoning != "原始思考：第一问" ||
                handler.LastChatMessages != 1 || handler.LastChatImages != 0)
                throw new InvalidOperationException("Typed chat message failed");
            Clipboard.SetText("剪贴板提问");
            if (HistoryWindow.ClipboardHasAttachment())
                throw new InvalidOperationException("Plain text clipboard was treated as an attachment");
            window.ChatInput.Text = "剪贴板提问";
            var pasted = window.SendTypedAsync();
            WaitFor(() => pasted.IsCompleted);
            pasted.GetAwaiter().GetResult();
            if (history.Chats.Count != 4 || history.Chats[2].Text != "剪贴板提问" ||
                history.Chats[3].Text != "回复：剪贴板提问" || handler.LastChatMessages != 3)
                throw new InvalidOperationException("Pasted text did not send with context");
            var image = BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgr32, null, new byte[64], 16);
            Clipboard.SetImage(image);
            if (!HistoryWindow.ClipboardHasAttachment())
                throw new InvalidOperationException("Image clipboard was not detected as an attachment");
            var pastedImage = window.PasteAndSendAsync();
            WaitFor(() => pastedImage.IsCompleted);
            pastedImage.GetAwaiter().GetResult();
            if (history.Chats.Count != 6 || history.Chats[4].Images.Length != 1 ||
                !history.Chats[4].Images[0].StartsWith("data:image/jpeg;base64,") ||
                history.Chats[5].Text != "已收到图片" || handler.LastChatImages != 1)
                throw new InvalidOperationException("Pasted image did not upload");
            EndHistory();
            var restored = new HistoryStore(uri, "tester", folder.FullName);
            if (restored.History.Items.Count != 1 || restored.History.Items[0].AiText != "重答正文" ||
                restored.History.Chats.Count != 6 || restored.History.Chats[0].Text != "第一问" ||
                restored.History.Chats[1].Reasoning != "原始思考：第一问" ||
                restored.History.Chats[4].Images.Length != 1 ||
                new HistoryStore(uri, "other", folder.FullName).History.Items.Count != 0 ||
                new HistoryStore(uri, "other", folder.FullName).History.Chats.Count != 0)
                throw new InvalidOperationException("Encrypted history did not round-trip or leaked across accounts");
            restored.History.Clear();
            restored.Flush();
            if (folder.GetFiles().Length != 0) throw new InvalidOperationException("History did not clear");
            // A runtime failure must stay on the overlay, never restore or
            // activate the main window, and must not stop monitoring.
            WindowState = WindowState.Minimized;
            Flush();
            Fail("未匹配到题库，请补充题干或完整选项");
            Flush();
            if (WindowState != WindowState.Minimized || stateLabel.Visibility != Visibility.Visible ||
                stateLabel.Text != "未匹配到题库，请补充题干或完整选项")
                throw new InvalidOperationException("Fail restored the main window or missed the overlay");
            Stop();
            Flush();
        }
        finally
        {
            EndHistory();
            http = original;
            folder.Delete(true);
        }
    }

    sealed class ShortHistoryHandler : HttpMessageHandler
    {
        public int LastChatMessages, LastChatImages;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var data = body.RootElement;
            if (request.RequestUri!.AbsolutePath == "/api/chat")
            {
                var messages = data.GetProperty("messages");
                LastChatMessages = messages.GetArrayLength();
                var last = messages[LastChatMessages - 1];
                LastChatImages = last.TryGetProperty("images", out var images) ? images.GetArrayLength() : 0;
                string chatText = last.GetProperty("text").GetString() ?? "";
                string reply = LastChatImages > 0 ? "已收到图片" : "回复：" + chatText;
                string thoughts = "原始思考：" + chatText;
                if (data.TryGetProperty("stream", out var streaming) && streaming.ValueKind == JsonValueKind.True)
                {
                    var lines = string.Join("\n",
                        JsonSerializer.Serialize(new { type = "meta", model = "smoke-model", effort = "low", truncated = 0, context_tokens = 10, context_limit = 1000000, max_output = 384000 }),
                        JsonSerializer.Serialize(new { type = "reasoning", delta = "原始思考：" }),
                        JsonSerializer.Serialize(new { type = "reasoning", delta = chatText }),
                        JsonSerializer.Serialize(new { type = "content", delta = reply }),
                        JsonSerializer.Serialize(new { type = "done", content = reply, reasoning = thoughts, finish_reason = "stop" })) + "\n";
                    return new HttpResponseMessage { Content = new StringContent(lines, Encoding.UTF8, "application/x-ndjson") };
                }
                var payload = JsonSerializer.Serialize(new
                {
                    role = "assistant", content = reply, truncated = 0,
                    context_tokens = 10, context_limit = 1000000, max_output = 384000
                });
                return new HttpResponseMessage { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
            }
            var question = data.GetProperty("question").Deserialize<Question>()!;
            if (request.RequestUri!.AbsolutePath == "/api/resolve")
            {
                var first = new Result(question, ["题库正文"], "", "题库", review_pending: true);
                var last = first with { review_pending = false, ai_answers = ["AI 正文"], answers_match = false };
                string lines = JsonSerializer.Serialize(first) + "\n" + JsonSerializer.Serialize(last) + "\n";
                return new HttpResponseMessage { Content = new StringContent(lines, Encoding.UTF8, "application/x-ndjson") };
            }
            string text = data.GetProperty("action").GetString() switch
            {
                "shorten" when data.GetProperty("answer").GetString() == "AI 正文" => "1. 要点",
                "refresh" when !data.TryGetProperty("answer", out _) => "重答正文",
                _ => throw new InvalidDataException("Unexpected history action")
            };
            return new HttpResponseMessage { Content = AnswerFeed.Json(new Result(question, [text], "", "AI")) };
        }
    }
}

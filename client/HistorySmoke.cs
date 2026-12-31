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
        using var mock = new HttpClient(new ShortHistoryHandler()) { BaseAddress = uri };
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
            EndHistory();
            var restored = new HistoryStore(uri, "tester", folder.FullName);
            if (restored.History.Items.Count != 1 || restored.History.Items[0].AiText != "重答正文" ||
                new HistoryStore(uri, "other", folder.FullName).History.Items.Count != 0)
                throw new InvalidOperationException("Encrypted history did not round-trip or leaked across accounts");
            restored.History.Clear();
            restored.Flush();
            if (folder.GetFiles().Length != 0) throw new InvalidOperationException("History did not clear");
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
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var data = body.RootElement;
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

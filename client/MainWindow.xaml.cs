using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;
using System.Threading;
using ScreenApi = Desk.Capture;
namespace Desk;

public partial class MainWindow : Window
{
    const uint ModNoRepeat = 0x4000;
    const int HotkeyMessage = 0x0312;
    const int HotkeyId = 0x5044;

    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(125) };
    readonly TextBlock label = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 460, Padding = new Thickness(10), FontWeight = FontWeights.Medium };
    readonly TextBlock stateLabel = new()
    {
        TextWrapping = TextWrapping.Wrap,
        MaxWidth = 460,
        Padding = new Thickness(12, 8, 12, 2),
        FontWeight = FontWeights.Medium,
        FontSize = 12,
        Visibility = Visibility.Collapsed,
    };
    readonly Window popup = new() { Title = "练习答案", AllowsTransparency = true, WindowStyle = WindowStyle.None, Topmost = true, ShowActivated = false, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, SizeToContent = SizeToContent.WidthAndHeight, MaxHeight = 380, Background = Brushes.Transparent };
    readonly AnswerWindow output;
    Drawing.Bitmap? cleanFrame;
    readonly Lazy<LocalOcr> ocr = new(() => new LocalOcr());
    HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(195) };
    HttpClient? chatHttp;
    Result? current;
    Drawing.Rectangle area;
    ScreenApi.Bounds bounds;
    IntPtr target;
    string title = "", previous = "", sent = "", lastQuestion = "";
    bool ready, reading, active, finishing;
    bool supportsOcrFallback, visionEnabled = true;
    bool answerVisible;
    bool manualRunning;
    bool paused;
    readonly Revision revision = new();
    readonly AnswerVisibility visibility = new();
    CancellationTokenSource cancel = new();
    AnswerHistory history = new();
    HistoryStore? historyStore;
    HistoryWindow? historyWindow;
    long copyRequest;

    // Overlay status: capture -> upload -> waiting for the model.
    long statusSeq;
    string stage = "idle";
    long uploadShownAt;
    CancellationTokenSource? statusTimer;

    // Global manual-mode shortcut.
    HotkeyBinding hotkey = HotkeyBinding.Default;
    HwndSource? source;
    bool hotkeyRegistered;

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")]
    static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--smoke"))
        {
            try
            {
                using var ocr = new LocalOcr();
                using var bitmap = new Drawing.Bitmap(420, 70);
                using (var g = Drawing.Graphics.FromImage(bitmap))
                {
                    g.Clear(Drawing.Color.White);
                    using var font = new Drawing.Font("Arial", 26);
                    g.DrawString("Practice Desk", font, Drawing.Brushes.Black, 6, 5);
                }
                if (ocr.Read(bitmap).Length < 3) return 2;
                var q = Question.Parse("单选题\n中国的首都是哪里？\nA. 上海\nB. 广州\nC. 北京", 0);
                if (new Result(q, ["北京"], "", "题库").Render(1) != "C 北京") return 3;
                if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
                {
                    // Only on the disposable Windows runner, never on a user's --smoke run.
                    var test = new Result(new Question("short", "简述光合作用。", []),
                        ["题库正文"], "示例解析", "题库", ai_answers: ["吸收光能\r\n释放氧气"]);
                    if (AnswerCopy.TryCopy(test, true, WriteAnswer) != AnswerCopy.Outcome.Copied ||
                        Clipboard.GetText(TextDataFormat.UnicodeText) != test.ai_answers![0]) return 4;
                }
                var app = new Application();
                var w = new MainWindow();
                if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
                    w.CheckPopup();
                w.Close();
                return 0;
            }
            catch (Exception e)
            {
                if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
                    File.WriteAllText("smoke-error.txt", e.ToString());
                Console.Error.WriteLine(e);
                return 1;
            }
        }
        return new Application().Run(new MainWindow());
    }
    // Exercise the actual layered HWND on the disposable Windows runner.
    // Use deterministic cursor coordinates without moving the system pointer.
    void CheckPopup()
    {
        if (Size.Value != 12 || Size.Minimum != 6 || Size.Maximum != 36)
            throw new InvalidOperationException("Font size default or range changed");
        void Flush() => Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        void AssertNear(Drawing.Point actual, Drawing.Point expected)
        {
            if (Math.Abs(actual.X - expected.X) > 1 || Math.Abs(actual.Y - expected.Y) > 1)
                throw new InvalidOperationException($"Popup at {actual}, expected {expected}");
        }
        Show();
        double initialSeconds = MinimumDisplay.Value;
        foreach (double seconds in new[] { 1, 2.5, 5, initialSeconds })
        {
            MinimumDisplay.Value = seconds;
            if (visibility.MinimumMs != seconds * 1000)
                throw new InvalidOperationException("Display duration slider did not update the timer");
        }
        Preview(this, new RoutedEventArgs());
        Flush();
        var display = Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle);
        var expected = new PopupPlacement();
        void CheckCenter() => AssertNear(output.Bounds.Location,
            expected.Locate(display.Bounds, display.WorkingArea, output.Bounds.Size));
        CheckCenter();
        var pin = new Drawing.Point(display.WorkingArea.Left + 30, display.WorkingArea.Top + 60);
        var offset = new Drawing.Size(10, 10);
        if (!output.BeginDrag(output.Bounds.Location + offset)) throw new InvalidOperationException("Mouse capture failed");
        output.DragTo(pin + offset);
        output.EndDrag();
        Flush();
        AssertNear(output.Bounds.Location, pin);
        for (int i = 0; i < 4; i++)
        {
            popup.Hide();
            View.SelectedIndex = i;
            OpacitySlider.Value = i * 30;
            Present();
            if (!visibility.Protected(Environment.TickCount64))
                throw new InvalidOperationException("Newly shown popup was not protected");
            Flush();
            AssertNear(output.Bounds.Location, pin);
        }
        output.Center();
        Flush();
        CheckCenter();
        Ink.SelectedIndex = 2;
        Flush();
        if (!Equals(stateLabel.Foreground, label.Foreground))
            throw new InvalidOperationException("Status text did not follow the answer ink color");
        Ink.SelectedIndex = 0;
        using var baseline = new Drawing.Bitmap(100, 70, Drawing.Imaging.PixelFormat.Format32bppRgb);
        var originalKey = ScreenApi.FrameKey(baseline);
        if (originalKey != ScreenApi.FrameKey(baseline))
            throw new InvalidOperationException("Stable screenshot hash changed");
        using var screen = (Drawing.Bitmap)baseline.Clone();
        using (var g = Drawing.Graphics.FromImage(screen))
            g.FillRectangle(Drawing.Brushes.White, 20, 10, 30, 30);
        ScreenApi.IgnoreOverlay(screen, baseline, new Drawing.Rectangle(-20, 10, 100, 70),
            new Drawing.Rectangle(0, 20, 30, 30));
        if (!ScreenApi.Png(baseline).SequenceEqual(ScreenApi.Png(screen)))
            throw new InvalidOperationException("Overlay incorrectly detected as a page change");
        using (var g = Drawing.Graphics.FromImage(screen))
            g.Clear(Drawing.Color.FromArgb(20, 24, 30));
        if (!ScreenApi.SameExceptTint(baseline, screen))
            throw new InvalidOperationException("Hover tint was treated as a new question");
        screen.SetPixel(99, 69, Drawing.Color.White);
        if (ScreenApi.SameExceptTint(baseline, screen) || ScreenApi.FrameKey(screen) == originalKey)
            throw new InvalidOperationException("Contrasting content change was lost");
        // Send an image through the HTTP reader and the real WPF presentation
        // code, with a deterministic local handler on the Windows runner.
        Stop();
        Bank.ItemsSource = new[] { new BankItem(1, "测试") };
        Bank.SelectedIndex = 0;
        Model.Items.Clear();
        Model.Items.Add("smoke-model");
        Model.IsEnabled = true;
        Model.SelectedIndex = 0;
        View.SelectedIndex = 1;
        using var testClient = new HttpClient(new SmokeAnswerHandler()) { BaseAddress = new Uri("http://localhost/") };
        var original = http;
        http = testClient;
        try
        {
            var test = Resolve(null, Convert.ToBase64String(ScreenApi.Png(baseline)), revision.Current, false);
            var until = Environment.TickCount64 + 10000;
            while (!test.IsCompleted && Environment.TickCount64 < until) Flush();
            if (!test.IsCompleted) throw new TimeoutException("Image result test timed out");
            test.GetAwaiter().GetResult();
            Flush();
            if (!popup.IsVisible || label.Text != "题库答案：B 北京\nAI答案：A 广州")
                throw new InvalidOperationException("Image result did not reach popup. " + Status.Text);
            current = current! with { text_only = true, options_from_bank = true };
            Present();
            Flush();
            if (!popup.IsVisible || label.Text != "题库答案：北京\nAI答案：广州")
                throw new InvalidOperationException("Clipped screenshot used an unverified letter");
        }
        finally { http = original; }
        Stop();
        using var errorClient = new HttpClient(new ImageErrorHandler()) { BaseAddress = new Uri("http://localhost/") };
        http = errorClient;
        try
        {
            var invalid = Resolve(null, Convert.ToBase64String(ScreenApi.Png(baseline)), revision.Current, true);
            var wait = Environment.TickCount64 + 10000;
            while (!invalid.IsCompleted && Environment.TickCount64 < wait) Flush();
            if (!invalid.IsCompleted) throw new TimeoutException("Image error test timed out");
            invalid.GetAwaiter().GetResult();
            Flush();
            if (!popup.IsVisible || stateLabel.Visibility != Visibility.Visible ||
                stateLabel.Text != "截图内未包含题目" || label.Visibility == Visibility.Visible)
                throw new InvalidOperationException("Missing screenshot error overlay. " + Status.Text);
        }
        finally { http = original; }
        Pause(this, new RoutedEventArgs());
        if ((PauseButton.Content as string) != "继续")
            throw new InvalidOperationException("Pause button did not switch to Continue");
        Pause(this, new RoutedEventArgs());
        if ((PauseButton.Content as string) != "暂停")
            throw new InvalidOperationException("Continue did not restore the Pause button");
        CheckHistory();
    }

    sealed class ImageErrorHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage((System.Net.HttpStatusCode)422)
            {
                Content = new StringContent(
                    "{\"detail\":\"截图内未包含题目\"}", System.Text.Encoding.UTF8, "application/json")
            });
    }

    sealed class SmokeAnswerHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Content?.Headers.ContentLength is not > 0) throw new InvalidDataException("Missing Content-Length");
            using var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(token));
            if (!body.RootElement.GetProperty("progressive").GetBoolean() ||
                string.IsNullOrEmpty(body.RootElement.GetProperty("image").GetString()) ||
                body.RootElement.GetProperty("model").GetString() != "smoke-model" ||
                body.RootElement.GetProperty("effort").GetString() != "low")
                throw new InvalidDataException("Expected image request with selected model and default effort");
            var first = new Result(new Question("single", "测试题", ["广州", "北京"]),
                ["北京"], "", "题库", review_pending: true);
            var last = first with { ai_answers = ["广州"], answers_match = false, review_pending = false };
            var data = JsonSerializer.Serialize(first) + "\n" + JsonSerializer.Serialize(last) + "\n";
            return new HttpResponseMessage { Content = new StringContent(data, System.Text.Encoding.UTF8, "application/x-ndjson") };
        }
    }

    public MainWindow()
    {
        InitializeComponent();
        LoadMinimumDisplay();
        label.Foreground = stateLabel.Foreground = InkBrush();
        var content = new StackPanel();
        content.Children.Add(stateLabel);
        content.Children.Add(new ScrollViewer { Content = label, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 330 });
        popup.Content = content;
        output = new AnswerWindow(popup, label, () =>
            (timer.IsEnabled || manualRunning) && !area.IsEmpty ? Forms.Screen.FromRectangle(area) :
            Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle));
        popup.Closing += (_, e) => { if (!finishing) { e.Cancel = true; popup.Hide(); } };
        Closed += (_, _) => { finishing = true; Stop(); EndHistory(); popup.Close(); chatHttp?.Dispose(); http.Dispose(); };
        SourceInitialized += (_, _) =>
        {
            source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            source?.AddHook(WndProc);
        };
        timer.Tick += Tick;
        Manual.TextChanged += (_, _) => Invalidate();
        LoadHotkey();
        LoadEffort();
        ready = true;
        var file = Path.Combine(AppContext.BaseDirectory, "server.txt");
        if (File.Exists(file)) Address.Text = File.ReadAllText(file).Trim();
    }
    void LoadMinimumDisplay()
    {
        var settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PracticeDesk");
        var durationFile = Path.Combine(settings, "minimum-display-ms.txt");
        try
        {
            if (File.Exists(durationFile) && int.TryParse(File.ReadAllText(durationFile), out int ms)
                && ms is >= 1000 and <= 5000 && ms % 500 == 0)
                visibility.MinimumMs = ms;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        int initialMs = visibility.MinimumMs;
        MinimumDisplay.Value = initialMs / 1000.0;
        MinimumDisplay.ValueChanged += (_, e) => visibility.MinimumMs = (int)Math.Round(e.NewValue * 1000);
        Closed += (_, _) =>
        {
            if (initialMs == visibility.MinimumMs) return;
            try
            {
                Directory.CreateDirectory(settings);
                File.WriteAllText(durationFile, visibility.MinimumMs.ToString());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        };
    }
    static async Task<T> Request<T>(HttpClient client, string path, object? body = null, CancellationToken token = default)
    {
        using var r = body == null ? await client.GetAsync(path, token) : await client.PostAsync(path, AnswerFeed.Json(body), token);
        await AnswerFeed.CheckResponse(r, token);
        var json = await r.Content.ReadAsStringAsync(token);
        return JsonSerializer.Deserialize<T>(json) ?? throw new Exception("服务器未返回数据");
    }
    async void SignIn(object sender, RoutedEventArgs e)
    {
        Login.IsEnabled = false;
        try
        {
            var root = new Uri(Address.Text.Trim().TrimEnd('/') + "/");
            if (root.Scheme != "https" && !(root.Scheme == "http" && root.IsLoopback)) throw new Exception("远程地址必须使用 HTTPS");
            chatHttp?.Dispose(); chatHttp = null;
            http.Dispose(); http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = root, Timeout = TimeSpan.FromSeconds(195) };
            Status.Text = "连接服务器…";
            string account = Username.Text.Trim();
            var d = await Request<JsonElement>(http, "api/login", new { name = account, password = Password.Password });
            Password.Clear();
            var loginToken = d.GetProperty("token").GetString();
            supportsOcrFallback = d.TryGetProperty("ocr_fallback", out var fallback) && fallback.ValueKind == JsonValueKind.True;
            visionEnabled = !d.TryGetProperty("vision", out var vision) || vision.ValueKind == JsonValueKind.True;
            http.DefaultRequestHeaders.Authorization = new("Bearer", loginToken);
            // Chat replies may be long; allow up to 20 minutes for /api/chat only.
            chatHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = root, Timeout = TimeSpan.FromMinutes(20) };
            chatHttp.DefaultRequestHeaders.Authorization = new("Bearer", loginToken);
            var banks = await Request<BankItem[]>(http, "api/banks");
            await LoadModelsAsync();
            if (banks.Length > 1 && d.TryGetProperty("all_banks", out var all) && all.ValueKind == JsonValueKind.True)
                banks = [new BankItem(0, "全题库 · 所有启用科目"), .. banks];
            Bank.ItemsSource = banks; Bank.SelectedIndex = banks.Length > 0 ? 0 : -1;
            // Load the two local models before the first screenshot. A model
            // installation failure still leaves web text and vision available.
            _ = Task.Run(() => { try { _ = ocr.Value; } catch (Exception) { } });
            historyStore = new HistoryStore(root, account);
            history = historyStore.History;
            Session.Visibility = Exit.Visibility = HistoryButton.Visibility = Visibility.Visible; LoginPanel.Visibility = Visibility.Collapsed;
            Status.Text = banks.Length > 0 ? "选择练习网页，再框选题区。" : "暂无已启用的题库，请联系管理员。";
        }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally { Login.IsEnabled = true; }
    }
    async Task LoadModelsAsync()
    {
        var items = new List<string>();
        string? selectedDefault = null;
        List<string>? efforts = null;
        string? defaultEffort = null;
        try
        {
            using var r = await http.GetAsync("api/models");
            if (r.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
                if (doc.RootElement.TryGetProperty("models", out var list) && list.ValueKind == JsonValueKind.Array)
                    foreach (var item in list.EnumerateArray())
                    {
                        var name = item.GetString();
                        if (!string.IsNullOrWhiteSpace(name) && !items.Contains(name)) items.Add(name);
                    }
                if (doc.RootElement.TryGetProperty("default", out var def) && def.ValueKind == JsonValueKind.String)
                    selectedDefault = def.GetString();
                if (doc.RootElement.TryGetProperty("efforts", out var effortList) && effortList.ValueKind == JsonValueKind.Array)
                {
                    efforts = new List<string>();
                    foreach (var item in effortList.EnumerateArray())
                    {
                        var name = item.GetString();
                        if (!string.IsNullOrWhiteSpace(name) && !efforts.Contains(name)) efforts.Add(name);
                    }
                }
                if (doc.RootElement.TryGetProperty("default_effort", out var de) && de.ValueKind == JsonValueKind.String)
                    defaultEffort = de.GetString();
            }
        }
        catch { }
        SetEfforts(efforts != null ? efforts : DefaultEfforts, ReadSavedEffort() ?? defaultEffort ?? DefaultEffort);
        Model.Items.Clear();
        if (items.Count == 0)
        {
            Model.Items.Add("服务端未配置可切换模型");
            Model.IsEnabled = false;
            Model.SelectedIndex = 0;
            Effort.IsEnabled = false;
            return;
        }
        foreach (var name in items) Model.Items.Add(name);
        Model.IsEnabled = true;
        int index = selectedDefault == null ? -1 : items.IndexOf(selectedDefault);
        Model.SelectedIndex = index >= 0 ? index : 0;
    }
    string? SelectedModel()
    {
        if (!Model.IsEnabled || Model.SelectedItem is not string name || string.IsNullOrWhiteSpace(name)) return null;
        return name;
    }
    void ModelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || Session.Visibility != Visibility.Visible) return;
        if (SelectedModel() is string name)
            Status.Text = "当前模型：" + name + "。切换模型后下一次查询生效。";
    }

    // ---------- reasoning effort ----------

    static readonly string[] DefaultEfforts = ["minimal", "low", "high", "max"];
    const string DefaultEffort = "low";
    static string EffortFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PracticeDesk", "effort.txt");

    string? ReadSavedEffort()
    {
        try
        {
            if (!File.Exists(EffortFile)) return null;
            var value = File.ReadAllText(EffortFile).Trim().ToLowerInvariant();
            return DefaultEfforts.Contains(value) ? value : null;
        }
        catch { return null; }
    }
    void LoadEffort() => SetEfforts(DefaultEfforts, ReadSavedEffort() ?? DefaultEffort);
    void SetEfforts(IEnumerable<string> values, string preferred)
    {
        var items = values
            .Select(v => (v ?? "").Trim().ToLowerInvariant())
            .Where(v => v.Length > 0)
            .Distinct()
            .ToList();
        if (items.Count == 0) items.AddRange(DefaultEfforts);
        Effort.Items.Clear();
        foreach (var item in items) Effort.Items.Add(item);
        var pick = items.FirstOrDefault(v => v == preferred.Trim().ToLowerInvariant());
        Effort.SelectedItem = pick ?? items[0];
        Effort.IsEnabled = true;
    }
    string? SelectedEffort()
    {
        if (!Effort.IsEnabled || Effort.SelectedItem is not string value || string.IsNullOrWhiteSpace(value)) return null;
        return value;
    }
    void SaveEffort()
    {
        try
        {
            var dir = Path.GetDirectoryName(EffortFile);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (Effort.SelectedItem is string value) File.WriteAllText(EffortFile, value);
        }
        catch { }
    }
    void EffortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready) return;
        SaveEffort();
        if (Session.Visibility != Visibility.Visible) return;
        if (SelectedEffort() is string value)
            Status.Text = "思考强度：" + value + "。下一次查询生效。";
    }
    async void SignOut(object sender, RoutedEventArgs e)
    {
        Stop(); EndHistory(); target = IntPtr.Zero; area = Drawing.Rectangle.Empty; Manual.Clear();
        supportsOcrFallback = false;
        Model.Items.Clear(); Model.Items.Add("服务端未配置可切换模型"); Model.IsEnabled = false;
        Effort.IsEnabled = false;
        chatHttp?.Dispose(); chatHttp = null;
        var old = http; Session.Visibility = Exit.Visibility = HistoryButton.Visibility = Visibility.Collapsed; LoginPanel.Visibility = Visibility.Visible;
        Status.Text = "已退出。"; try { await old.PostAsync("api/logout", AnswerFeed.Json(new { })); } catch { } finally { old.Dispose(); }
    }
    void OpenHistory(object sender, RoutedEventArgs e)
    {
        if (historyWindow != null)
        {
            if (historyWindow.WindowState == WindowState.Minimized) historyWindow.WindowState = WindowState.Normal;
            historyWindow.Activate();
            return;
        }
        historyWindow = new HistoryWindow(history, historyStore, ReviseShort, ChatWithAi) { Owner = this };
        // A manual-mode overlay may otherwise cover the answer and buttons.
        historyWindow.Activated += (_, _) => popup.Topmost = false;
        historyWindow.Deactivated += (_, _) => { if (!finishing) popup.Topmost = true; };
        historyWindow.Closed += (_, _) => historyWindow = null;
        historyWindow.Show();
    }

    void EndHistory()
    {
        historyWindow?.Close();
        historyStore?.Flush();
        historyStore = null;
        history = new AnswerHistory();
    }

    Task<ChatReply> ChatWithAi(IReadOnlyList<ChatMessage> messages, ChatStreamHandlers handlers, CancellationToken token) =>
        AnswerFeed.Chat(chatHttp ?? http, messages, SelectedModel(), SelectedEffort(), token,
            handlers.OnReasoning, handlers.OnContent);

    async Task<string> ReviseShort(HistoryEntry entry, bool shorten, CancellationToken token)
    {
        var book = history;
        var turn = entry.Turn;
        if (turn.Reply == null || !book.Items.Contains(entry)) return "";
        var model = SelectedModel();
        var effort = SelectedEffort();
        var request = ++copyRequest;
        var result = await AnswerFeed.Revise(http, turn.Bank.id, turn.Reply.question,
            shorten ? entry.ShortenText : null, model, effort, token);
        token.ThrowIfCancellationRequested();
        if (book != history || !book.Items.Contains(entry)) return "";
        book.Revise(entry, new(result.answers[0], result.explanation, shorten, model, effort));
        return AnswerCopy.TryCopy(result, request == copyRequest && AutoCopyShort.IsChecked == true, WriteAnswer) switch
        {
            AnswerCopy.Outcome.Copied => "已复制 AI 答案",
            AnswerCopy.Outcome.Unavailable => "剪贴板不可用，可选中正文手动复制。",
            _ => ""
        };
    }

    void Demo(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(new Uri(http.BaseAddress!, "static/demo.html").ToString()) { UseShellExecute = true }); }
        catch (Exception ex) { Status.Text = ex.Message; }
    }
    void Invalidate(bool finishInHistory = false)
    {
        revision.Next();
        if (!finishInHistory) { cancel.Cancel(); cancel.Dispose(); cancel = new(); }
        cleanFrame?.Dispose(); cleanFrame = null;
        previous = sent = lastQuestion = ""; current = null;
        HideOverlay();
    }
    void Stop()
    {
        timer.Stop(); active = false;
        manualRunning = false; RemoveHotkey();
        paused = false;
        if (PauseButton != null) PauseButton.Content = "暂停";
        Invalidate();
    }
    void Changed(object sender, SelectionChangedEventArgs e) { if (!ready) return; Stop(); target = IntPtr.Zero; Status.Text = "设置已更改，请重新框选。"; }
    void Pause(object sender, RoutedEventArgs e)
    {
        if (paused)
        {
            Retry(sender, e);
            return;
        }
        Stop();
        paused = true;
        PauseButton.Content = "继续";
        Status.Text = "已暂停。点击「继续」恢复检测。";
    }
    void Retry(object sender, RoutedEventArgs e)
    {
        Stop(); if (target == IntPtr.Zero) { Status.Text = "请先框选题区。"; return; }
        if (Trigger.SelectedIndex == 1)
        {
            manualRunning = true;
            if (!InstallHotkey())
            {
                manualRunning = false;
                Status.Text = "快捷键 " + hotkey + " 已被占用，请更换。";
                return;
            }
            Status.Text = "手动模式已开启：按 " + hotkey + " 截取选区搜题。";
            WindowState = WindowState.Minimized;
            return;
        }
        if (InstallHotkey())
            Status.Text = "请切回绑定的网页（按 " + hotkey + " 可立即截图搜题）。";
        else
            Status.Text = "请切回绑定的网页（快捷键 " + hotkey + " 被占用，手动触发不可用）。";
        timer.Start(); WindowState = WindowState.Minimized;
    }
    async void SelectArea(object sender, RoutedEventArgs e)
    {
        Stop(); target = IntPtr.Zero;
        if (Bank.SelectedItem == null) { Status.Text = "请先选择题库"; return; }
        if (Mode.SelectedIndex == 2 && !visionEnabled)
        {
            Status.Text = "管理员未启用图片识别，请使用本地 OCR 或启用后重新登录。";
            return;
        }
        WindowState = WindowState.Minimized;
        await Task.Delay(420);
        using var picker = new Selector();
        if (picker.ShowDialog() != Forms.DialogResult.OK) { WindowState = WindowState.Normal; return; }
        area = picker.Selected;
        await Task.Delay(260);
        target = ScreenApi.At(area.Left + area.Width / 2, area.Top + area.Height / 2);
        title = ScreenApi.Title(target); bounds = ScreenApi.Position(target);
        if (target == IntPtr.Zero || title.Length == 0 || !ScreenApi.Clear(area, target))
        {
            target = IntPtr.Zero; Fail("请选择同一练习窗口内的完整区域。"); return;
        }
        if (Trigger.SelectedIndex == 1)
        {
            manualRunning = true;
            if (!InstallHotkey())
            {
                manualRunning = false;
                Fail("快捷键 " + hotkey + " 已被占用，请更换。");
                return;
            }
            Status.Text = "手动模式已开启：按 " + hotkey + " 截取选区搜题。";
            WindowState = WindowState.Minimized;
            return;
        }
        // Automatic monitoring also keeps the hotkey alive for instant capture.
        if (InstallHotkey())
            Status.Text = "正在监测题区（按 " + hotkey + " 立即截图搜题）";
        else
            Status.Text = "正在监测题区（快捷键 " + hotkey + " 被占用，手动触发不可用）";
        timer.Start();
    }
    void CenterAnswer(object sender, RoutedEventArgs e)
    {
        output.Center();
        if (!popup.IsVisible && !timer.IsEnabled && !manualRunning) Preview(sender, e);
        Status.Text = "已恢复居中。按住答案文字或周围留白可拖动。";
    }
    void Fail(string message)
    {
        // Background errors must never restore or activate the main window.
        // Keep the current monitoring state and show the error in the overlay.
        Status.Text = message;
        ShowErrorStatus(revision.Current, message);
    }
    bool BoundWindowActive() => target != IntPtr.Zero && ScreenApi.GetForegroundWindow() == target &&
        ScreenApi.Title(target) == title && ScreenApi.Position(target) == bounds;
    bool Focused() => BoundWindowActive() && ScreenApi.Clear(area, target, output.Handle);

    // ---------- global hotkey / manual mode ----------

    static string HotkeyFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PracticeDesk", "hotkey.txt");

    void LoadHotkey()
    {
        try
        {
            if (File.Exists(HotkeyFile) && HotkeyBinding.TryParse(File.ReadAllText(HotkeyFile).Trim(), out var saved))
                hotkey = saved;
        }
        catch { }
        Hotkey.Text = hotkey.ToString();
    }
    void SaveHotkey()
    {
        try
        {
            var dir = Path.GetDirectoryName(HotkeyFile);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(HotkeyFile, hotkey.ToString());
        }
        catch { }
    }
    void RecordHotkey(object sender, KeyEventArgs e)
    {
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.None) return;
        var candidate = new HotkeyBinding(Keyboard.Modifiers, key);
        if (!candidate.IsAllowed)
        {
            Status.Text = "请使用 F1–F24，或搭配 Ctrl / Alt / Shift / Win 的字母、数字键。";
            return;
        }
        var old = hotkey;
        hotkey = candidate;
        bool running = manualRunning || timer.IsEnabled;
        if (running && !InstallHotkey())
        {
            hotkey = old;
            Hotkey.Text = old.ToString();
            InstallHotkey();
            Status.Text = "快捷键 " + candidate + " 已被占用，请更换。";
            return;
        }
        Hotkey.Text = hotkey.ToString();
        SaveHotkey();
        Status.Text = manualRunning
            ? "手动模式已开启：按 " + hotkey + " 截取选区搜题。"
            : timer.IsEnabled
                ? "快捷键已更新：按 " + hotkey + " 可立即截图搜题。"
                : "截图快捷键已设为 " + hotkey + "。";
    }
    bool InstallHotkey()
    {
        RemoveHotkey();
        if (source == null || source.Handle == IntPtr.Zero) return false;
        if (!RegisterHotKey(source.Handle, HotkeyId, hotkey.Win32Modifiers | ModNoRepeat, hotkey.VirtualKey))
            return false;
        hotkeyRegistered = true;
        return true;
    }
    void RemoveHotkey()
    {
        if (hotkeyRegistered && source != null)
            UnregisterHotKey(source.Handle, HotkeyId);
        hotkeyRegistered = false;
    }
    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == HotkeyMessage && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            if (manualRunning)
                Dispatcher.BeginInvoke(new Action(() => { _ = ManualCaptureAsync(); }));
            else if (timer.IsEnabled)
                Dispatcher.BeginInvoke(new Action(() => { _ = ManualCaptureAsync(true); }));
        }
        return IntPtr.Zero;
    }

    // ---------- overlay status ----------

    void CancelStatusTimer()
    {
        if (statusTimer == null) return;
        try { statusTimer.Cancel(); } catch { }
        statusTimer.Dispose();
        statusTimer = null;
    }
    void HideOverlay()
    {
        CancelStatusTimer();
        statusSeq = 0; stage = "idle"; uploadShownAt = 0;
        stateLabel.Text = ""; stateLabel.Visibility = Visibility.Collapsed;
        answerVisible = false;
        label.Visibility = Visibility.Collapsed;
        if (popup.IsVisible) popup.Hide();
    }
    void ApplyStatus(string text)
    {
        bool hasStatus = !string.IsNullOrEmpty(text);
        stateLabel.Text = text ?? "";
        stateLabel.Visibility = hasStatus ? Visibility.Visible : Visibility.Collapsed;
        label.Visibility = answerVisible ? Visibility.Visible : Visibility.Collapsed;
        if (!answerVisible && !hasStatus)
        {
            if (popup.IsVisible) popup.Hide();
            return;
        }
        if (!popup.IsVisible) popup.Show();
        popup.UpdateLayout();
        output.Reposition();
    }
    void ResetStatusForRequest(long seq)
    {
        if (seq != revision.Current) return;
        CancelStatusTimer();
        statusSeq = seq; stage = "capture"; uploadShownAt = 0;
        ApplyStatus("");
        ScheduleCaptureStatus(seq);
    }
    async void ScheduleCaptureStatus(long seq)
    {
        CancelStatusTimer();
        var cts = new CancellationTokenSource();
        statusTimer = cts;
        try { await Task.Delay(160, cts.Token); }
        catch (OperationCanceledException) { return; }
        catch (ObjectDisposedException) { return; }
        if (seq != revision.Current || seq != statusSeq || stage != "capture") return;
        ApplyStatus("正在截图");
    }
    void BeginUpload(long seq)
    {
        if (seq != revision.Current) return;
        CancelStatusTimer();
        statusSeq = seq; stage = "upload"; uploadShownAt = Environment.TickCount64;
        ApplyStatus("正在上传");
    }
    void MarkUploaded(long seq)
    {
        if (seq != revision.Current || seq != statusSeq || stage != "upload") return;
        CancelStatusTimer();
        stage = "think";
        long wait = 280 - (Environment.TickCount64 - uploadShownAt);
        if (wait <= 0) { ApplyStatus("思考中.."); return; }
        var cts = new CancellationTokenSource();
        statusTimer = cts;
        _ = ShowThinkingLater(seq, cts, (int)wait);
    }
    async Task ShowThinkingLater(long seq, CancellationTokenSource cts, int delay)
    {
        try { await Task.Delay(delay, cts.Token); }
        catch (OperationCanceledException) { return; }
        catch (ObjectDisposedException) { return; }
        if (seq != revision.Current || seq != statusSeq || stage != "think") return;
        ApplyStatus("思考中..");
    }
    void SetThinkingNow(long seq)
    {
        if (seq != revision.Current || seq != statusSeq) return;
        CancelStatusTimer();
        stage = "think";
        ApplyStatus("思考中..");
    }
    void ClearStatus(long seq)
    {
        if (seq == 0 || seq != statusSeq) return;
        CancelStatusTimer();
        statusSeq = 0; stage = "idle"; uploadShownAt = 0;
        ApplyStatus("");
    }
    void ShowErrorStatus(long seq, string message)
    {
        if (seq != revision.Current) return;
        CancelStatusTimer();
        statusSeq = seq; stage = "error";
        ApplyStatus(message);
    }
    void PostUploaded(long seq)
    {
        if (finishing || Dispatcher.HasShutdownStarted) return;
        try { Dispatcher.BeginInvoke(new Action(() => MarkUploaded(seq))); } catch { }
    }

    // ---------- page monitoring ----------

    Task<Question?> LocalProbe(Drawing.Bitmap bmp, int selected, CancellationToken token)
    {
        var clone = (Drawing.Bitmap)bmp.Clone();
        return Task.Run(() =>
        {
            using (clone)
            {
                try
                {
                    var text = ocr.Value.Read(clone, out bool missing, token);
                    return Question.ParseOcr(text, selected, missing);
                }
                catch (Exception) { return null; }
            }
        });
    }

    async Task<Question?> RecognizeAsync(int mode, int selected, Drawing.Bitmap bmp, long seq)
    {
        if (mode == 2) return null;
        var token = cancel.Token;
        var local = LocalProbe(bmp, selected, token);
        if (mode == 0 && BoundWindowActive())
        {
            // UI Automation often has the complete page text before OCR has
            // loaded. Race the two locally before asking the server for help.
            var a = area; var h = target;
            async Task<Question?> PageText()
            {
                try
                {
                    var text = await Task.Run(() => ScreenApi.VisibleText(h, a))
                        .WaitAsync(TimeSpan.FromMilliseconds(650), token);
                    return Question.Parse(text, selected, lookup: true);
                }
                catch (Exception) { return null; }
            }
            var page = PageText();
            var first = await Task.WhenAny(local, page);
            if (!revision.Accept(seq)) return null;
            var quick = await first;
            if (quick != null && (first == local && quick.type != "partial" ||
                quick.type is "single" or "multi" && quick.options.Length >= 4 ||
                quick.type == "judge" && quick.options.Length == 2))
                return quick;
            var second = await (first == local ? page : local);
            if (second != null && (quick == null || second.type != "partial")) return second;
            if (quick != null) return quick;
        }
        var result = await local;
        if (result == null && !supportsOcrFallback) throw new FormatException("截图内未包含题目");
        return result;
    }

    async void Tick(object? sender, EventArgs e)
    {
        try
        {
            // A drag or scroll can activate the answer window. Suspend capture
            // without hiding it until the user returns to the practice page.
            if (output.Dragging || (popup.IsVisible && popup.IsActive)) return;
            if (!Focused())
            {
                // A temporary tooltip can cover a sample point. Never capture
                // through it; keep the answer only on the same bound page.
                if (BoundWindowActive())
                {
                    if (answerVisible && popup.IsVisible && visibility.Protected(Environment.TickCount64)) return;
                    if (!answerVisible && sent.Length > 0 && !visibility.RequestObsolete(true, Environment.TickCount64)) return;
                }
                // Switching to our history must not cancel the second line of a
                // review. Invalidate the overlay and clipboard immediately.
                if (active) { Invalidate(finishInHistory: IsActive || historyWindow?.IsActive == true); active = false; }
                Status.Text = "暂停读取。请返回原网页，若标题或位置改变请重新框选。"; return;
            }
            active = true;
            using var bmp = ScreenApi.Grab(area);
            // The default centre can be inside the question. During change
            // detection only, ignore the pixels currently covered by our own
            // window. A changed frame must be recaptured with it hidden.
            bool overlay = popup.IsVisible;
            if (overlay && cleanFrame != null)
                ScreenApi.IgnoreOverlay(bmp, cleanFrame, area, output.Bounds);
            var hash = ScreenApi.FrameKey(bmp);
            bool changed = hash != previous;
            // Compare to the original clean frame, not to consecutive tinted
            // frames. A gradual transition must not move the baseline.
            if (changed && cleanFrame != null && sent == previous && sent.Length > 0 &&
                ScreenApi.SameExceptTint(cleanFrame, bmp)) changed = false;
            bool answerShown = answerVisible;
            if (answerShown && !visibility.ShouldRefresh(changed, Environment.TickCount64)) return;
            if (!answerShown && sent.Length > 0 && !visibility.RequestObsolete(changed, Environment.TickCount64))
                return;
            if (changed)
            {
                revision.Next(); cancel.Cancel(); cancel.Dispose(); cancel = new();
                previous = answerShown ? "" : hash;
                sent = ""; HideOverlay();
                Status.Text = "等待题区稳定…"; return;
            }
            // With a tolerated tint, hash can differ even though this exact
            // page already has an outstanding request. Do not submit twice.
            if (answerShown || reading || previous == sent) return;
            cleanFrame?.Dispose();
            cleanFrame = (Drawing.Bitmap)bmp.Clone();
            sent = hash;
            visibility.BeginRequest();
            var seq = revision.Current; var mode = Mode.SelectedIndex; var selected = Kind.SelectedIndex;
            ResetStatusForRequest(seq);
            Question? q = null;
            if (mode != 2)
            {
                reading = true;
                try { q = await RecognizeAsync(mode, selected, bmp, seq); }
                catch (Exception)
                {
                    if (!revision.Accept(seq)) return;
                    ShowErrorStatus(seq, "截图内未包含题目");
                    Status.Text = "截图内未包含题目，继续监测题区。";
                    return;
                }
                finally { reading = false; }
            }
            if(!revision.Accept(seq)) return;
            if(!Focused()) {sent=""; ClearStatus(seq); return;}
            var id = q == null ? hash : JsonSerializer.Serialize(q);
            if (id == lastQuestion && current is { review_pending: false }) { Present(); ClearStatus(seq); return; }
            lastQuestion = id; current = null;
            await Resolve(q, mode == 2 ? Convert.ToBase64String(ScreenApi.Png(bmp)) : null, seq, true, frame: bmp);
        }
        catch (Exception ex) { Fail(ex.Message); }
    }

    // ---------- manual capture ----------

    // Manual mode runs this on every hotkey press. While automatic monitoring
    // is active (forced: true) the hotkey triggers one immediate capture and
    // the monitor baseline is re-synced afterwards, so the timer neither
    // re-submits the same page nor clears the freshly shown answer.
    async Task ManualCaptureAsync(bool forced = false)
    {
        if ((!manualRunning && !forced) || target == IntPtr.Zero || area.IsEmpty) return;
        bool keepAlive = manualRunning || forced;
        long seq = 0;
        try
        {
            revision.Next(); cancel.Cancel(); cancel.Dispose(); cancel = new();
            previous = sent = lastQuestion = "";
            seq = revision.Current;
            visibility.BeginRequest();
            CancelStatusTimer();
            statusSeq = seq; stage = "capture"; uploadShownAt = 0;
            // Keep the previous answer on screen; only clear the status line.
            ApplyStatus("");
            bool overlap = answerVisible && popup.IsVisible && output.Handle != IntPtr.Zero && Intersects(area, output.Bounds);
            if (overlap) { popup.Hide(); await Task.Delay(55); }
            Drawing.Bitmap bmp;
            try { bmp = ScreenApi.Grab(area); }
            finally
            {
                if (overlap && answerVisible && seq == revision.Current) ApplyStatus("");
            }
            using (bmp)
            {
                if (!revision.Accept(seq)) return;
                cleanFrame?.Dispose();
                cleanFrame = (Drawing.Bitmap)bmp.Clone();
                // Install the forced-capture baseline before OCR/network I/O.
                // Otherwise the next timer tick can cancel this exact request.
                if (forced)
                {
                    previous = sent = ScreenApi.FrameKey(bmp);
                    active = true;
                }
                ScheduleCaptureStatus(seq);
                var mode = Mode.SelectedIndex; var selected = Kind.SelectedIndex;
                Question? q = null;
                if (mode != 2)
                {
                    reading = true;
                    try { q = await RecognizeAsync(mode, selected, bmp, seq); }
                    catch (FormatException)
                    {
                        if (seq != revision.Current) return;
                        ShowErrorStatus(seq, "截图内未包含题目");
                        Status.Text = "截图内未包含题目。按 " + hotkey + " 重新截图。";
                        return;
                    }
                    finally { reading = false; }
                }
                if (!revision.Accept(seq)) return;
                var image = mode == 2 ? Convert.ToBase64String(ScreenApi.Png(bmp)) : null;
                if (forced) lastQuestion = q == null ? sent : JsonSerializer.Serialize(q);
                await Resolve(q, image, seq, forced, preserve: true, frame: bmp);
            }
        }
        catch (FormatException)
        {
            if (seq == revision.Current && keepAlive)
            {
                ShowErrorStatus(seq, "截图内未包含题目");
                Status.Text = manualRunning
                    ? "截图内未包含题目。按 " + hotkey + " 重新截图。"
                    : "截图内未包含题目，继续监测题区。";
            }
        }
        catch (Exception ex)
        {
            if (seq == revision.Current && keepAlive)
            {
                ClearStatus(seq);
                Status.Text = ex.Message;
                ShowErrorStatus(seq, "识别失败，请重试");
            }
        }
    }
    static bool Intersects(Drawing.Rectangle a, Drawing.Rectangle b) =>
        !Drawing.Rectangle.Intersect(a, b).IsEmpty;

    async void Submit(object sender, RoutedEventArgs e)
    {
        Stop();
        try { var q = Question.Parse(Manual.Text, Kind.SelectedIndex, lookup: true); await Resolve(q, null, revision.Current, false); }
        catch (Exception ex) { Status.Text = ex.Message; }
    }
    async Task Resolve(Question? question, string? image, long seq, bool auto, bool preserve = false, Drawing.Bitmap? frame = null)
    {
        if (Bank.SelectedItem is not BankItem item) { Status.Text = "请先选择科目"; return; }
        Status.Text = image == null ? "查询中…" : "正在识别截图并查询答案…";
        BeginUpload(seq);
        var token = cancel.Token;
        var model = SelectedModel();
        var effort = SelectedEffort();
        bool displayed = false;
        var request = ++copyRequest;
        var book = history;
        var entry = book.Begin(item, question, model, effort);
        int selected = Kind.SelectedIndex;
        string OriginalCrop()
        {
            token.ThrowIfCancellationRequested();
            if (!revision.Accept(seq) || book != history || finishing)
                throw new OperationCanceledException();
            // Success now depends on image content. Two diagrams can have
            // the exact same OCR text, so text alone cannot reuse this reply.
            if (auto) lastQuestion = sent;
            entry.UseImageTranscription();
            Status.Text = "识别文字不足，正在发送原选区截图进行 AI 识图…";
            BeginUpload(seq);
            return Convert.ToBase64String(ScreenApi.Png(frame!));
        }
        try
        {
            await foreach (var r in AnswerFeed.Read(http, item.id, question, image, token, model, effort,
                () => PostUploaded(seq), capture: auto || preserve || question?.inferred == true,
                localHint: image != null && frame != null ? ct => LocalProbe(frame, selected, ct) : null,
                ocrImage: supportsOcrFallback && frame != null && image == null ? OriginalCrop : null))
            {
                if (token.IsCancellationRequested || book != history) return;
                book.Receive(entry, r);
                if (!revision.Accept(seq)) continue;
                if (auto && !await CanShow(seq, token)) continue;
                if (!revision.Accept(seq)) continue;
                current = r;
                Present();
                if (!revision.Accept(seq)) return;
                if (r.review_pending) SetThinkingNow(seq); else ClearStatus(seq);
                var copy = AnswerCopy.TryCopy(r, request == copyRequest && AutoCopyShort.IsChecked == true, WriteAnswer);
                if (copy == AnswerCopy.Outcome.Copied)
                    Status.Text = "已复制 AI 简答题正文，可按 Ctrl+V 粘贴。";
                else if (copy == AnswerCopy.Outcome.Unavailable)
                    Status.Text = "剪贴板不可用，可在答题历史中选中正文手动复制。";
                else if (r.question.type == "short" && !r.review_pending && r.AiAnswers == null && AutoCopyShort.IsChecked == true)
                    Status.Text = "只有题库答案，剪贴板未更改。";
                displayed = true;
            }
            if (revision.Accept(seq)) ClearStatus(seq);
        }
        catch (Exception ex)
        {
            if (!revision.Accept(seq)) return;
            if (!displayed && image != null && ex is ApiException { Status: 422 } bad &&
                bad.Message == "截图内未包含题目")
            {
                ShowErrorStatus(seq, "截图内未包含题目");
                Status.Text = auto ? "截图内未包含题目，继续监测题区。" : "截图内未包含题目。";
                return;
            }
            ClearStatus(seq);
            if (displayed && ex is IOException or HttpRequestException or OperationCanceledException or JsonException)
            {
                if (current != null) current = current with { review_pending = false };
                Status.Text = "AI 复核中断，保留题库答案。";
                return;
            }
            if (preserve)
            {
                string notice = ex is OperationCanceledException ? "连接超时" : ex.Message;
                Status.Text = notice;
                ShowErrorStatus(seq, notice);
                return;
            }
            Fail(ex is OperationCanceledException ? "连接超时" : ex.Message);
        }
        finally { book.Finish(entry); }
    }

    async Task<bool> CanShow(long seq, CancellationToken token)
    {
        // A response may arrive during a transient hover or cursor blink.
        // Wait for the original frame, without submitting the screenshot again.
        for (int attempt = 0; attempt <= 8; attempt++)
        {
            if (!revision.Accept(seq)) return false;
            while (popup.IsVisible && (output.Dragging || popup.IsActive))
                await Task.Delay(160, token);
            if (!BoundWindowActive()) break;
            if (Focused() && cleanFrame != null)
            {
                using var frame = ScreenApi.Grab(area);
                if (popup.IsVisible) ScreenApi.IgnoreOverlay(frame, cleanFrame, area, output.Bounds);
                if (ScreenApi.SameExceptTint(cleanFrame, frame)) return true;
            }
            if (attempt < 8) await Task.Delay(160, token);
        }
        if (revision.Accept(seq) && !answerVisible)
        {
            sent = "";
            ClearStatus(seq);
            Status.Text = "题区已变化，等待重新识别。";
        }
        return false;
    }

    static void WriteAnswer(string text)
    {
        Clipboard.SetText(text, TextDataFormat.UnicodeText);
    }
    void Preview(object sender, RoutedEventArgs e)
    {
        Stop(); current = new Result(new Question("single", "中国的首都是哪里？", ["上海", "广州", "北京"]), ["北京"], "北京是中国的首都。", "显示预览");
        Present();
    }
    Brush InkBrush() => Ink.SelectedIndex switch { 1 => Brushes.White, 2 => Brushes.RoyalBlue, _ => Brushes.Black };
    void StyleChanged(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        label.Foreground = stateLabel.Foreground = InkBrush();
        if (current != null && popup.IsVisible) Present();
    }
    void Present()
    {
        if (current == null) return;
        label.Text = current.Render(View.SelectedIndex);
        label.FontSize = Size.Value;
        label.Foreground = stateLabel.Foreground = InkBrush();
        popup.Background = new SolidColorBrush(Color.FromArgb((byte)(255 * OpacitySlider.Value / 100), 255, 255, 255));
        string source = current.review_pending ? "题库 · AI 复核中" : current.Disagrees ? "题库与 AI 不同" : current.answers_match == true ? "题库与 AI 一致" : current.source;
        Status.Text = "答案来源 · " + source + (current.text_only ? "　页面选项不完整，请按答案文字核对。" :
            current.options_from_bank ? "　字母按题库顺序，请核对选项文字。" : "　拖动文字调整位置。");
        bool opening = !answerVisible || !popup.IsVisible;
        answerVisible = true;
        label.Visibility = Visibility.Visible;
        if (!popup.IsVisible) popup.Show();
        popup.UpdateLayout();
        output.Reposition();
        if (opening) visibility.Shown(Environment.TickCount64);
    }
}
class Selector : Forms.Form
{
    Drawing.Point start;
    public Drawing.Rectangle Selected;
    public Selector()
    {
        FormBorderStyle = Forms.FormBorderStyle.None; StartPosition = Forms.FormStartPosition.Manual;
        Bounds = Forms.SystemInformation.VirtualScreen; TopMost = true; Cursor = Forms.Cursors.Cross;
        BackColor = Drawing.Color.FromArgb(18, 45, 57); Opacity = .32; DoubleBuffered = true;
        KeyDown += (_, e) => { if (e.KeyCode == Forms.Keys.Escape) Close(); };
        MouseDown += (_, e) => { if (e.Button == Forms.MouseButtons.Right) Close(); else start = e.Location; };
        MouseMove += (_, e) => { if (e.Button == Forms.MouseButtons.Left) { Selected = Drawing.Rectangle.FromLTRB(Math.Min(start.X, e.X), Math.Min(start.Y, e.Y), Math.Max(start.X, e.X), Math.Max(start.Y, e.Y)); Invalidate(); } };
        Paint += (_, e) => { e.Graphics.FillRectangle(Drawing.Brushes.White, Selected); e.Graphics.DrawRectangle(Drawing.Pens.Aqua, Selected); };
        MouseUp += (_, e) => { if (Selected.Width >= 80 && Selected.Height >= 28 && (long)Selected.Width * Selected.Height <= 6000000) { Selected.Offset(Left, Top); DialogResult = Forms.DialogResult.OK; } Close(); };
    }
}

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;
using System.Security.Cryptography;
using System.Threading;
using ScreenApi = Desk.Capture;
namespace Desk;

public partial class MainWindow : Window
{
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    readonly TextBlock label = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 460, Padding = new Thickness(10), FontWeight = FontWeights.Medium };
    readonly Window popup = new() { Title = "练习答案", AllowsTransparency = true, WindowStyle = WindowStyle.None, Topmost = true, ShowActivated = false, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, SizeToContent = SizeToContent.WidthAndHeight, MaxHeight = 350, Background = Brushes.Transparent };
    readonly AnswerWindow output;
    Drawing.Bitmap? cleanFrame;
    readonly Lazy<LocalOcr> ocr = new(() => new LocalOcr());
    HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(195) };
    Result? current;
    Drawing.Rectangle area;
    ScreenApi.Bounds bounds;
    IntPtr target;
    string title = "", previous = "", sent = "", lastQuestion = "";
    bool ready, reading, active, finishing;
    readonly Revision revision = new();
    readonly AnswerVisibility visibility = new();
    CancellationTokenSource cancel = new();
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
                        ["吸收光能\r\n释放氧气"], "示例解析", "题库");
                    if (AnswerCopy.TryCopy(test, true, WriteAnswer) != AnswerCopy.Outcome.Copied ||
                        Clipboard.GetText(TextDataFormat.UnicodeText) != test.answers[0]) return 4;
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
        void Flush() => Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        void AssertNear(Drawing.Point actual, Drawing.Point expected)
        {
            if (Math.Abs(actual.X - expected.X) > 1 || Math.Abs(actual.Y - expected.Y) > 1)
                throw new InvalidOperationException($"Popup at {actual}, expected {expected}");
        }
        Show();
        Preview(this, new RoutedEventArgs());
        Flush();
        var display = Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle);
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
        using var baseline = new Drawing.Bitmap(100, 70, Drawing.Imaging.PixelFormat.Format32bppRgb);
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
        if (ScreenApi.SameExceptTint(baseline, screen))
            throw new InvalidOperationException("Contrasting content change was lost");
        // Send an image through the HTTP reader and the real WPF presentation
        // code, with a deterministic local handler on the Windows runner.
        Stop();
        Bank.ItemsSource = new[] { new BankItem(1, "测试") };
        Bank.SelectedIndex = 0;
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
        }
        finally { http = original; }
    }

    sealed class SmokeAnswerHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Content?.Headers.ContentLength is not > 0) throw new InvalidDataException("Missing Content-Length");
            using var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(token));
            if (!body.RootElement.GetProperty("progressive").GetBoolean() ||
                string.IsNullOrEmpty(body.RootElement.GetProperty("image").GetString()))
                throw new InvalidDataException("Expected image request");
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
        popup.Content = new ScrollViewer { Content = label, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 340 };
        output = new AnswerWindow(popup, label, () =>
            timer.IsEnabled && !area.IsEmpty ? Forms.Screen.FromRectangle(area) :
            Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle));
        popup.Closing += (_, e) => { if (!finishing) { e.Cancel = true; popup.Hide(); } };
        Closed += (_, _) => { finishing = true; Stop(); popup.Close(); http.Dispose(); };
        timer.Tick += Tick;
        Manual.TextChanged += (_, _) => Invalidate();
        ready = true;
        var file = Path.Combine(AppContext.BaseDirectory, "server.txt");
        if (File.Exists(file)) Address.Text = File.ReadAllText(file).Trim();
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
            http.Dispose(); http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = root, Timeout = TimeSpan.FromSeconds(195) };
            Status.Text = "连接服务器…";
            var d = await Request<JsonElement>(http, "api/login", new { name = Username.Text.Trim(), password = Password.Password });
            Password.Clear(); http.DefaultRequestHeaders.Authorization = new("Bearer", d.GetProperty("token").GetString());
            var banks = await Request<BankItem[]>(http, "api/banks");
            Bank.ItemsSource = banks; Bank.SelectedIndex = banks.Length > 0 ? 0 : -1;
            Session.Visibility = Exit.Visibility = Visibility.Visible; LoginPanel.Visibility = Visibility.Collapsed;
            Status.Text = banks.Length > 0 ? "选择练习网页，再框选题区。" : "暂无已启用的题库，请联系管理员。";
        }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally { Login.IsEnabled = true; }
    }
    async void SignOut(object sender, RoutedEventArgs e)
    {
        Stop(); target = IntPtr.Zero; Manual.Clear();
        var old = http; Session.Visibility = Exit.Visibility = Visibility.Collapsed; LoginPanel.Visibility = Visibility.Visible;
        Status.Text = "已退出。"; try { await old.PostAsync("api/logout", AnswerFeed.Json(new { })); } catch { } finally { old.Dispose(); }
    }
    void Demo(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(new Uri(http.BaseAddress!, "static/demo.html").ToString()) { UseShellExecute = true }); }
        catch (Exception ex) { Status.Text = ex.Message; }
    }
    void Invalidate()
    {
        revision.Next(); cancel.Cancel(); cancel.Dispose(); cancel = new();
        cleanFrame?.Dispose(); cleanFrame = null;
        previous = sent = lastQuestion = ""; current = null; popup.Hide();
    }
    void Stop() { timer.Stop(); active = false; Invalidate(); }
    void Changed(object sender, SelectionChangedEventArgs e) { if (!ready) return; Stop(); target = IntPtr.Zero; Status.Text = "设置已更改，请重新框选。"; }
    void Pause(object sender, RoutedEventArgs e) { Stop(); Status.Text = "已暂停。"; }
    void Retry(object sender, RoutedEventArgs e)
    {
        Stop(); if (target == IntPtr.Zero) { Status.Text = "请先框选题区。"; return; }
        timer.Start(); Status.Text = "请切回绑定的网页。"; WindowState = WindowState.Minimized;
    }
    async void SelectArea(object sender, RoutedEventArgs e)
    {
        Stop(); target = IntPtr.Zero;
        if (Bank.SelectedItem == null) { Status.Text = "请先选择题库"; return; }
        if (Mode.SelectedIndex == 2 && MessageBox.Show("AI 识图将把框选区发送至服务器及模型服务商。请确保没有个人信息，并确认当前练习允许使用 AI。", "图片传输", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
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
        timer.Start(); Status.Text = "正在监测题区";
    }
    void CenterAnswer(object sender, RoutedEventArgs e)
    {
        output.Center();
        if (!popup.IsVisible && !timer.IsEnabled) Preview(sender, e);
        Status.Text = "已恢复居中。按住答案文字或周围留白可拖动。";
    }
    void Fail(string message)
    {
        Stop();
        WindowState = WindowState.Normal;
        Status.Text = message;
        Activate();
    }
    bool BoundWindowActive() => target != IntPtr.Zero && ScreenApi.GetForegroundWindow() == target &&
        ScreenApi.Title(target) == title && ScreenApi.Position(target) == bounds;
    bool Focused() => BoundWindowActive() && ScreenApi.Clear(area, target, output.Handle);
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
                    if (popup.IsVisible && visibility.Protected(Environment.TickCount64)) return;
                    if (!popup.IsVisible && sent.Length > 0 && !visibility.RequestObsolete(true, Environment.TickCount64)) return;
                }
                if (active) { Invalidate(); active = false; }
                Status.Text = "暂停读取。请返回原网页，若标题或位置改变请重新框选。"; return;
            }
            active = true;
            using var bmp = ScreenApi.Grab(area);
            // The default centre can be inside the question. During change
            // detection only, ignore the pixels currently covered by our own
            // window. A changed frame must be recaptured with it hidden.
            bool showing = popup.IsVisible;
            if (showing && cleanFrame != null)
                ScreenApi.IgnoreOverlay(bmp, cleanFrame, area, output.Bounds);
            var png = ScreenApi.Png(bmp);
            var hash = Convert.ToHexString(SHA256.HashData(png));
            bool changed = hash != previous;
            // Compare to the original clean frame, not to consecutive tinted
            // frames. A gradual transition must not move the baseline.
            if (changed && cleanFrame != null && sent == previous && sent.Length > 0 &&
                ScreenApi.SameExceptTint(cleanFrame, bmp)) changed = false;
            if (showing && !visibility.ShouldRefresh(changed, Environment.TickCount64)) return;
            if (!showing && sent.Length > 0 && !visibility.RequestObsolete(changed, Environment.TickCount64))
                return;
            if (changed)
            {
                revision.Next(); cancel.Cancel(); cancel.Dispose(); cancel = new();
                previous = showing ? "" : hash;
                sent = ""; popup.Hide(); Status.Text = "等待题区稳定…"; return;
            }
            // With a tolerated tint, hash can differ even though this exact
            // page already has an outstanding request. Do not submit twice.
            if (showing || reading || previous == sent) return;
            cleanFrame?.Dispose();
            cleanFrame = (Drawing.Bitmap)bmp.Clone();
            sent = hash;
            visibility.BeginRequest();
            var seq = revision.Current; var mode = Mode.SelectedIndex; var selected = Kind.SelectedIndex;
            Question? q = null;
            if (mode != 2)
            {
                reading = true;
                try
                {
                    if (mode == 0)
                    {
                        try
                        {
                            var a = area; var h = target;
                            string text = await Task.Run(() => ScreenApi.VisibleText(h, a)).WaitAsync(TimeSpan.FromMilliseconds(1300));
                            if (!revision.Accept(seq)) return;
                            q = Question.Parse(text, selected);
                        }
                        catch (Exception) { q = null; }
                    }
                    if (q == null)
                    {
                        var clone = (Drawing.Bitmap)bmp.Clone();
                        var text = await Task.Run(() => { using (clone) return ocr.Value.Read(clone); });
                        if (!revision.Accept(seq)) return;
                        q = Question.ParseOcr(text, selected);
                    }
                }
                catch (Exception ex) { if (revision.Accept(seq)) Fail(ex.Message); return; }
                finally { reading = false; }
            }
            if(!revision.Accept(seq)) return;
            if(!Focused()) {sent=""; return;}
            var id = q == null ? hash : JsonSerializer.Serialize(q);
            if (id == lastQuestion && current is { review_pending: false }) { Present(); return; }
            lastQuestion = id; current = null;
            await Resolve(q, q == null ? Convert.ToBase64String(png) : null, seq, true);
        }
        catch (Exception ex) { Fail(ex.Message); }
    }
    async void Submit(object sender, RoutedEventArgs e)
    {
        Stop();
        try { var q = Question.Parse(Manual.Text, Kind.SelectedIndex); await Resolve(q, null, revision.Current, false); }
        catch (Exception ex) { Status.Text = ex.Message; }
    }
    async Task Resolve(Question? question, string? image, long seq, bool auto)
    {
        if (Bank.SelectedItem is not BankItem item) { Status.Text = "请先选择科目"; return; }
        Status.Text = image == null ? "查询中…" : "正在识别截图并查询答案…";
        var token = cancel.Token;
        bool displayed = false;
        var copy = AnswerCopy.Outcome.Skipped;
        try
        {
            await foreach (var r in AnswerFeed.Read(http, item.id, question, image, token))
            {
                if (!revision.Accept(seq)) return;
                if (auto && !await CanShow(seq, token)) return;
                if (!revision.Accept(seq)) return;
                current = r;
                Present();
                if (!revision.Accept(seq)) return;
                if (!displayed)
                    copy = AnswerCopy.TryCopy(r, AutoCopyShort.IsChecked == true, WriteAnswer);
                if (copy == AnswerCopy.Outcome.Copied)
                    Status.Text = r.Disagrees ? "两份答案不同，已复制题库中的简答题正文。" : "简答题答案已复制到剪贴板，可按 Ctrl+V 粘贴。";
                else if (copy == AnswerCopy.Outcome.Unavailable)
                    Status.Text = "剪贴板不可用，答案仍在悬浮窗中。可稍后重新查询。";
                displayed = true;
            }
        }
        catch (Exception ex)
        {
            if (!revision.Accept(seq)) return;
            if (displayed && ex is IOException or HttpRequestException or OperationCanceledException or JsonException)
            {
                if (current != null) current = current with { review_pending = false };
                Status.Text = "AI 复核中断，保留题库答案。";
                return;
            }
            Fail(ex is OperationCanceledException ? "连接超时" : ex.Message);
        }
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
        if (revision.Accept(seq) && !popup.IsVisible)
        {
            sent = "";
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
    void StyleChanged(object sender, RoutedEventArgs e) { if (ready && current != null && popup.IsVisible) Present(); }
    void Present()
    {
        if (current == null) return;
        label.Text = current.Render(View.SelectedIndex);
        label.FontSize = Size.Value;
        label.Foreground = Ink.SelectedIndex switch { 1 => Brushes.White, 2 => Brushes.RoyalBlue, _ => Brushes.Black };
        popup.Background = new SolidColorBrush(Color.FromArgb((byte)(255 * OpacitySlider.Value / 100), 255, 255, 255));
        string source = current.review_pending ? "题库 · AI 复核中" : current.Disagrees ? "题库与 AI 不同" : current.answers_match == true ? "题库与 AI 一致" : current.source;
        Status.Text = "答案来源 · " + source + (current.options_from_bank ? "　字母按题库顺序，请核对选项文字。" : "　拖动文字调整位置。");
        bool opening = !popup.IsVisible;
        if (opening) popup.Show();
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

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Desk;

public partial class HistoryWindow : Window
{
    static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff" };
    static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".txt", ".md", ".json", ".csv", ".log", ".xml", ".html", ".htm", ".cs", ".py", ".js", ".ts", ".yaml", ".yml" };
    const int MaxChars = 900_000;

    readonly AnswerHistory history;
    readonly Func<HistoryEntry, bool, CancellationToken, Task<string>> revise;
    readonly Func<IReadOnlyList<ChatMessage>, ChatStreamHandlers, CancellationToken, Task<ChatReply>> sendChat;
    CancellationTokenSource actions = new();
    CancellationTokenSource chatCancel = new();
    CancellationToken chatToken;
    bool chatting, closed;
    ScrollViewer? viewer;
    bool followLatest = true;

    internal HistoryWindow(AnswerHistory history, HistoryStore? store,
        Func<HistoryEntry, bool, CancellationToken, Task<string>> revise,
        Func<IReadOnlyList<ChatMessage>, ChatStreamHandlers, CancellationToken, Task<ChatReply>> chat)
    {
        this.history = history;
        this.revise = revise;
        this.sendChat = chat;
        InitializeComponent();
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        DataContext = history;
        if (store != null)
            StoreWarning.SetBinding(TextBlock.TextProperty, new Binding(nameof(HistoryStore.Warning)) { Source = store });
        history.Timeline.CollectionChanged += ItemsChanged;
        UpdateEmptyState();
        Loaded += (_, _) => { FollowLatest(); ChatInput.Focus(); };
        Closed += (_, _) =>
        {
            closed = true;
            history.Timeline.CollectionChanged -= ItemsChanged;
            // Cancel only. A disposed source makes CancellationToken members
            // throw ObjectDisposedException and crashes the app on exit.
            actions.Cancel();
            chatCancel.Cancel();
        };
    }

    void UpdateEmptyState()
    {
        bool empty = history.Timeline.Count == 0;
        EmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearButton.IsEnabled = !empty;
        if (empty) { followLatest = true; Latest.Visibility = Visibility.Collapsed; }
    }

    void ItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateEmptyState();

    void FollowLatest()
    {
        followLatest = true;
        Latest.Visibility = Visibility.Collapsed;
        viewer?.ScrollToEnd();
    }

    void JumpToLatest(object sender, RoutedEventArgs e) => FollowLatest();

    void Scrolled(object sender, ScrollChangedEventArgs e)
    {
        // Nested read-only text boxes have their own ScrollViewers.
        if (e.OriginalSource is not ScrollViewer { TemplatedParent: ListBox } scroll) return;
        viewer = scroll;
        // Virtualization can remeasure the extent during a scroll. Never
        // pull readers back to the bottom when they scroll to older answers.
        if (scroll.ScrollableHeight - scroll.VerticalOffset <= 12)
            followLatest = true;
        else if (e.VerticalChange < 0 && !chatting)
            followLatest = false;
        else if (followLatest && (e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0))
            scroll.ScrollToEnd();
        Latest.Visibility = !followLatest && scroll.ScrollableHeight > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void ScrollMessages(object sender, MouseWheelEventArgs e)
    {
        if (viewer == null) return;
        if (e.Delta > 0) followLatest = false;
        viewer.ScrollToVerticalOffset(viewer.VerticalOffset - e.Delta * 0.75);
        e.Handled = true;
    }

    void ClearHistory(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "要清空当前账号在这台电脑上的答题历史和聊天记录吗？共享题库不受影响。",
            "清空答题历史", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel)
            != MessageBoxResult.OK) return;
        actions.Cancel();
        actions = new();
        chatCancel.Cancel();
        chatCancel = new();
        chatToken = default;
        chatting = false;
        ChatInput.IsEnabled = SendChatButton.IsEnabled = true;
        ChatStatus.Text = "";
        history.Clear();
    }

    // ---------- chat ----------

    void ChatKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control)
        {
            // Images and files upload immediately; plain text stays in the box
            // for editing and a manual Enter/Send.
            if (ClipboardHasAttachment())
            {
                e.Handled = true;
                _ = PasteAndSendAsync();
            }
        }
        else if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            e.Handled = true;
            _ = SendTypedAsync();
        }
    }

    internal static bool ClipboardHasAttachment()
    {
        try
        {
            return Clipboard.ContainsFileDropList() || Clipboard.ContainsImage();
        }
        catch (Exception)
        {
            return false;
        }
    }

    async void SendChatClick(object sender, RoutedEventArgs e) => await SendTypedAsync();

    internal async Task SendTypedAsync()
    {
        if (chatting) { ChatStatus.Text = "请等待上一条回复。"; return; }
        string text = ChatInput.Text.Trim();
        if (text.Length == 0)
        {
            ChatStatus.Text = "请输入内容，或按 Ctrl+V 粘贴并发送。";
            return;
        }
        if (text.Length > MaxChars)
        {
            ChatStatus.Text = "单条消息过长，请精简或拆分为多条。";
            return;
        }
        ChatInput.Clear();
        await SendAsync(text, Array.Empty<string>());
    }

    // Ctrl+V with an image or file uploads and sends without confirmation.
    // Plain text is left to the text box's normal paste for manual sending.
    internal async Task PasteAndSendAsync()
    {
        if (chatting) { ChatStatus.Text = "请等待上一条回复。"; return; }
        string text = "";
        var images = new List<string>();
        var textParts = new List<string>();
        string problem = "";
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList();
                foreach (string? path in files)
                {
                    if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
                    string ext = Path.GetExtension(path);
                    if (ImageExtensions.Contains(ext))
                    {
                        if (images.Count >= 4) { problem = "每条消息最多发送 4 张图片。"; continue; }
                        var info = new FileInfo(path);
                        if (info.Length > 24 * 1024 * 1024) { problem = "图片文件过大：" + Path.GetFileName(path); continue; }
                        try
                        {
                            using var stream = File.OpenRead(path);
                            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                            images.Add(EncodeImage(frame));
                        }
                        catch (Exception) { problem = "无法读取图片：" + Path.GetFileName(path); }
                    }
                    else if (TextExtensions.Contains(ext))
                    {
                        var info = new FileInfo(path);
                        if (info.Length > 4 * 1024 * 1024) { problem = "文本文件过大：" + Path.GetFileName(path); continue; }
                        textParts.Add("【" + Path.GetFileName(path) + "】\n" + File.ReadAllText(path));
                    }
                    else
                    {
                        problem = "仅支持粘贴图片或文本文件：" + Path.GetFileName(path);
                    }
                }
            }
            if (textParts.Count == 0 && images.Count == 0 && Clipboard.ContainsImage() &&
                Clipboard.GetImage() is { } bitmap)
            {
                images.Add(EncodeImage(bitmap));
            }
            else if (textParts.Count > 0)
            {
                text = string.Join("\n\n", textParts);
            }
        }
        catch (Exception ex)
        {
            ChatStatus.Text = "读取剪贴板失败：" + ex.Message;
            return;
        }
        if (text.Length > MaxChars)
        {
            problem = "粘贴的内容超过 " + MaxChars + " 字，请精简后重试。";
            text = "";
        }
        if (text.Trim().Length == 0 && images.Count == 0)
        {
            ChatStatus.Text = problem.Length > 0 ? problem : "请使用 Ctrl+V 粘贴文字到输入框，或复制图片/文件后直接发送。";
            return;
        }
        await SendAsync(text.Trim(), images.ToArray());
    }

    static string EncodeImage(BitmapSource source)
    {
        const int MaxEdge = 1280;
        double scale = Math.Min(1.0, (double)MaxEdge / Math.Max(source.PixelWidth, source.PixelHeight));
        BitmapSource image = source;
        if (scale < 1)
            image = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        if (image.Format != PixelFormats.Bgr24)
            image = new FormatConvertedBitmap(image, PixelFormats.Bgr24, null, 0);
        var encoder = new JpegBitmapEncoder { QualityLevel = 85 };
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var buffer = new MemoryStream();
        encoder.Save(buffer);
        return "data:image/jpeg;base64," + Convert.ToBase64String(buffer.ToArray());
    }

    async Task SendAsync(string text, string[] images)
    {
        if (chatting) return;
        var token = chatCancel.Token;
        chatToken = token;
        chatting = true;
        ChatInput.IsEnabled = SendChatButton.IsEnabled = false;
        ChatStatus.Text = "AI 正在思考…";
        history.AddChat(true, text, images);
        var messages = history.ChatMessages();
        var assistant = history.BeginAssistantChat();
        try
        {
            var handlers = new ChatStreamHandlers(assistant.AppendReasoning, assistant.AppendContent);
            var reply = await sendChat(messages, handlers, token);
            if (token.IsCancellationRequested || closed) return;
            if (string.IsNullOrWhiteSpace(reply.Content) && string.IsNullOrWhiteSpace(reply.Reasoning))
                throw new InvalidOperationException("AI 没有返回有效回复");
            history.FinishChat(assistant, reply.Content, reply.Reasoning);
            ChatStatus.Text = reply.Truncated > 0
                ? $"已按 {reply.ContextLimit:N0} token 上限省略最早的 {reply.Truncated} 条上下文（当前约 {reply.ContextTokens:N0} token）"
                : "";
        }
        catch (OperationCanceledException)
        {
            if (!closed)
            {
                string notice = IsCanceled(token) ? "" : "AI 回复超时，请重试。";
                if (IsCanceled(token) && !assistant.ShowText && !assistant.HasReasoning)
                    history.RemoveChat(assistant);
                else
                    history.FailChat(assistant, notice);
                ChatStatus.Text = notice;
            }
        }
        catch (Exception ex)
        {
            if (!closed)
            {
                history.FailChat(assistant, "发送失败：" + ex.Message);
                ChatStatus.Text = "发送失败：" + ex.Message;
            }
        }
        finally
        {
            if (chatToken == token && !closed)
            {
                chatting = false;
                ChatInput.IsEnabled = SendChatButton.IsEnabled = true;
                ChatInput.Focus();
            }
        }
    }

    // CancellationToken members throw ObjectDisposedException once the
    // owning source is disposed; treat a disposed token as canceled.
    static bool IsCanceled(CancellationToken token)
    {
        try { return token.IsCancellationRequested; }
        catch (ObjectDisposedException) { return true; }
    }

    async void Shorten(object sender, RoutedEventArgs e) => await RunAction(sender, true);
    async void RefreshAnswer(object sender, RoutedEventArgs e) => await RunAction(sender, false);

    async Task RunAction(object sender, bool shorten)
    {
        if (sender is not Button { DataContext: HistoryEntry entry } ||
            !entry.IsShort || !entry.Ready || !history.Items.Contains(entry)) return;
        var token = actions.Token;
        entry.ActionState(true, shorten ? "正在缩写…" : "正在重新作答…");
        string notice = "";
        try
        {
            notice = await revise(entry, shorten, token);
        }
        catch (OperationCanceledException)
        {
            if (!IsCanceled(token)) notice = "AI 请求超时，请重试。";
        }
        catch (Exception ex) { notice = "未更新答案：" + ex.Message; }
        finally { entry.ActionState(false, notice); }
    }
}

public sealed class TimelineTemplateSelector : DataTemplateSelector
{
    public DataTemplate Turn { get; set; } = null!;
    public DataTemplate Chat { get; set; } = null!;
    public override DataTemplate SelectTemplate(object item, DependencyObject container) =>
        item is ChatEntry ? Chat : Turn;
}

// Convert a compressed image data URL into a frozen thumbnail for chat bubbles.
public sealed class DataUriImageConverter : IValueConverter
{
    static readonly Dictionary<string, BitmapImage> Cache = new();

    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string uri || !uri.StartsWith("data:image/", StringComparison.Ordinal)) return null;
        lock (Cache)
        {
            if (Cache.TryGetValue(uri, out var cached)) return cached;
            try
            {
                int comma = uri.IndexOf(',');
                if (comma < 0) return null;
                var bytes = System.Convert.FromBase64String(uri[(comma + 1)..]);
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = new MemoryStream(bytes);
                image.EndInit();
                image.Freeze();
                if (Cache.Count >= 120) Cache.Clear();
                Cache[uri] = image;
                return image;
            }
            catch { return null; }
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

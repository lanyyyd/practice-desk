using System;
using System.Collections.Specialized;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace Desk;

public partial class HistoryWindow : Window
{
    readonly AnswerHistory history;
    readonly Func<HistoryEntry, bool, CancellationToken, Task<string>> revise;
    CancellationTokenSource actions = new();
    ScrollViewer? viewer;
    bool followLatest = true;

    internal HistoryWindow(AnswerHistory history, HistoryStore? store,
        Func<HistoryEntry, bool, CancellationToken, Task<string>> revise)
    {
        this.history = history;
        this.revise = revise;
        InitializeComponent();
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        DataContext = history;
        if (store != null)
            StoreWarning.SetBinding(TextBlock.TextProperty, new Binding(nameof(HistoryStore.Warning)) { Source = store });
        history.Items.CollectionChanged += ItemsChanged;
        UpdateEmptyState();
        Loaded += (_, _) => FollowLatest();
        Closed += (_, _) =>
        {
            history.Items.CollectionChanged -= ItemsChanged;
            actions.Cancel();
            actions.Dispose();
        };
    }

    void UpdateEmptyState()
    {
        bool empty = history.Items.Count == 0;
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
        else if (e.VerticalChange < 0)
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
        if (MessageBox.Show(this, "要清空当前账号在这台电脑上的答题历史吗？共享题库不受影响。",
            "清空答题历史", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel)
            != MessageBoxResult.OK) return;
        actions.Cancel();
        actions.Dispose();
        actions = new();
        history.Clear();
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
            if (!token.IsCancellationRequested) notice = "AI 请求超时，请重试。";
        }
        catch (Exception ex) { notice = "未更新答案：" + ex.Message; }
        finally { entry.ActionState(false, notice); }
    }
}

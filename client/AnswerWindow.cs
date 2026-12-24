using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Desk;

internal sealed class AnswerWindow
{
    readonly Window window;
    readonly TextBlock text;
    readonly PopupPlacement placement = new();
    readonly Func<Forms.Screen> defaultScreen;
    bool pending;

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr handle, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    internal IntPtr Handle => window.IsVisible ? new WindowInteropHelper(window).Handle : IntPtr.Zero;
    internal bool Dragging => placement.Dragging;
    internal Drawing.Rectangle Bounds
    {
        get
        {
            var r = Capture.Position(Handle);
            return Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        }
    }

    public AnswerWindow(Window window, TextBlock text, Func<Forms.Screen> defaultScreen)
    {
        this.window = window;
        this.text = text;
        this.defaultScreen = defaultScreen;
        // Layered windows pass fully transparent pixels through to the page.
        // Give the entire padded text surface a hit target even at zero white fill.
        text.Background = new SolidColorBrush(Color.FromArgb(1, 255, 255, 255));
        text.Cursor = Cursors.SizeAll;
        text.MinWidth = 52;
        text.MinHeight = 40;
        // Handle preview events before ScrollViewer handles the press. The
        // scrollbar is a sibling of the text, so it keeps its normal behavior.
        text.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent,
            new MouseButtonEventHandler((_, e) =>
            {
                if (e.ButtonState == MouseButtonState.Pressed && BeginDrag(Forms.Cursor.Position))
                    e.Handled = true;
            }), handledEventsToo: true);
        text.PreviewMouseMove += (_, e) =>
        {
            if (!Dragging) return;
            if (e.LeftButton != MouseButtonState.Pressed) { EndDrag(); return; }
            DragTo(Forms.Cursor.Position);
            e.Handled = true;
        };
        text.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (!Dragging) return;
            DragTo(Forms.Cursor.Position);
            EndDrag();
            e.Handled = true;
        };
        text.LostMouseCapture += (_, _) => placement.EndDrag();
        window.IsVisibleChanged += (_, _) => { if (!window.IsVisible) EndDrag(); };
        window.SizeChanged += (_, _) => AfterLayout();
        window.DpiChanged += (_, _) => AfterLayout();
        window.ContentRendered += (_, _) => Reposition();
    }

    internal bool BeginDrag(Drawing.Point cursor)
    {
        if (!text.CaptureMouse()) return false;
        placement.BeginDrag(cursor, Bounds.Location);
        return true;
    }

    internal void DragTo(Drawing.Point cursor)
    {
        if (!Dragging) return;
        var screen = Forms.Screen.FromPoint(cursor);
        placement.DragTo(cursor, screen.WorkingArea, Bounds.Size);
        if (placement.Pin is Drawing.Point pin) Move(pin);
    }

    internal void EndDrag()
    {
        placement.EndDrag();
        if (text.IsMouseCaptured) text.ReleaseMouseCapture();
    }

    void Move(Drawing.Point p)
    {
        const uint keepSizeOrderFocus = 0x0001 | 0x0004 | 0x0010;
        if (p != Bounds.Location)
            SetWindowPos(Handle, IntPtr.Zero, p.X, p.Y, 0, 0, keepSizeOrderFocus);
    }

    void AfterLayout()
    {
        if (pending) return;
        pending = true;
        window.Dispatcher.InvokeAsync(() => { pending = false; Reposition(); }, DispatcherPriority.Loaded);
    }

    public void Reposition()
    {
        if (!window.IsVisible || Dragging || Handle == IntPtr.Zero) return;
        var screen = placement.Pin is Drawing.Point p ? Forms.Screen.FromPoint(p) : defaultScreen();
        Move(placement.Locate(screen.Bounds, screen.WorkingArea, Bounds.Size));
    }

    public void Center()
    {
        EndDrag();
        placement.Reset();
        Reposition();
    }
}

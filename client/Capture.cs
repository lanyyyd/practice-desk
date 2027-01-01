using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Linq;
using System.Windows.Automation;
using System.Collections.Generic;
using System.IO;
using System.Buffers;
using System.Security.Cryptography;
using System.Threading;
namespace Desk;

static class Capture
{
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder text, int n);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Bounds r);
    [StructLayout(LayoutKind.Sequential)] public record struct Bounds(int Left, int Top, int Right, int Bottom);
    public static Bounds Position(IntPtr h) { GetWindowRect(h, out var rect); return rect; }
    public static string Title(IntPtr h) { var b = new StringBuilder(768); GetWindowText(h, b, b.Capacity); return b.ToString(); }
    public static IntPtr At(int x, int y) => GetAncestor(WindowFromPoint(new Point(x, y)), 2);
    public static bool Clear(Rectangle r, IntPtr h, IntPtr overlay = default)
    {
        foreach (int x in new[] { r.Left + 1, r.Left + r.Width / 2, r.Right - 2 })
            foreach (int y in new[] { r.Top + 1, r.Top + r.Height / 2, r.Bottom - 2 })
            {
                IntPtr owner = At(x, y);
                if (owner != h && (overlay == IntPtr.Zero || owner != overlay)) return false;
            }
        return true;
    }
    public static void IgnoreOverlay(Bitmap frame, Bitmap clean, Rectangle area, Rectangle overlay)
    {
        var covered = Rectangle.Intersect(area, overlay);
        if (covered.Width <= 0 || covered.Height <= 0) return;
        covered.Offset(-area.X, -area.Y);
        using var graphics = Graphics.FromImage(frame);
        graphics.SetClip(covered);
        graphics.DrawImageUnscaled(clean, 0, 0);
    }

    public static bool SameExceptTint(Bitmap original, Bitmap frame)
    {
        if (original.Size != frame.Size) return false;
        var rect = new Rectangle(Point.Empty, frame.Size);
        int length = frame.Width * 4;
        var buffer = ArrayPool<byte>.Shared.Rent(length * 2);
        BitmapData? a = null, b = null;
        try
        {
            a = original.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            b = frame.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            for (int y = 0; y < frame.Height; y++)
            {
                Marshal.Copy(a.Scan0 + y * a.Stride, buffer, 0, length);
                Marshal.Copy(b.Scan0 + y * b.Stride, buffer, length, length);
                if (!AnswerVisibility.SameExceptTint(buffer.AsSpan(0, length), buffer.AsSpan(length, length)))
                    return false;
            }
            return true;
        }
        finally
        {
            if (b != null) frame.UnlockBits(b);
            if (a != null) original.UnlockBits(a);
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    public static Bitmap Grab(Rectangle r)
    {
        Bitmap b = new(r.Width, r.Height, PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(b);
        g.CopyFromScreen(r.Location, Point.Empty, r.Size);
        return b;
    }
    // Change detection runs many times per second. Hash the pixel buffer
    // directly and encode PNG only when actually sending an image.
    public static string FrameKey(Bitmap frame)
    {
        var rect = new Rectangle(Point.Empty, frame.Size);
        int width = frame.Width * 4, length = width * frame.Height;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
        BitmapData? data = null;
        try
        {
            data = frame.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            if (data.Stride == width) Marshal.Copy(data.Scan0, buffer, 0, length);
            else for (int y = 0; y < frame.Height; y++)
                Marshal.Copy(data.Scan0 + y * data.Stride, buffer, y * width, width);
            return Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, length)));
        }
        finally
        {
            if (data != null) frame.UnlockBits(data);
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
    public static byte[] Png(Bitmap b)
    {
        using var m = new MemoryStream(); b.Save(m, ImageFormat.Png); return m.ToArray();
    }
    public static string VisibleText(IntPtr h, Rectangle area)
    {
        var root = AutomationElement.FromHandle(h);
        var doc = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
        if (doc == null) return "";
        var found = new List<(double y, double x, string s)>();
        foreach (AutomationElement el in doc.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text)))
        {
            var r = el.Current.BoundingRectangle;
            if (r.IsEmpty || r.Width <= 0 || r.Height <= 0 || !area.Contains((int)(r.Left + r.Width / 2), (int)(r.Top + r.Height / 2))) continue;
            var s = el.Current.Name.Trim();
            if (s.Length > 0) found.Add((r.Top, r.Left, s));
        }
        return string.Join("\n", found.OrderBy(v => v.y).ThenBy(v => v.x).Select(v => v.s));
    }
}

sealed class LocalOcr : IDisposable
{
    readonly OcrEngine engine = new(AppContext.BaseDirectory);
    public void Dispose() => engine.Dispose();

    public string Read(Bitmap image) => Read(image, out _);

    public string Read(Bitmap image, out bool missing, CancellationToken token = default)
    {
        var pixels = new byte[image.Width * image.Height * 4];
        var data = image.LockBits(new Rectangle(0, 0, image.Width, image.Height),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            for (int y = 0; y < image.Height; y++)
                Marshal.Copy(data.Scan0 + data.Stride * y, pixels, y * image.Width * 4, image.Width * 4);
        }
        finally { image.UnlockBits(data); }
        return engine.Read(pixels, image.Width, image.Height, out missing, token);
    }
}

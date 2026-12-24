using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Linq;
using System.Windows.Automation;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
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

    public static Bitmap Grab(Rectangle r)
    {
        Bitmap b = new(r.Width, r.Height, PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(b);
        g.CopyFromScreen(r.Location, Point.Empty, r.Size);
        return b;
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

// Single-column printed text. Locate rows against a light background, then greedy CTC decode.
sealed class LocalOcr : IDisposable
{
    readonly InferenceSession net;
    readonly string[] alphabet;
    public LocalOcr()
    {
        using var settings = new SessionOptions { IntraOpNumThreads = 2, InterOpNumThreads = 1 };
        net = new InferenceSession(Path.Combine(AppContext.BaseDirectory, "ocr.onnx"), settings);
        alphabet = new[] { "" }.Concat(net.ModelMetadata.CustomMetadataMap["character"].Split('\n')).Append(" ").ToArray();
        if (alphabet.Length != net.OutputMetadata.First().Value.Dimensions.Last()) throw new InvalidDataException("OCR 字符表异常");
    }
    public void Dispose() => net.Dispose();
    public string Read(Bitmap image)
    {
        var lines = new List<string>();
        var data = image.LockBits(new Rectangle(0, 0, image.Width, image.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        byte[] pixels = new byte[data.Stride * image.Height];
        Marshal.Copy(data.Scan0, pixels, 0, pixels.Length); image.UnlockBits(data);
        int start = -1, end = 0, left = image.Width, right = 0;
        for (int y = 0; y < image.Height + 4; y++)
        {
            int a = image.Width, b = -1, n = 0;
            if (y < image.Height) for (int x = 0; x < image.Width; x++)
            {
                int i = y * data.Stride + x * 4;
                if (pixels[i] + pixels[i + 1] + pixels[i + 2] < 540) { a = Math.Min(a, x); b = x; n++; }
            }
            if (n >= 2) { if (start < 0) start = y; end = y; left = Math.Min(left, a); right = Math.Max(right, b); }
            if (start >= 0 && y - end >= 4)
            {
                int height = end - start + 1;
                if (height >= 7 && right - left > 6 && height < 120)
                {
                    int pad = Math.Max(1, height / 8);
                    var box = Rectangle.FromLTRB(Math.Max(0, left - pad), Math.Max(0, start - pad), Math.Min(image.Width, right + 1 + pad), Math.Min(image.Height, end + 1 + pad));
                    var line = Recognize(image, box);
                    if (line.Length > 0) lines.Add(line);
                }
                start = -1; left = image.Width; right = 0;
            }
        }
        return string.Join("\n", lines);
    }
    string Recognize(Bitmap image, Rectangle box)
    {
        int w = Math.Clamp((int)Math.Ceiling(48.0 * box.Width / box.Height), 12, 2400);
        using Bitmap scaled = new(w, 48);
        using (var g = Graphics.FromImage(scaled))
        {
            g.Clear(Color.White);
            g.DrawImage(image, new Rectangle(0, 0, w, 48), box, GraphicsUnit.Pixel);
        }
        var tensor = new DenseTensor<float>(new[] { 1, 3, 48, Math.Max(w, 320) });
        for (int y = 0; y < 48; y++) for (int x = 0; x < w; x++)
        {
            var p = scaled.GetPixel(x, y);
            tensor[0, 0, y, x] = p.B / 127.5f - 1; tensor[0, 1, y, x] = p.G / 127.5f - 1; tensor[0, 2, y, x] = p.R / 127.5f - 1;
        }
        using var results = net.Run(new[] { NamedOnnxValue.CreateFromTensor(net.InputMetadata.First().Key, tensor) });
        var probs = results.First().AsTensor<float>(); var output = new StringBuilder();
        int prev = 0; double confidence = 0; int count = 0;
        for (int t = 0; t < probs.Dimensions[1]; t++)
        {
            float max = -1; int idx = 0;
            for (int i = 0; i < alphabet.Length; i++) { float p = probs[0, t, i]; if (p > max) { max = p; idx = i; } }
            if (idx > 0 && idx != prev) { output.Append(alphabet[idx]); confidence += max; count++; }
            prev = idx;
        }
        if (count > 0 && confidence / count < 0.70) throw new FormatException("OCR 可信度较低，请缩小范围或改用 AI 识图");
        return output.ToString().Trim();
    }
}

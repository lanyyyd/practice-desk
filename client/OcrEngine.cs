using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Desk;

// Horizontal, single-column screen text. All image coordinates are physical pixels.
internal sealed class OcrEngine : IDisposable
{
    readonly InferenceSession detector, reader;
    readonly string[] alphabet;
    static readonly float[] Mean = [0.485f, 0.456f, 0.406f], Std = [0.229f, 0.224f, 0.225f];
    public OcrEngine(string folder)
    {
        using var settings = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        reader = new InferenceSession(Path.Combine(folder, "ocr.onnx"), settings);
        alphabet = new[] { "" }.Concat(reader.ModelMetadata.CustomMetadataMap["character"].Split('\n')).Append(" ").ToArray();
        if (alphabet.Length != reader.OutputMetadata.First().Value.Dimensions.Last())
            throw new InvalidDataException("OCR 字符表异常");
        detector = new InferenceSession(Path.Combine(folder, "det.onnx"), settings);
    }

    public void Dispose() { reader.Dispose(); detector.Dispose(); }

    // Bilinear resize from packed BGRX, then per-channel model normalization.
    static DenseTensor<float> Prepare(byte[] pixels, int stride, Rectangle crop, int w, int h, bool detect)
    {
        int width = detect ? w : Math.Max(w, 160);
        var data = new float[3 * width * h];
        for (int y = 0; y < h; y++)
        {
            float sy = Math.Clamp((y + .5f) * crop.Height / h - .5f, 0, crop.Height - 1);
            int y0 = (int)sy, y1 = Math.Min(y0 + 1, crop.Height - 1);
            float dy = sy - y0;
            for (int x = 0; x < w; x++)
            {
                float sx = Math.Clamp((x + .5f) * crop.Width / w - .5f, 0, crop.Width - 1);
                int x0 = (int)sx, x1 = Math.Min(x0 + 1, crop.Width - 1);
                float dx = sx - x0;
                int a = (crop.Top + y0) * stride + (crop.Left + x0) * 4;
                int b = a + (x1 - x0) * 4, delta = (y1 - y0) * stride;
                for (int i = 0; i < 3; i++, a++, b++)
                {
                    float top = pixels[a] * (1 - dx) + pixels[b] * dx;
                    float bottom = pixels[a + delta] * (1 - dx) + pixels[b + delta] * dx;
                    float v = (top * (1 - dy) + bottom * dy) / 255f;
                    data[(i * h + y) * width + x] = detect ? (v - Mean[i]) / Std[i] : 2 * v - 1;
                }
            }
        }
        return new DenseTensor<float>(data, [1, 3, h, width]);
    }

    static IDisposableReadOnlyCollection<DisposableNamedOnnxValue> Run(InferenceSession net, DenseTensor<float> input)
        => net.Run(new[] { NamedOnnxValue.CreateFromTensor(net.InputMetadata.First().Key, input) });

    // Connected regions in the DB probability map. Merge separated option labels,
    // punctuation and text fragments at the same vertical position before decoding.
    static List<Rectangle> Rows(float[] map, int w, int h)
    {
        var rows = new List<Rectangle>();
        var queue = new int[map.Length];
        for (int p = 0; p < map.Length; p++)
        {
            if (map[p] < .30f) continue;
            int left = w, right = 0, top = h, bottom = 0, n = 0;
            float score = 0;
            void Visit(int j)
            {
                if (map[j] < .30f) return;
                queue[n++] = j;
                score += map[j];
                map[j] = 0;
            }
            Visit(p);
            for (int i = 0; i < n; i++)
            {
                int k = queue[i], x = k % w, y = k / w;
                left = Math.Min(left, x); right = Math.Max(right, x);
                top = Math.Min(top, y); bottom = Math.Max(bottom, y);
                if (x > 0) Visit(k - 1);
                if (x + 1 < w) Visit(k + 1);
                if (y > 0) Visit(k - w);
                if (y + 1 < h) Visit(k + w);
            }
            if (n < 10 || bottom - top < 2 || right - left < 2 || score < n * .50f) continue;
            var box = Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
            int match = rows.FindIndex(r => (Math.Min(r.Bottom, box.Bottom) - Math.Max(r.Top, box.Top)) * 2
                                             >= Math.Min(r.Height, box.Height));
            if (match < 0) rows.Add(box);
            else rows[match] = Rectangle.Union(rows[match], box);
        }
        // A detached full stop sits near the baseline, outside the main mask.
        foreach (var dot in rows.ToArray())
        {
            int hit = rows.FindIndex(r => dot.Height * 2 <= r.Height &&
                dot.Width <= r.Height && dot.Left >= r.Right &&
                dot.Left - r.Right < 7 * r.Height &&
                dot.Top >= r.Top && dot.Top <= r.Bottom + r.Height / 3);
            if (hit < 0) continue;
            rows[hit] = Rectangle.FromLTRB(rows[hit].Left, rows[hit].Top, dot.Right, rows[hit].Bottom);
            rows.Remove(dot);
        }
        return rows.OrderBy(r => r.Top).ToList();
    }

    public string Read(byte[] pixels, int width, int height) => Read(pixels, width, height, out _);

    public string Read(byte[] pixels, int width, int height, out bool missing, CancellationToken token = default)
    {
        missing = false;
        token.ThrowIfCancellationRequested();
        // Upscale small UI fonts, cap large captures to bound temporary buffers.
        double scale = Math.Min(1.25, 928.0 / Math.Max(width, height));
        int Align(int n) => 32 * Math.Max(1, (int)Math.Round(n * scale / 32));
        int w = Align(width), h = Align(height);
        var input = Prepare(pixels, width * 4, new Rectangle(0, 0, width, height), w, h, true);
        using var result = Run(detector, input);
        var boxes = Rows(result.First().AsTensor<float>().ToArray(), w, h);
        if (boxes.Count is 0 or > 80) throw new FormatException("请只框选一道完整题目，或改用 AI 识图");
        var lines = new string[boxes.Count];
        // The first line determines blank padding. ONNX Run is thread-safe;
        // decode the remaining rows on a bounded number of workers, retaining
        // the detector's exact reading order regardless of completion order.
        void ReadRow(int i)
        {
            token.ThrowIfCancellationRequested();
            var b = boxes[i];
            int lo = i == 0 ? 0 : (boxes[i - 1].Bottom + b.Top) / 2;
            int hi = i + 1 == boxes.Count ? h : (b.Bottom + boxes[i + 1].Top) / 2;
            // Expand the shrunken text mask but never borrow from the next row.
            int pad = Math.Max(2, (int)Math.Round(b.Height * .68));
            int x1 = Math.Max(0, b.Left - 2 * pad) * width / w;
            int x2 = Math.Min(w, b.Right + (i > 0 && lines[0]?.Contains("填空") == true ? 11 : 2) * pad) * width / w;
            int y1 = Math.Max(lo, b.Top - pad) * height / h;
            int y2 = Math.Min(hi, b.Bottom + pad) * height / h;
            // Trim extended blank crops back to their last ink stroke.
            while (x2 > b.Right * width / w + 2 * pad * width / w)
            {
                bool ink = false;
                for (int y = y1; y < y2; y++)
                {
                    int k = (y * width + x2 - 1) * 4;
                    if (pixels[k] + pixels[k+1] + pixels[k+2] < 640) { ink = true; break; }
                }
                if (ink) { x2 = Math.Min(width, x2 + pad * width / w); break; }
                x2--;
            }
            var box = Rectangle.FromLTRB(x1, y1, x2, y2);
            if (box.Height < 4 || box.Width < 3) return;
            int size = Math.Max(12, (int)Math.Ceiling(48.0 * box.Width / box.Height));
            if (size > 2400) return;
            var best = Recognize(Prepare(pixels, width * 4, box, size, 48, false));
            // Low-confidence crops are sensitive to glyph size. Compare a
            // second aspect ratio without guessing words from a dictionary.
            if (best.score < .93)
            {
                var other = Recognize(Prepare(pixels, width * 4, box, Math.Min(2400, size * 11 / 10), 48, false));
                if (other.score > best.score && other.text.Length >= best.text.Length * .85)
                    best = other;
            }
            else if (best.minimum < .80 && best.text.Length >= 5)
            {
                // A single doubtful glyph can hide behind a high line average.
                // Change the reading only when two narrower crops agree.
                var other = Recognize(Prepare(pixels, width * 4, box, size * 8 / 10, 48, false));
                if (other.text != best.text && other.text.Length >= best.text.Length - 1 &&
                    other.minimum > .90 && other.score > best.score + .02)
                {
                    var check = Recognize(Prepare(pixels, width * 4, box, size * 7 / 10, 48, false));
                    if (check.text == other.text && check.score > best.score)
                        best = other;
                }
            }
            if (best.score < .75 || best.text.Length == 0)
            {
                // One tiny UI label should not invalidate a readable question.
                // Only allow a read-only lookup when any line is unreliable.
                return;
            }
            lines[i] = best.text;
        }
        ReadRow(0);
        if (boxes.Count > 1)
            Parallel.For(1, boxes.Count, new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Min(3, Environment.ProcessorCount),
                CancellationToken = token
            }, ReadRow);
        missing = lines.Any(string.IsNullOrEmpty);
        if (lines.All(string.IsNullOrEmpty)) throw new FormatException("未识别到有效文字");
        return string.Join("\n", lines);
    }

    (string text, double score, double minimum) Recognize(DenseTensor<float> input)
    {
        using var result = Run(reader, input);
        var probs = result.First().AsTensor<float>();
        var values = ((DenseTensor<float>)probs).Buffer.Span;
        var output = new StringBuilder();
        int prev = 0, count = 0;
        double confidence = 0, minimum = 1;
        for (int t = 0; t < probs.Dimensions[1]; t++)
        {
            var row = values.Slice(t * alphabet.Length, alphabet.Length);
            int best = 0;
            for (int i = 1; i < row.Length; i++) if (row[i] > row[best]) best = i;
            if (best > 0 && best != prev)
            {
                output.Append(alphabet[best]); confidence += row[best]; count++;
                minimum = Math.Min(minimum, row[best]);
            }
            prev = best;
        }
        return (output.ToString().Trim(), confidence / Math.Max(1, count), minimum);
    }
}

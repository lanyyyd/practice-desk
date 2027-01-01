using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using Desk;

// The companion Python fixture owns the temporary server and test credential.
// This probe cannot be pointed at a real deployment.
static class Latency
{
    public static async Task Run(string folder, OcrEngine engine)
    {
        int port = int.Parse(Environment.GetEnvironmentVariable("PROBE_PORT")!);
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            Environment.GetEnvironmentVariable("PROBE_TOKEN"));
        using var setup = await client.GetAsync("api/banks");
        setup.EnsureSuccessStatusCode();
        using var cases = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "cases.json")));
        foreach (var c in cases.RootElement.EnumerateArray())
        {
            string file = c.GetProperty("file").GetString()!;
            int w = c.GetProperty("w").GetInt32(), h = c.GetProperty("h").GetInt32();
            var pixels = File.ReadAllBytes(Path.Combine(folder, file + ".raw"));
            var png = File.ReadAllBytes(Path.Combine(folder, file + ".png"));
            foreach (var path in new[] { "ocr", "vision" })
            {
                var watch = Stopwatch.StartNew();
                Question? q = null;
                if (path == "ocr")
                {
                    string text = engine.Read(pixels, w, h, out bool missing);
                    q = Question.ParseOcr(text, 0, missing);
                }
                string? image = q == null ? Convert.ToBase64String(png) : null;
                long input = watch.ElapsedMilliseconds, first = -1;
                Result? last = null;
                Task<Question?> Probe(CancellationToken token) => Task.Run<Question?>(() =>
                {
                    var text = engine.Read(pixels, w, h, out bool missing, token);
                    return Question.ParseOcr(text, 0, missing);
                });
                await foreach (var result in AnswerFeed.Read(client, 0, q, image, default, "probe", "minimal",
                    capture: true, localHint: Probe))
                {
                    if (!result.Render(1).Contains("用户界面") || result.source != "题库")
                        throw new Exception($"Unexpected result for {file} {path}");
                    if (first < 0) first = watch.ElapsedMilliseconds;
                    last = result;
                }
                if (last?.AiAnswers is not ["用户界面"] || last.matched_bank?.id != 2)
                    throw new Exception($"Missing review or incorrect bank for {file} {path}");
                Console.WriteLine(JsonSerializer.Serialize(new { file, path, input, first, final = watch.ElapsedMilliseconds }));
            }
        }
    }
}

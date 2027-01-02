#nullable enable
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Desk;

internal static class OcrFallbackChecks
{
    static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    // Exercise the real HTTP serialization and response stream without sending
    // pixels outside the process. No clipboard access is needed in CI.
    public static async Task Run()
    {
        foreach (string path in new[] { "text", "image", "empty", "twice", "old", "manual", "offline", "expired", "cancel" })
        {
            using var cancel = new CancellationTokenSource();
            var handler = new Handler(path, cancel);
            using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
            var history = new AnswerHistory();
            Question? submitted = path == "empty" ? null : Question.ParseOcr("简述素材归档的步骤。", 0);
            var entry = history.Begin(new BankItem(3, "演示"), submitted, "fast", "minimal");
            int encodes = 0, writes = 0, answers = 0;
            bool succeeded = path is "text" or "image" or "empty";
            try
            {
                await foreach (var reply in AnswerFeed.Read(client, 3, submitted, null, cancel.Token,
                    "fast", "minimal", capture: path != "manual",
                    ocrImage: () => { encodes++; entry.UseImageTranscription(); return "b3JpZ2luYWwtY3JvcA=="; }))
                {
                    answers++;
                    history.Receive(entry, reply);
                    AnswerCopy.TryCopy(reply, true, text =>
                    {
                        Require(text == "独立答案", "Bank text copied in place of AI text");
                        writes++;
                    });
                }
                Require(succeeded, path + ": missing failure");
            }
            catch (ApiException error) when (!succeeded && path != "cancel")
            {
                int expected = path == "offline" ? 502 : path == "expired" ? 401 : 422;
                Require(error.Status == expected, path + ": unexpected status");
            }
            catch (OperationCanceledException) when (path == "cancel") { }
            finally { history.Finish(entry); }

            bool retried = path is "image" or "empty" or "twice";
            Require(encodes == (retried ? 1 : 0), path + ": unexpected image encoding");
            Require(handler.Count == (retried ? 2 : 1), path + ": unexpected HTTP retry");
            Require(answers == (succeeded ? retried ? 2 : 1 : 0), path + ": unexpected answer count");
            Require(writes == (succeeded ? 1 : 0), path + ": wrong clipboard write count");
            Require(history.Snapshot().Length == (succeeded ? 1 : 0), path + ": wrong history length");
            if (retried && succeeded)
                Require(entry.SentText == "简述素材归档的完整步骤。", "Stale OCR fragment in history");
            Require(!JsonSerializer.Serialize(history.Snapshot()).Contains("b3JpZ2luYWwtY3JvcA"), "Screenshot in history");
        }
        Console.WriteLine("OCR text/image routing, one retry, cancellation, history and clipboard OK");
    }

    sealed class Handler(string path, CancellationTokenSource cancel) : HttpMessageHandler
    {
        public int Count { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var body = doc.RootElement;
            ++Count;
            Require(request.RequestUri!.AbsolutePath == "/api/resolve" && Count <= 2, "Unexpected endpoint or retry loop");
            Require(body.GetProperty("model").GetString() == "fast" && body.GetProperty("bank").GetInt32() == 3 &&
                body.GetProperty("effort").GetString() == "minimal" && body.GetProperty("progressive").GetBoolean(),
                "Request preferences changed");
            Require(body.TryGetProperty("ocr_fallback", out var flag) && flag.GetBoolean() || path == "manual", "Missing capability");
            var q = body.GetProperty("question");
            var img = body.GetProperty("image");
            Require(Count == 1 ? img.ValueKind == JsonValueKind.Null : img.GetString() == "b3JpZ2luYWwtY3JvcA==",
                "Sent screenshot before server request, or changed the crop");
            Require(Count == 1 && path != "empty" ? q.GetProperty("type").GetString() == "stem" : q.ValueKind == JsonValueKind.Null,
                "Invalid text / screenshot pair");
            var question = new Question("short", "简述素材归档的步骤。", []);
            if (path == "text")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = AnswerFeed.Json(new Result(question, ["独立答案"], "", "AI"))
                };
            if (Count == 2 && path != "twice")
            {
                var first = new Result(question with { stem = "简述素材归档的完整步骤。" },
                    ["题库答案"], "", "题库", review_pending: true);
                var final = first with { review_pending = false, ai_answers = ["独立答案"], answers_match = false };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(first) + "\n" + JsonSerializer.Serialize(final) + "\n",
                        Encoding.UTF8, "application/x-ndjson")
                };
            }
            var status = path == "offline" ? HttpStatusCode.BadGateway :
                path == "expired" ? HttpStatusCode.Unauthorized : HttpStatusCode.UnprocessableEntity;
            var failure = new HttpResponseMessage(status) { Content = AnswerFeed.Json(new { detail = "无法识别" }) };
            if (path != "old") failure.Headers.Add("X-PracticeDesk-Retry", "vision");
            if (path == "cancel") cancel.Cancel();
            return failure;
        }
    }
}

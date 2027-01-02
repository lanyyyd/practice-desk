#nullable enable
using System.Threading.Tasks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Desk;

public sealed class ApiException : Exception
{
    public int Status { get; }
    public ApiException(string message, int status) : base(message) { Status = status; }
}

public sealed record ChatMessage(string Role, string Text, string[] Images);
public sealed record ChatReply(string Content, string Reasoning, int Truncated, int ContextTokens, int ContextLimit, int MaxOutput);
public sealed record ChatStreamHandlers(Action<string> OnReasoning, Action<string> OnContent);

internal static class AnswerFeed
{
    // The API enforces a Content-Length limit, including on direct localhost connections.
    public static StringContent Json(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    // Serializes the request directly to the network stream and reports when the
    // body has been handed off, so the overlay can switch from upload to waiting.
    sealed class JsonRequestContent : HttpContent
    {
        readonly byte[] data;
        readonly Action? uploaded;
        int notified;

        public JsonRequestContent(object body, Action? uploaded)
        {
            data = JsonSerializer.SerializeToUtf8Bytes(body);
            this.uploaded = uploaded;
            Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            Headers.ContentLength = data.Length;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(
            Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            if (Interlocked.Exchange(ref notified, 1) == 0)
            {
                try { uploaded?.Invoke(); } catch { }
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = data.Length;
            return true;
        }
    }

    public static async Task CheckResponse(HttpResponseMessage response, CancellationToken token)
    {
        if (response.IsSuccessStatusCode) return;
        var text = await response.Content.ReadAsStringAsync(token);
        if (text.TrimStart().StartsWith("{"))
        {
            using var json = JsonDocument.Parse(text);
            if (json.RootElement.TryGetProperty("detail", out var detail))
                throw new ApiException(detail.ToString(), (int)response.StatusCode);
        }
        throw new HttpRequestException("服务器返回 " + (int)response.StatusCode);
    }

    // Only the main request may supply an answer. Send at most one set of
    // local clues to let the server prepare a review while vision is running.
    static async Task SendHint(HttpClient http, string id, Func<CancellationToken, Task<Question?>> probe, CancellationToken token)
    {
        try
        {
            var question = await probe(token).ConfigureAwait(false);
            if (question == null || token.IsCancellationRequested) return;
            using var body = Json(new { vision_id = id, question });
            using var response = await http.PostAsync("api/vision-hint", body, token).ConfigureAwait(false);
        }
        catch (Exception) { /* Optional. Vision continues even without local OCR or server support. */ }
    }

    public static async IAsyncEnumerable<Result> Read(HttpClient http, int bank, Question? question,
        string? image, [EnumeratorCancellation] CancellationToken token,
        string? model = null, string? effort = null, Action? uploaded = null, bool capture = false,
        Func<CancellationToken, Task<Question?>>? localHint = null, Func<string>? ocrImage = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(http.Timeout);
        var ct = deadline.Token;
        var body = new Dictionary<string, object?>
        {
            ["bank"] = bank,
            ["question"] = question,
            ["image"] = image,
            ["progressive"] = true,
            ["capture"] = capture,
        };
        if (!string.IsNullOrWhiteSpace(model)) body["model"] = model;
        if (!string.IsNullOrWhiteSpace(effort)) body["effort"] = effort;
        // Keep the captured pixels on this machine until the server explicitly
        // requests them. Empty OCR also checks the current server setting first.
        bool fallback = capture && image == null && ocrImage != null;
        if (fallback) body["ocr_fallback"] = true;
        var id = image != null && localHint != null ? Guid.NewGuid().ToString("N") : null;
        if (id != null) body["vision_id"] = id;
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/resolve")
        {
            Content = new JsonRequestContent(body, uploaded)
        };
        using var probe = id == null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct);
        var upload = http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (id != null) _ = SendHint(http, id, localHint!, probe!.Token);
        HttpResponseMessage received;
        try { received = await upload; }
        finally { probe?.Cancel(); }
        if (fallback && received.StatusCode == HttpStatusCode.UnprocessableEntity &&
            received.Headers.TryGetValues("X-PracticeDesk-Retry", out var action) &&
            action.SequenceEqual(new[] { "vision" }))
        {
            received.Dispose();
            ct.ThrowIfCancellationRequested();
            body["question"] = null;
            body["image"] = ocrImage!();
            ct.ThrowIfCancellationRequested();
            // One retry, one deadline and one history entry. Never re-upload
            // after a transport/provider error or a partial answer stream.
            using var retry = new HttpRequestMessage(HttpMethod.Post, "api/resolve")
            {
                Content = new JsonRequestContent(body, uploaded)
            };
            received = await http.SendAsync(retry, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        using var response = received;
        await CheckResponse(response, ct);
        if (response.Content.Headers.ContentType?.MediaType != "application/x-ndjson")
        {
            yield return Decode(await response.Content.ReadAsStringAsync(ct));
            yield break;
        }
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        while (await reader.ReadLineAsync(ct) is string line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var answer = Decode(line);
            yield return answer;
            if (!answer.review_pending) yield break;
        }
        throw new EndOfStreamException("服务器未返回完整结果");
    }

    public static async Task<Result> Revise(HttpClient http, int bank, Question question,
        string? shortenText, string? model, string? effort, CancellationToken token)
    {
        if (question.type != "short" || (shortenText != null && string.IsNullOrWhiteSpace(shortenText)))
            throw new ArgumentException("请选择有效的简答题答案");
        var body = new Dictionary<string, object?>
        {
            ["bank"] = bank,
            ["question"] = question,
            ["action"] = shortenText == null ? "refresh" : "shorten",
            ["model"] = model,
            ["effort"] = effort,
        };
        if (shortenText != null) body["answer"] = shortenText;
        using var content = Json(body);
        using var response = await http.PostAsync("api/short-answer", content, token);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new InvalidOperationException("请先更新练习桌服务端以使用缩写和重新作答。");
        await CheckResponse(response, token);
        var result = Decode(await response.Content.ReadAsStringAsync(token));
        if (result.source != "AI" || result.question.type != "short" ||
            result.AiAnswers is not [var answer] || string.IsNullOrWhiteSpace(answer))
            throw new InvalidDataException("AI 没有返回有效的简答题答案");
        return result;
    }

    public static async Task<ChatReply> Chat(HttpClient http, IReadOnlyList<ChatMessage> messages,
        string? model, string? effort, CancellationToken token,
        Action<string>? onReasoning = null, Action<string>? onContent = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(20));
        var ct = deadline.Token;
        var body = new Dictionary<string, object?>
        {
            ["messages"] = messages.Select(m => new Dictionary<string, object?>
            {
                ["role"] = m.Role,
                ["text"] = m.Text,
                ["images"] = m.Images,
            }).ToArray(),
            ["stream"] = true,
        };
        if (!string.IsNullOrWhiteSpace(model)) body["model"] = model;
        if (!string.IsNullOrWhiteSpace(effort)) body["effort"] = effort;
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/chat") { Content = Json(body) };
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new InvalidOperationException("请先更新练习桌服务端以使用 AI 对话。");
        await CheckResponse(response, ct);
        if (response.Content.Headers.ContentType?.MediaType != "application/x-ndjson")
        {
            // Servers before v0.2.7 answer with a single JSON object.
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            string contentText = root.TryGetProperty("content", out var reply) && reply.ValueKind == JsonValueKind.String
                ? reply.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(contentText))
                throw new InvalidDataException("AI 没有返回有效回复");
            int Number(string name, int fallback) =>
                root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out var number) ? number : fallback;
            return new ChatReply(contentText, "", Number("truncated", 0), Number("context_tokens", 0),
                Number("context_limit", 1000000), Number("max_output", 384000));
        }
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        string content = "", reasoning = "";
        int truncated = 0, contextTokens = 0, contextLimit = 1000000, maxOutput = 384000;
        while (await reader.ReadLineAsync(ct) is string line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            string type = root.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String
                ? kind.GetString() ?? "" : "";
            string Delta() => root.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.String
                ? delta.GetString() ?? "" : "";
            int Number(string name, int fallback) =>
                root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out var number) ? number : fallback;
            if (type == "meta")
            {
                truncated = Number("truncated", truncated);
                contextTokens = Number("context_tokens", contextTokens);
                contextLimit = Number("context_limit", contextLimit);
                maxOutput = Number("max_output", maxOutput);
            }
            else if (type == "reasoning")
            {
                var delta = Delta();
                if (delta.Length > 0) { reasoning += delta; onReasoning?.Invoke(delta); }
            }
            else if (type == "content")
            {
                var delta = Delta();
                if (delta.Length > 0) { content += delta; onContent?.Invoke(delta); }
            }
            else if (type == "done")
            {
                if (root.TryGetProperty("content", out var final) && final.ValueKind == JsonValueKind.String)
                    content = final.GetString() ?? content;
                if (root.TryGetProperty("reasoning", out var thoughts) && thoughts.ValueKind == JsonValueKind.String)
                    reasoning = thoughts.GetString() ?? reasoning;
                return new ChatReply(content, reasoning, truncated, contextTokens, contextLimit, maxOutput);
            }
            else if (type == "error")
            {
                string detail = root.TryGetProperty("detail", out var value) ? value.ToString() : "AI 回复中断，请重试";
                throw new InvalidOperationException(detail);
            }
        }
        throw new EndOfStreamException("服务器未返回完整回复");
    }

    static Result Decode(string value)
    {
        using var doc = JsonDocument.Parse(value);
        if (doc.RootElement.TryGetProperty("detail", out var detail))
            throw new InvalidOperationException(detail.ToString());
        var result = doc.RootElement.Deserialize<Result>();
        if (result?.question == null || result.answers is not { Length: > 0 })
            throw new InvalidDataException("服务器没有返回有效答案");
        return result;
    }
}

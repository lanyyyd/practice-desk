#nullable enable
using System.Threading.Tasks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Desk;

internal static class AnswerFeed
{
    // The API enforces a Content-Length limit, including on direct localhost connections.
    public static StringContent Json(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    public static async Task CheckResponse(HttpResponseMessage response, CancellationToken token)
    {
        if (response.IsSuccessStatusCode) return;
        var text = await response.Content.ReadAsStringAsync(token);
        if (text.TrimStart().StartsWith("{"))
        {
            using var json = JsonDocument.Parse(text);
            if (json.RootElement.TryGetProperty("detail", out var detail))
                throw new InvalidOperationException(detail.ToString());
        }
        throw new HttpRequestException("服务器返回 " + (int)response.StatusCode);
    }

    public static async IAsyncEnumerable<Result> Read(HttpClient http, int bank, Question? question,
        string? image, [EnumeratorCancellation] CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(http.Timeout);
        var ct = deadline.Token;
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/resolve")
        {
            Content = Json(new { bank, question, image, progressive = true })
        };
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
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

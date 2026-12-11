using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Nota;

internal enum OpenAIWorkflowStatus
{
    Completed, Refused, Incomplete, MissingOutput, MalformedResponse, UnexpectedOutput, UnexpectedModel,
    Authentication, RateLimit, ExpenditureLimit, ServerError, Rejected, Redirect, NetworkError, TooLarge, SensitiveOutput,
}

internal sealed record OpenAIWorkflowUsage(int InputTokens, int? CachedInputTokens, int OutputTokens, int? ReasoningTokens);
internal sealed record OpenAIWorkflowReply(OpenAIWorkflowStatus Status, string? ModelText, OpenAIWorkflowUsage? Usage,
                                          double ElapsedMilliseconds, int? HttpStatus, string? ResponseId, string? Detail);

internal sealed class OpenAIWorkflowClient : IDisposable
{
    private const int MaxResponseBytes = 256 * 1024;
    internal static readonly Uri Endpoint = new("https://api.openai.com/v1/responses");
    private static readonly Regex KeyLike = new(@"\bsk-[A-Za-z0-9_-]{10,}", RegexOptions.CultureInvariant);
    private static readonly Regex SafeResponseId = new(@"\Aresp_[A-Za-z0-9]{1,120}\z", RegexOptions.CultureInvariant);
    private readonly HttpClient _http;
    private int _active;

    internal OpenAIWorkflowClient() : this(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
    }) { }

    // Test transport only; the normal constructor fixes the authenticated destination and handler.
    internal OpenAIWorkflowClient(HttpMessageHandler transport) =>
        _http = new HttpClient(transport) { Timeout = Timeout.InfiniteTimeSpan };

    internal async Task<OpenAIWorkflowReply> SendAsync(OpenAIWorkflowPayload reviewed, string apiKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsKey(apiKey)) throw new ArgumentException("Expected a single project API key.");
        if (Interlocked.Exchange(ref _active, 1) != 0) throw new InvalidOperationException("A Responses request is already active.");

        var clock = Stopwatch.StartNew();
        int? httpStatus = null;
        OpenAIWorkflowReply Done(OpenAIWorkflowStatus status, string? modelText = null, OpenAIWorkflowUsage? usage = null,
                                 string? id = null, string? detail = null) =>
            new(status, modelText, usage, clock.Elapsed.TotalMilliseconds, httpStatus, id, detail);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = new StringContent(reviewed.Json, Encoding.UTF8, "application/json"),
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.ConnectionClose = true;
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            httpStatus = (int)response.StatusCode;
            if (httpStatus is >= 300 and < 400) return Done(OpenAIWorkflowStatus.Redirect);
            byte[]? body = await ReadBytes(response.Content, cancellationToken).ConfigureAwait(false);
            if (body is null) return Done(OpenAIWorkflowStatus.TooLarge);
            cancellationToken.ThrowIfCancellationRequested();
            if (!response.IsSuccessStatusCode)
            {
                string? code = ReadErrorCode(body);
                return Done(code is "insufficient_quota" or "billing_hard_limit_reached" or "usage_limit_reached"
                    ? OpenAIWorkflowStatus.ExpenditureLimit : httpStatus switch
                    {
                        401 or 403 => OpenAIWorkflowStatus.Authentication,
                        429 => OpenAIWorkflowStatus.RateLimit,
                        >= 500 => OpenAIWorkflowStatus.ServerError,
                        _ => OpenAIWorkflowStatus.Rejected,
                    });
            }

            using JsonDocument doc = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 32 });
            JsonElement root = doc.RootElement;
            OpenAIWorkflowUsage? usage = ReadUsage(Property(root, "usage"));
            string? id = StringProperty(root, "id");
            if (id is null || !SafeResponseId.IsMatch(id) || id.Contains(apiKey, StringComparison.Ordinal)) id = null;
            string? status = StringProperty(root, "status"), model = StringProperty(root, "model");
            if (model is null || !reviewed.Model.Accepts(model)) return Done(OpenAIWorkflowStatus.UnexpectedModel, usage: usage, id: id);
            if (status == "incomplete")
            {
                string? reason = StringProperty(Property(root, "incomplete_details"), "reason");
                return Done(OpenAIWorkflowStatus.Incomplete, usage: usage, id: id,
                    detail: reason is "max_output_tokens" or "content_filter" ? reason : null);
            }
            if (status != "completed") return Done(OpenAIWorkflowStatus.MalformedResponse, usage: usage, id: id);
            JsonElement output = Property(root, "output");
            if (output.ValueKind != JsonValueKind.Array) return Done(OpenAIWorkflowStatus.MissingOutput, usage: usage, id: id);
            string? text = null;
            foreach (JsonElement item in output.EnumerateArray())
            {
                string? type = StringProperty(item, "type");
                if (type == "reasoning") continue;
                JsonElement contents = Property(item, "content");
                if (type != "message" || StringProperty(item, "role") != "assistant" || contents.ValueKind != JsonValueKind.Array)
                    return Done(OpenAIWorkflowStatus.UnexpectedOutput, usage: usage, id: id);
                foreach (JsonElement part in contents.EnumerateArray())
                {
                    if (StringProperty(part, "type") == "refusal") return Done(OpenAIWorkflowStatus.Refused, usage: usage, id: id);
                    if (text is not null || StringProperty(part, "type") != "output_text")
                        return Done(OpenAIWorkflowStatus.UnexpectedOutput, usage: usage, id: id);
                    text = StringProperty(part, "text");
                    if (string.IsNullOrWhiteSpace(text)) return Done(OpenAIWorkflowStatus.MissingOutput, usage: usage, id: id);
                }
            }
            if (text is null) return Done(OpenAIWorkflowStatus.MissingOutput, usage: usage, id: id);
            if (MayContainKey(text, apiKey)) return Done(OpenAIWorkflowStatus.SensitiveOutput, usage: usage, id: id);
            cancellationToken.ThrowIfCancellationRequested();
            return Done(OpenAIWorkflowStatus.Completed, text, usage, id);
        }
        catch (JsonException) { return Done(OpenAIWorkflowStatus.MalformedResponse); }
        catch (HttpRequestException) { return Done(OpenAIWorkflowStatus.NetworkError); }
        catch (IOException) { return Done(OpenAIWorkflowStatus.NetworkError); }
        finally { Volatile.Write(ref _active, 0); }
    }

    internal static bool IsKey(string key) => key.Length is >= 12 and <= 512 &&
        key.StartsWith("sk-", StringComparison.Ordinal) && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static async Task<byte[]?> ReadBytes(HttpContent content, CancellationToken token)
    {
        if (content.Headers.ContentLength > MaxResponseBytes) return null;
        await using Stream input = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var block = new byte[8192];
        int count;
        while ((count = await input.ReadAsync(block.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + count > MaxResponseBytes) return null;
            buffer.Write(block, 0, count);
        }
        return buffer.ToArray();
    }

    private static bool MayContainKey(string text, string apiKey)
    {
        bool LooksSensitive(string value) => value.Contains(apiKey, StringComparison.Ordinal) || KeyLike.IsMatch(value);
        bool Check(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.String => LooksSensitive(value.GetString()!),
            JsonValueKind.Array => value.EnumerateArray().Any(Check),
            JsonValueKind.Object => value.EnumerateObject().Any(p => LooksSensitive(p.Name) || Check(p.Value)),
            _ => false,
        };
        if (LooksSensitive(text)) return true;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(text);
            return Check(doc.RootElement);
        }
        catch (JsonException)
        {
            // Escaped malformed text can't be reliably inspected for credentials.
            return text.Contains('\\');
        }
    }

    private static string? ReadErrorCode(byte[] body)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            return StringProperty(Property(doc.RootElement, "error"), "code");
        }
        catch (JsonException) { return null; }
    }

    private static OpenAIWorkflowUsage? ReadUsage(JsonElement value)
    {
        int? input = ReadInt(value, "input_tokens"), output = ReadInt(value, "output_tokens");
        int? cached = ReadInt(Property(value, "input_tokens_details"), "cached_tokens");
        int? reasoning = ReadInt(Property(value, "output_tokens_details"), "reasoning_tokens");
        return input is int i && output is int o && (cached is null || cached <= i) && (reasoning is null || reasoning <= o)
            ? new OpenAIWorkflowUsage(i, cached, o, reasoning) : null;
    }

    private static int? ReadInt(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out int n) && n >= 0 ? n : null;

    private static string? StringProperty(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out JsonElement property) ? property : default;

    public void Dispose() => _http.Dispose();
}

using System.Collections.Specialized;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Agents.Providers.Subscription;

namespace Octopus.Agents.Providers;

/// <summary>
/// Request shaping, zstd compression/decompression, SSE-to-JSON collapsing, sticky key extraction,
/// and rate-limit parsing for ChatGPT / Codex subscription upstream requests.
/// </summary>
internal static class CodexGatewayShaping
{
    public sealed record ShapedResponsesRequest(
        byte[] Body,
        bool ClientWantedStream,
        string? PromptCacheKey);

    public static byte[] DecompressIfNeeded(byte[] rawBody, string? contentEncoding)
    {
        if (rawBody.Length == 0 || string.IsNullOrWhiteSpace(contentEncoding))
        {
            return rawBody;
        }

        var current = rawBody;
        var encodings = contentEncoding.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = encodings.Length - 1; i >= 0; i--)
        {
            var token = encodings[i].ToLowerInvariant();
            if (token == "identity")
            {
                continue;
            }

            using var input = new MemoryStream(current);
            using var output = new MemoryStream();
            using Stream decoder = token switch
            {
                "zstd" => new ZstandardStream(input, CompressionMode.Decompress),
                "gzip" or "x-gzip" => new GZipStream(input, CompressionMode.Decompress),
                "br" => new BrotliStream(input, CompressionMode.Decompress),
                "deflate" => new ZLibStream(input, CompressionMode.Decompress),
                _ => throw new NotSupportedException($"Unsupported Content-Encoding '{token}'."),
            };
            decoder.CopyTo(output);
            current = output.ToArray();
        }

        return current;
    }

    public static byte[] CompressZstd(ReadOnlySpan<byte> plainUtf8)
    {
        using var output = new MemoryStream();
        using (var compressor = new ZstandardStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            compressor.Write(plainUtf8);
        }

        return output.ToArray();
    }

    /// <summary>
    /// Shapes an OpenAI Responses request JSON payload for <c>chatgpt.com/backend-api/codex/responses</c>:
    /// ensures <c>input</c> is a message array, rewrites <c>role: "system"</c> to <c>"developer"</c>,
    /// populates missing <c>instructions</c>, enforces <c>store: false</c> and <c>stream: true</c>,
    /// and strips unsupported top-level parameters.
    /// </summary>
    public static ShapedResponsesRequest ShapeResponsesRequestBody(byte[] jsonUtf8)
    {
        if (jsonUtf8.Length == 0)
        {
            return new ShapedResponsesRequest(jsonUtf8, ClientWantedStream: true, PromptCacheKey: null);
        }

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(jsonUtf8);
        }
        catch (JsonException)
        {
            return new ShapedResponsesRequest(jsonUtf8, ClientWantedStream: true, PromptCacheKey: null);
        }

        if (parsed is not JsonObject obj)
        {
            return new ShapedResponsesRequest(jsonUtf8, ClientWantedStream: true, PromptCacheKey: null);
        }

        var clientWantedStream = obj["stream"] is JsonValue streamVal
            && streamVal.TryGetValue<bool>(out var streamFlag)
            && streamFlag;

        var promptCacheKey = obj["prompt_cache_key"] is JsonValue pck
            && pck.TryGetValue<string>(out var pckStr)
            && !string.IsNullOrWhiteSpace(pckStr)
                ? pckStr.Trim()
                : null;

        if (obj["input"] is JsonValue inputVal && inputVal.TryGetValue<string>(out var inputText))
        {
            var textPart = new JsonObject
            {
                ["type"] = "input_text",
                ["text"] = inputText,
            };
            var contentArr = new JsonArray();
            contentArr.Add((JsonNode)textPart);
            var msgObj = new JsonObject
            {
                ["type"] = "message",
                ["role"] = "user",
                ["content"] = contentArr,
            };
            var inputArr = new JsonArray();
            inputArr.Add((JsonNode)msgObj);
            obj["input"] = inputArr;
        }
        else if (obj["input"] is JsonArray inputItems)
        {
            foreach (var item in inputItems)
            {
                if (item is JsonObject itemObj
                    && itemObj["role"] is JsonValue roleVal
                    && roleVal.TryGetValue<string>(out var role)
                    && string.Equals(role, "system", StringComparison.Ordinal))
                {
                    itemObj["role"] = "developer";
                }
            }
        }

        if (obj["instructions"] is null)
        {
            obj["instructions"] = "";
        }

        obj["store"] = false;
        obj["stream"] = true;

        foreach (var unsupported in CodexSubscriptionProtocol.UnsupportedRequestParams)
        {
            obj.Remove(unsupported);
        }

        return new ShapedResponsesRequest(
            Encoding.UTF8.GetBytes(obj.ToJsonString()),
            clientWantedStream,
            promptCacheKey);
    }

    public static string? ExtractStickyKey(NameValueCollection headers, string? promptCacheKey)
    {
        foreach (var name in new[] { "session-id", "thread-id", "x-client-request-id" })
        {
            var val = headers[name];
            if (!string.IsNullOrWhiteSpace(val))
            {
                return $"{name}:{val.Trim()}";
            }
        }

        return string.IsNullOrWhiteSpace(promptCacheKey) ? null : $"pck:{promptCacheKey}";
    }

    public static void ApplyCodexRequestHeaders(
        HttpRequestMessage request,
        ResolvedSubscriptionCredentials credentials,
        bool stream)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.AccessToken);
        request.Headers.Remove("originator");
        request.Headers.TryAddWithoutValidation("originator", CodexSubscriptionProtocol.Originator);
        request.Headers.Remove("User-Agent");
        request.Headers.TryAddWithoutValidation("User-Agent", credentials.UserAgent);
        if (!request.Headers.Contains("OpenAI-Beta"))
        {
            request.Headers.TryAddWithoutValidation("OpenAI-Beta", CodexSubscriptionProtocol.OpenAiBetaHeader);
        }

        request.Headers.Remove("chatgpt-account-id");
        if (!string.IsNullOrWhiteSpace(credentials.ChatGptAccountId))
        {
            request.Headers.TryAddWithoutValidation("chatgpt-account-id", credentials.ChatGptAccountId);
        }

        if (stream)
        {
            request.Headers.Remove("Accept");
            request.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
            request.Headers.AcceptEncoding.Clear();
            request.Headers.AcceptEncoding.ParseAdd("identity");
        }
    }

    public static DateTimeOffset ParseRateLimitReset(HttpResponseMessage response, DateTimeOffset now)
    {
        DateTimeOffset? at = null;

        if (response.Headers.RetryAfter is { } retry)
        {
            at = retry.Date ?? (retry.Delta is { } delta ? now + delta : null);
        }

        if (at is null)
        {
            foreach (var header in new[] { "x-codex-primary-reset-after-seconds", "x-codex-secondary-reset-after-seconds" })
            {
                if (response.Headers.TryGetValues(header, out var values)
                    && double.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var sec)
                    && sec > 0)
                {
                    at = now.AddSeconds(sec);
                    break;
                }
            }
        }

        var until = at ?? now.AddMinutes(5);
        var min = now.AddMinutes(1);
        var max = now.AddDays(7);
        if (until < min) until = min;
        if (until > max) until = max;
        return until;
    }

    /// <summary>
    /// Collapses a forced-stream OpenAI Responses SSE stream into the final single JSON response object
    /// when the downstream caller requested <c>stream: false</c>.
    /// </summary>
    public static async Task<byte[]?> CollapseSseToCompletedResponseJsonAsync(
        Stream sseStream,
        CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(sseStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var eventName = "";
        var dataLines = new StringBuilder();
        var rawLines = new StringBuilder();
        string? terminalResponseJson = null;
        string? lastResponseJson = null;

        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                ProcessBufferedEvent();
                break;
            }

            if (rawLines.Length < 256 * 1024)
            {
                rawLines.AppendLine(line);
            }

            if (line.Length == 0)
            {
                ProcessBufferedEvent();
                continue;
            }

            if (line.StartsWith("event:", StringComparison.OrdinalIgnoreCase))
            {
                eventName = line[6..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                if (dataLines.Length > 0)
                {
                    dataLines.Append('\n');
                }

                dataLines.Append(line[5..].TrimStart());
            }
        }

        var chosen = terminalResponseJson ?? lastResponseJson;
        if (!string.IsNullOrWhiteSpace(chosen))
        {
            return Encoding.UTF8.GetBytes(chosen);
        }

        // If upstream answered with plain JSON instead of SSE, pass it through unchanged.
        var fallback = rawLines.ToString().Trim();
        if (fallback.StartsWith('{'))
        {
            return Encoding.UTF8.GetBytes(fallback);
        }

        return null;

        void ProcessBufferedEvent()
        {
            if (dataLines.Length == 0)
            {
                eventName = "";
                return;
            }

            var payload = dataLines.ToString().Trim();
            dataLines.Clear();
            var currentEvent = eventName;
            eventName = "";

            if (payload == "[DONE]" || !payload.StartsWith('{'))
            {
                return;
            }

            try
            {
                using var doc = JsonDocument.Parse(payload);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return;
                }

                var type = root.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String
                    ? tEl.GetString()
                    : currentEvent;

                if (root.TryGetProperty("response", out var respEl) && respEl.ValueKind == JsonValueKind.Object)
                {
                    var raw = respEl.GetRawText();
                    lastResponseJson = raw;
                    if (type is "response.completed" or "response.incomplete" or "response.failed")
                    {
                        terminalResponseJson = raw;
                    }
                }
            }
            catch (JsonException)
            {
            }
        }
    }
}

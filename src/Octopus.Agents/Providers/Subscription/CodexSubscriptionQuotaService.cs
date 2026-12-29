using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Core.Agents;

namespace Octopus.Agents.Providers.Subscription;

/// <summary>
/// Probes Codex / ChatGPT subscription usage (<c>codex/usage</c> with fallback to <c>wham/usage</c>)
/// and manages rate-limit reset credits (<c>/wham/rate-limit-reset-credits</c>).
/// </summary>
public sealed class CodexSubscriptionQuotaService
{
    public static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _clock;
    private readonly HttpClient? _sharedTestClient;
    private readonly Func<string?, HttpClient>? _httpClientFactory;

    public CodexSubscriptionQuotaService(
        TimeProvider? timeProvider = null,
        HttpClient? httpClient = null,
        Func<string?, HttpClient>? httpClientFactory = null)
    {
        _clock = timeProvider ?? TimeProvider.System;
        _sharedTestClient = httpClient;
        _httpClientFactory = httpClientFactory;
    }

    public static bool HasHeadroom(ProviderQuotaSnapshot? quota)
    {
        if (quota is null)
        {
            return false;
        }

        var any = false;
        if (quota.Session is { } session)
        {
            if (session.UsedPercent >= 100)
            {
                return false;
            }

            any = true;
        }

        if (quota.Weekly is { } weekly)
        {
            if (weekly.UsedPercent >= 100)
            {
                return false;
            }

            any = true;
        }

        return any;
    }

    /// <summary>
    /// Queries Codex usage. Returns <see langword="null"/> only when the upstream returns a genuine JSON 401/403
    /// so the caller can attempt a single forced token refresh before failing.
    /// </summary>
    public async Task<ProviderQuotaSnapshot?> ProbeUsageAsync(
        string accessToken,
        string clientVersion,
        string? accountIdOverride = null,
        string? httpProxy = null,
        CancellationToken cancellationToken = default)
    {
        var accountId = !string.IsNullOrWhiteSpace(accountIdOverride)
            ? accountIdOverride.Trim()
            : CodexSubscriptionProtocol.ExtractChatGptAccountId(accessToken);
        var userAgent = CodexSubscriptionProtocol.UserAgentFor(clientVersion);
        HttpStatusCode lastStatus = default;

        foreach (var url in CodexSubscriptionProtocol.UsageUrls)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyCodexHeaders(request, accessToken, accountId, userAgent);

            var (status, contentType, payload) = await SendAsync(request, httpProxy, allowGetRetry: true, cancellationToken).ConfigureAwait(false);
            if (IsAuthRejection(status, contentType, payload))
            {
                return null;
            }

            if (!IsSuccess(status))
            {
                lastStatus = status;
                continue;
            }

            return NormalizeUsage(payload);
        }

        throw new OAuthProtocolException(
            $"http_{(int)lastStatus}",
            "Codex usage endpoint rejected the probe.");
    }

    public async Task<ProviderResetCreditsSnapshot?> ListResetCreditsAsync(
        string accessToken,
        string clientVersion,
        string? accountIdOverride = null,
        string? httpProxy = null,
        CancellationToken cancellationToken = default)
    {
        var accountId = !string.IsNullOrWhiteSpace(accountIdOverride)
            ? accountIdOverride.Trim()
            : CodexSubscriptionProtocol.ExtractChatGptAccountId(accessToken);
        var userAgent = CodexSubscriptionProtocol.UserAgentFor(clientVersion);

        using var request = new HttpRequestMessage(HttpMethod.Get, CodexSubscriptionProtocol.ResetCreditsUrl);
        ApplyCodexHeaders(request, accessToken, accountId, userAgent);

        var (status, contentType, payload) = await SendAsync(request, httpProxy, allowGetRetry: true, cancellationToken).ConfigureAwait(false);
        if (IsAuthRejection(status, contentType, payload))
        {
            return null;
        }

        if (!IsSuccess(status) || payload is null)
        {
            return null;
        }

        return ParseResetCredits(payload);
    }

    public async Task<bool> ConsumeResetCreditAsync(
        string accessToken,
        string clientVersion,
        string? creditId,
        string? accountIdOverride = null,
        string? httpProxy = null,
        CancellationToken cancellationToken = default)
    {
        var accountId = !string.IsNullOrWhiteSpace(accountIdOverride)
            ? accountIdOverride.Trim()
            : CodexSubscriptionProtocol.ExtractChatGptAccountId(accessToken);
        var userAgent = CodexSubscriptionProtocol.UserAgentFor(clientVersion);

        var body = new JsonObject
        {
            ["redeem_request_id"] = Guid.NewGuid().ToString("N"),
        };
        if (!string.IsNullOrWhiteSpace(creditId))
        {
            body["credit_id"] = creditId.Trim();
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, CodexSubscriptionProtocol.ResetCreditsConsumeUrl)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        ApplyCodexHeaders(request, accessToken, accountId, userAgent);

        var (status, contentType, payload) = await SendAsync(request, httpProxy, allowGetRetry: false, cancellationToken).ConfigureAwait(false);
        if (IsAuthRejection(status, contentType, payload))
        {
            return false;
        }

        if (!IsSuccess(status))
        {
            var err = ReadErrorText(payload) ?? $"HTTP {(int)status}";
            throw new OAuthProtocolException($"http_{(int)status}", err);
        }

        if (payload?["code"] is JsonValue codeVal
            && codeVal.TryGetValue<string>(out var code)
            && code is "nothing_to_reset" or "no_credit" or "already_redeemed")
        {
            var hint = code switch
            {
                "nothing_to_reset" => "Rate limit is not currently active; no reset needed.",
                "no_credit" => "No available reset credits.",
                "already_redeemed" => "This reset credit has already been redeemed.",
                _ => "Failed to redeem reset credit.",
            };
            throw new OAuthProtocolException(code, hint);
        }

        return true;
    }

    internal ProviderQuotaSnapshot NormalizeUsage(JsonObject? payload)
    {
        var snapshot = new ProviderQuotaSnapshot
        {
            FetchedAtUtc = _clock.GetUtcNow(),
        };

        var limits = payload?["rate_limits"] as JsonObject ?? payload?["rate_limit"] as JsonObject;
        snapshot.Session = ParseWindow(limits, "primary_window");
        snapshot.Weekly = ParseWindow(limits, "secondary_window");
        if (payload?["plan_type"] is JsonValue plan && plan.TryGetValue<string>(out var planText) && !string.IsNullOrWhiteSpace(planText))
        {
            snapshot.PlanLabel = planText.Trim();
        }

        return snapshot;
    }

    internal ProviderResetCreditsSnapshot ParseResetCredits(JsonObject payload)
    {
        var credits = new List<ProviderResetCreditItem>();
        if (payload["credits"] is JsonArray arr)
        {
            foreach (var node in arr)
            {
                if (node is not JsonObject item)
                {
                    continue;
                }

                var id = ReadString(item, "id");
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                credits.Add(new ProviderResetCreditItem
                {
                    Id = id,
                    Status = ReadString(item, "status") ?? "available",
                    ExpiresAtUtc = ParseTimestamp(item["expires_at"]),
                    RedeemedAtUtc = ParseTimestamp(item["redeemed_at"]),
                });
            }
        }

        var available = payload["available_count"] is JsonValue avail && avail.TryGetValue<int>(out var count)
            ? count
            : credits.Count(static c => string.Equals(c.Status, "available", StringComparison.OrdinalIgnoreCase));

        return new ProviderResetCreditsSnapshot
        {
            FetchedAtUtc = _clock.GetUtcNow(),
            AvailableCount = Math.Max(0, available),
            Credits = credits,
        };
    }

    private ProviderQuotaWindow? ParseWindow(JsonObject? limits, string key)
    {
        if (limits?[key] is not JsonObject window)
        {
            return null;
        }

        if (window["used_percent"] is not JsonValue usedVal || !usedVal.TryGetValue<double>(out var used) || !double.IsFinite(used))
        {
            return null;
        }

        DateTimeOffset? resetsAt = null;
        if (window["resets_in_seconds"] is JsonValue inSec && inSec.TryGetValue<double>(out var sec) && double.IsFinite(sec))
        {
            resetsAt = _clock.GetUtcNow().AddSeconds(sec);
        }
        else if (window["reset_at"] is JsonValue atVal && atVal.TryGetValue<double>(out var epoch) && epoch > 0)
        {
            resetsAt = DateTimeOffset.FromUnixTimeMilliseconds((long)(epoch * 1000));
        }

        int? windowMinutes = null;
        if (window["window_minutes"] is JsonValue minVal && minVal.TryGetValue<double>(out var mins) && mins > 0)
        {
            windowMinutes = (int)Math.Round(mins);
        }
        else if (window["limit_window_seconds"] is JsonValue limSec && limSec.TryGetValue<double>(out var winSec) && winSec > 0)
        {
            windowMinutes = (int)Math.Round(winSec / 60.0);
        }

        return new ProviderQuotaWindow
        {
            UsedPercent = Math.Round(Math.Clamp(used, 0, 100), 1),
            ResetsAtUtc = resetsAt,
            WindowMinutes = windowMinutes,
        };
    }

    private static void ApplyCodexHeaders(HttpRequestMessage request, string accessToken, string? accountId, string userAgent)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("originator", CodexSubscriptionProtocol.Originator);
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        if (!string.IsNullOrWhiteSpace(accountId))
        {
            request.Headers.TryAddWithoutValidation("chatgpt-account-id", accountId);
        }
    }

    private async Task<(HttpStatusCode Status, string ContentType, JsonObject? Payload)> SendAsync(
        HttpRequestMessage request,
        string? httpProxy,
        bool allowGetRetry,
        CancellationToken cancellationToken)
    {
        var (client, disposeClient) = AcquireClient(httpProxy);
        try
        {
            HttpResponseMessage response;
            try
            {
                response = await SendWithRetryAsync(client, request, allowGetRetry, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                var host = request.RequestUri?.Host ?? "chatgpt.com";
                throw new OAuthProtocolException("network", $"Could not reach {host}: {(ex.InnerException ?? ex).Message}");
            }

            using (response)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
                try
                {
                    return (response.StatusCode, contentType, JsonNode.Parse(body) as JsonObject);
                }
                catch (JsonException)
                {
                    return (response.StatusCode, contentType, null);
                }
            }
        }
        finally
        {
            if (disposeClient)
            {
                client.Dispose();
            }
        }
    }

    private static async Task<HttpResponseMessage> SendWithRetryAsync(
        HttpClient client,
        HttpRequestMessage request,
        bool allowGetRetry,
        CancellationToken cancellationToken)
    {
        try
        {
            return await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException) when (allowGetRetry && request.Method == HttpMethod.Get && request.RequestUri is not null && !cancellationToken.IsCancellationRequested)
        {
            using var retry = new HttpRequestMessage(HttpMethod.Get, request.RequestUri);
            foreach (var (name, values) in request.Headers)
            {
                retry.Headers.TryAddWithoutValidation(name, values);
            }

            return await client.SendAsync(retry, cancellationToken).ConfigureAwait(false);
        }
    }

    private (HttpClient Client, bool Dispose) AcquireClient(string? httpProxy)
    {
        if (_httpClientFactory is not null)
        {
            return (_httpClientFactory(httpProxy), false);
        }

        if (_sharedTestClient is not null)
        {
            return (_sharedTestClient, false);
        }

        return (CodexSubscriptionProtocol.CreateHttpClient(httpProxy, RequestTimeout), true);
    }

    private static bool IsSuccess(HttpStatusCode status) => (int)status is >= 200 and < 300;

    /// <summary>
    /// Only treat 401/403 with JSON payloads as genuine auth rejection; Cloudflare WAF frequently returns
    /// 403 HTML pages which must never trigger token revocation.
    /// </summary>
    internal static bool IsAuthRejection(HttpStatusCode status, string contentType, JsonObject? payload) =>
        status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
        && (payload is not null || contentType.Contains("json", StringComparison.OrdinalIgnoreCase));

    private static string? ReadString(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s)
            ? s.Trim()
            : null;

    private static string? ReadErrorText(JsonObject? payload) =>
        payload?["error"] is JsonValue e && e.TryGetValue<string>(out var err) ? err
        : payload?["message"] is JsonValue m && m.TryGetValue<string>(out var msg) ? msg
        : null;

    private static DateTimeOffset? ParseTimestamp(JsonNode? node)
    {
        if (node is not JsonValue v)
        {
            return null;
        }

        if (v.TryGetValue<string>(out var s) && DateTimeOffset.TryParse(s, out var parsed))
        {
            return parsed;
        }

        if (v.TryGetValue<double>(out var num) && num > 0)
        {
            return num < 1e12
                ? DateTimeOffset.FromUnixTimeMilliseconds((long)(num * 1000))
                : DateTimeOffset.FromUnixTimeMilliseconds((long)num);
        }

        return null;
    }
}

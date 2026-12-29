using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Octopus.Agents.Providers.Subscription;

/// <summary>An OAuth endpoint returned a protocol or HTTP error during token exchange, refresh, or device polling.</summary>
public sealed class OAuthProtocolException(string error, string? description = null)
    : Exception(string.IsNullOrWhiteSpace(description) ? error : $"{error}: {description}")
{
    public string Error { get; } = error;
    public string? Description { get; } = description;

    public bool IsInvalidGrant => string.Equals(Error, "invalid_grant", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The subscription account cannot authenticate upstream requests and requires user action or failover.</summary>
public sealed class SubscriptionAuthException(string accountId, string message) : Exception(message)
{
    public string AccountId { get; } = accountId;
}

public sealed record OAuthTokenResult(
    string AccessToken,
    string? RefreshToken,
    int? ExpiresInSeconds,
    string? IdToken,
    string? Scope);

public sealed record DeviceAuthStart(
    string DeviceAuthId,
    string UserCode,
    string VerificationUrl,
    int ExpiresInSeconds,
    int IntervalSeconds);

public sealed record DeviceAuthGrant(
    string AuthorizationCode,
    string CodeChallenge,
    string CodeVerifier);

public enum DeviceAuthPollKind
{
    Pending,
    Granted,
    Expired,
    Denied,
    Failed,
}

public sealed record DeviceAuthPollResult(
    DeviceAuthPollKind Kind,
    DeviceAuthGrant? Grant = null,
    string? Error = null,
    string? Description = null);

/// <summary>
/// Raw HTTP OAuth 2.0 client for ChatGPT / Codex subscriptions: authorization-code + PKCE S256,
/// token refresh, and OpenAI's two-step <c>deviceauth</c> flow. NativeAOT-safe.
/// </summary>
public sealed class CodexOAuthClient
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(45);
    private readonly Func<string?, HttpClient>? _httpClientFactory;
    private readonly HttpClient? _sharedTestClient;

    public CodexOAuthClient(HttpClient? httpClient = null, Func<string?, HttpClient>? httpClientFactory = null)
    {
        _sharedTestClient = httpClient;
        _httpClientFactory = httpClientFactory;
    }

    public static string BuildAuthorizeUrl(
        string redirectUri,
        string state,
        string codeChallenge,
        bool selectAccount = true)
    {
        var query = new List<string>
        {
            "response_type=code",
            $"client_id={Uri.EscapeDataString(CodexSubscriptionProtocol.ClientId)}",
            $"redirect_uri={Uri.EscapeDataString(redirectUri)}",
            $"state={Uri.EscapeDataString(state)}",
            $"scope={Uri.EscapeDataString(string.Join(' ', CodexSubscriptionProtocol.Scopes))}",
            "code_challenge_method=S256",
            $"code_challenge={Uri.EscapeDataString(codeChallenge)}",
            "id_token_add_organizations=true",
            "codex_cli_simplified_flow=true",
            $"originator={Uri.EscapeDataString(CodexSubscriptionProtocol.Originator)}",
        };

        if (selectAccount)
        {
            // Prompt account selection so adding a second ChatGPT account does not silently reuse the browser's active session.
            query.Add("prompt=select_account");
        }

        return $"{CodexSubscriptionProtocol.AuthorizeUrl}?{string.Join('&', query)}";
    }

    public Task<OAuthTokenResult> ExchangeCodeAsync(
        string code,
        string codeVerifier,
        string redirectUri,
        string? httpProxy = null,
        CancellationToken cancellationToken = default)
    {
        var form = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["client_id"] = CodexSubscriptionProtocol.ClientId,
            ["redirect_uri"] = redirectUri,
            ["code_verifier"] = codeVerifier,
        };
        return SendTokenFormAsync(form, httpProxy, cancellationToken);
    }

    public Task<OAuthTokenResult> RefreshAsync(
        string refreshToken,
        string? httpProxy = null,
        CancellationToken cancellationToken = default)
    {
        var form = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = CodexSubscriptionProtocol.ClientId,
        };
        return SendTokenFormAsync(form, httpProxy, cancellationToken);
    }

    public async Task<DeviceAuthStart> StartDeviceAuthAsync(
        string? httpProxy = null,
        CancellationToken cancellationToken = default)
    {
        var body = new JsonObject
        {
            ["client_id"] = CodexSubscriptionProtocol.ClientId,
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, CodexSubscriptionProtocol.DeviceCodeUrl)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var (client, disposeClient) = AcquireClient(httpProxy);
        try
        {
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var json = ParseJsonObject(text);
            if (!response.IsSuccessStatusCode)
            {
                var err = ReadString(json, "error") ?? $"http_{(int)response.StatusCode}";
                var desc = ReadString(json, "error_description") ?? (text.Length <= 300 ? text : null);
                throw new OAuthProtocolException(err, desc);
            }

            return new DeviceAuthStart(
                RequiredString(json, "device_auth_id"),
                RequiredString(json, "user_code"),
                CodexSubscriptionProtocol.DeviceVerificationUrl,
                ReadInt(json, "expires_in") ?? 900,
                Math.Max(3, ReadInt(json, "interval") ?? 5));
        }
        finally
        {
            if (disposeClient)
            {
                client.Dispose();
            }
        }
    }

    public async Task<DeviceAuthPollResult> PollDeviceAuthAsync(
        string deviceAuthId,
        string userCode,
        string? httpProxy = null,
        CancellationToken cancellationToken = default)
    {
        var body = new JsonObject
        {
            ["device_auth_id"] = deviceAuthId,
            ["user_code"] = userCode,
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, CodexSubscriptionProtocol.DeviceTokenUrl)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var (client, disposeClient) = AcquireClient(httpProxy);
        try
        {
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            // OpenAI deviceauth replies 403/404/429 while waiting for user approval.
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound
                || (int)response.StatusCode == 429)
            {
                return new DeviceAuthPollResult(DeviceAuthPollKind.Pending);
            }

            var json = TryParseJsonObject(text);
            if (!response.IsSuccessStatusCode)
            {
                var error = ReadString(json, "error");
                var code = error ?? $"http_{(int)response.StatusCode}";
                var desc = ReadString(json, "error_description") ?? (error is null && text.Length <= 300 ? text : null);
                var kind = error switch
                {
                    "expired_token" or "expired_device_code" => DeviceAuthPollKind.Expired,
                    "access_denied" => DeviceAuthPollKind.Denied,
                    _ => DeviceAuthPollKind.Failed,
                };
                return new DeviceAuthPollResult(kind, Error: code, Description: desc);
            }

            if (json is null)
            {
                return new DeviceAuthPollResult(DeviceAuthPollKind.Failed, Error: "invalid_token_response", Description: "Response was not JSON.");
            }

            var grant = new DeviceAuthGrant(
                RequiredString(json, "authorization_code"),
                RequiredString(json, "code_challenge"),
                RequiredString(json, "code_verifier"));
            return new DeviceAuthPollResult(DeviceAuthPollKind.Granted, Grant: grant);
        }
        catch (OAuthProtocolException ex)
        {
            return new DeviceAuthPollResult(DeviceAuthPollKind.Failed, Error: ex.Error, Description: ex.Description);
        }
        finally
        {
            if (disposeClient)
            {
                client.Dispose();
            }
        }
    }

    public Task<OAuthTokenResult> ExchangeDeviceGrantAsync(
        DeviceAuthGrant grant,
        string? httpProxy = null,
        CancellationToken cancellationToken = default) =>
        ExchangeCodeAsync(
            grant.AuthorizationCode,
            grant.CodeVerifier,
            CodexSubscriptionProtocol.DeviceCallbackRedirectUri,
            httpProxy,
            cancellationToken);

    private async Task<OAuthTokenResult> SendTokenFormAsync(
        Dictionary<string, string> form,
        string? httpProxy,
        CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(form);
        using var request = new HttpRequestMessage(HttpMethod.Post, CodexSubscriptionProtocol.TokenUrl)
        {
            Content = content,
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var (client, disposeClient) = AcquireClient(httpProxy);
        try
        {
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var json = ParseJsonObject(text);

            var error = ReadString(json, "error");
            if (error is not null)
            {
                throw new OAuthProtocolException(error, ReadString(json, "error_description"));
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new OAuthProtocolException($"http_{(int)response.StatusCode}", text.Length <= 300 ? text : null);
            }

            return new OAuthTokenResult(
                RequiredString(json, "access_token"),
                ReadString(json, "refresh_token"),
                ReadInt(json, "expires_in"),
                ReadString(json, "id_token"),
                ReadString(json, "scope"));
        }
        finally
        {
            if (disposeClient)
            {
                client.Dispose();
            }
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

        return (CodexSubscriptionProtocol.CreateHttpClient(httpProxy, DefaultTimeout), true);
    }

    private static JsonObject ParseJsonObject(string text)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject
                ?? throw new OAuthProtocolException("invalid_token_response", text.Length <= 300 ? text : "Response was not a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new OAuthProtocolException("invalid_token_response", ex.Message);
        }
    }

    private static JsonObject? TryParseJsonObject(string text)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string RequiredString(JsonObject json, string key) =>
        ReadString(json, key) ?? throw new OAuthProtocolException("invalid_token_response", $"Missing '{key}'.");

    private static string? ReadString(JsonObject? json, string key) =>
        json is not null
        && json.TryGetPropertyValue(key, out var node)
        && node is JsonValue val
        && val.TryGetValue<string>(out var str)
        && !string.IsNullOrWhiteSpace(str)
            ? str
            : null;

    private static int? ReadInt(JsonObject? json, string key) =>
        json is not null
        && json.TryGetPropertyValue(key, out var node)
        && node is JsonValue val
        && val.TryGetValue<int>(out var i)
            ? i
            : null;
}

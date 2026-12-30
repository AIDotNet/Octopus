using System.Net.Http.Headers;
using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

/// <summary>One immutable binding per request. A switch never mutates an in-flight request.</summary>
internal sealed record ProviderRoute(
    string ProviderId,
    ProviderProtocol Protocol,
    bool IsUnifiedPool = false,
    IReadOnlyList<string>? AllowedProviderIds = null,
    string? AgentId = null,
    string? RemoteDeviceId = null)
{
    public static string BaseUrl(ModelProviderRecord record) => !string.IsNullOrWhiteSpace(record.BaseUrl)
        ? record.BaseUrl.Trim().TrimEnd('/')
        : record.Protocol switch
        {
            ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey => "https://generativelanguage.googleapis.com",
            ProviderProtocol.Anthropic => "https://api.anthropic.com",
            _ => "https://api.openai.com/v1",
        };

    public static string BaseUrl(ModelProviderRecord record, ProviderProtocol protocol) =>
        BaseUrl(record.WithProtocolView(protocol));

    public static bool TryGetOrigin(ModelProviderRecord record, out Uri? origin) =>
        Uri.TryCreate(BaseUrl(record), UriKind.Absolute, out origin) && origin.Scheme is "https" or "http"
        && origin.UserInfo.Length == 0 && origin.Query.Length == 0 && origin.Fragment.Length == 0;

    public static bool TryGetOrigin(ModelProviderRecord record, ProviderProtocol protocol, out Uri? origin) =>
        TryGetOrigin(record.WithProtocolView(protocol), out origin);

    public Uri? Target(Uri origin, string method, string path, string query, bool socket)
    {
        if (path.Contains('%') || path.Contains('\\') || path.Contains("//", StringComparison.Ordinal)
            || path.Split('/').Any(static part => part is ".." or "."))
        {
            return null;
        }

        var gemini = Protocol is ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey;
        var version = gemini ? "/v1beta" : "/v1";
        var operation = path.StartsWith(version + "/", StringComparison.Ordinal) ? path[version.Length..] : path;
        var allowed = (method, operation) switch
        {
            ("GET", "/models") => !socket,
            ("GET", "/responses") => socket && Protocol == ProviderProtocol.OpenAIResponses,
            ("POST", "/messages" or "/messages/count_tokens" or "/complete") => Protocol == ProviderProtocol.Anthropic,
            ("POST", "/responses" or "/responses/compact" or "/responses/input_tokens") => Protocol == ProviderProtocol.OpenAIResponses,
            ("POST", "/chat/completions") => Protocol == ProviderProtocol.OpenAIChat,
            ("POST", _) when gemini && operation.StartsWith("/models/", StringComparison.Ordinal) =>
                operation.Split(':') is [var model, "generateContent" or "streamGenerateContent" or "countTokens"]
                && model.Length > 8 && !model.AsSpan(8).Contains('/'),
            ("GET", _) when !socket && operation.StartsWith("/models/", StringComparison.Ordinal) => !operation.AsSpan(8).Contains('/'),
            _ => false,
        };
        if (!allowed) return null;

        var prefix = origin.AbsolutePath.TrimEnd('/');
        if (prefix.EndsWith(version, StringComparison.OrdinalIgnoreCase))
        {
            prefix = prefix[..^version.Length];
        }
        else if (prefix.Length > 0 && Protocol is ProviderProtocol.OpenAIResponses or ProviderProtocol.OpenAIChat)
        {
            // OpenAI-compatible custom roots (e.g. /api/coding) already include the entire SDK base path.
            version = "";
        }
        return new UriBuilder(origin) { Path = prefix + version + operation, Query = query }.Uri;
    }

    public bool AllowsProvider(string providerId)
    {
        if (AllowedProviderIds is not { Count: > 0 })
        {
            return true;
        }

        foreach (var allowed in AllowedProviderIds)
        {
            if (string.Equals(allowed, providerId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static void Authenticate(HttpRequestMessage request, ModelProviderRecord provider, string? key)
    {
        foreach (var (name, value) in provider.Headers)
        {
            if (Reserved(name) || value.Contains('\r') || value.Contains('\n')) continue;
            request.Headers.Remove(name);
            request.Headers.TryAddWithoutValidation(name, value);
        }
        if (provider.Protocol == ProviderProtocol.Anthropic && !request.Headers.Contains("anthropic-version"))
        {
            request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        }
        if (string.IsNullOrEmpty(key)) return;
        if (provider.Protocol is ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey)
        {
            request.Headers.Add("x-goog-api-key", key);
        }
        else if (provider.Protocol == ProviderProtocol.Anthropic && provider.AuthEnvPreference != "ANTHROPIC_AUTH_TOKEN")
        {
            request.Headers.Add("x-api-key", key);
        }
        else
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
    }

    public static bool Reserved(string name) => name.ToLowerInvariant() is
        "host" or "connection" or "keep-alive" or "proxy-connection" or "transfer-encoding" or "te" or "trailer" or "upgrade"
        or "proxy-authorization" or "proxy-authenticate" or "cookie" or "set-cookie" or "content-length" or "authorization"
        or "x-api-key" or "api-key" or "x-goog-api-key" or "location" or "origin" or "referer" or "forwarded" or "accept-encoding"
        or "traceparent" or "tracestate" or "baggage" || name.StartsWith("Sec-WebSocket-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase);
}

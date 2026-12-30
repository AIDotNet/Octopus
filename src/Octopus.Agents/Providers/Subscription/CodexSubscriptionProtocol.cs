using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Octopus.Agents.Providers.Subscription;

/// <summary>
/// Constants, version resolution, JWT claim extraction, and credential import helpers for
/// ChatGPT / Codex OAuth subscriptions (<c>chatgpt.com/backend-api/codex</c>).
/// </summary>
public static class CodexSubscriptionProtocol
{
    /// <summary>
    /// Baseline Codex CLI version sent as <c>client_version</c> and <c>User-Agent</c>.
    /// Models in Codex 0.180.0 declare <c>minimal_client_version</c> up to <c>0.177.0</c>, so sending an
    /// older version causes the backend to hide newer models.
    /// </summary>
    public const string BaselineClientVersion = "0.180.0";

    public const string Originator = "codex_cli_rs";
    public const string OpenAiBetaHeader = "responses=experimental";
    public const string BackendBaseUrl = "https://chatgpt.com/backend-api/codex";
    public const string AuthorizeUrl = "https://auth.openai.com/oauth/authorize";
    public const string TokenUrl = "https://auth.openai.com/oauth/token";
    public const string DeviceCodeUrl = "https://auth.openai.com/api/accounts/deviceauth/usercode";
    public const string DeviceTokenUrl = "https://auth.openai.com/api/accounts/deviceauth/token";
    public const string DeviceVerificationUrl = "https://auth.openai.com/codex/device";
    public const string DeviceCallbackRedirectUri = "https://auth.openai.com/deviceauth/callback";
    public const string ClientId = "app_EMoamEEZ73f0CkXaXp7hrann";
    public const string LoopbackPath = "/auth/callback";
    public const string ResetCreditsUrl = "https://chatgpt.com/backend-api/wham/rate-limit-reset-credits";
    public const string ResetCreditsConsumeUrl = "https://chatgpt.com/backend-api/wham/rate-limit-reset-credits/consume";

    public static readonly IReadOnlyList<string> Scopes =
    [
        "openid",
        "profile",
        "email",
        "offline_access",
        "api.connectors.read",
        "api.connectors.invoke",
    ];

    /// <summary>Loopback redirect ports whitelisted by <c>auth.openai.com</c> for <see cref="ClientId"/>.</summary>
    public static readonly IReadOnlyList<int> LoopbackPorts = [1455, 1457];

    /// <summary>Usage endpoints tried in order; <c>wham/usage</c> acts as fallback when WAF blocks <c>codex/usage</c>.</summary>
    public static readonly IReadOnlyList<string> UsageUrls =
    [
        "https://chatgpt.com/backend-api/codex/usage",
        "https://chatgpt.com/backend-api/wham/usage",
    ];

    /// <summary>Top-level Responses fields the ChatGPT Codex backend rejects with HTTP 400.</summary>
    public static readonly IReadOnlyList<string> UnsupportedRequestParams =
    [
        "user",
        "safety_identifier",
        "max_output_tokens",
        "temperature",
        "top_p",
        "prompt_cache_retention",
    ];

    /// <summary>
    /// Resolves the effective Codex client version: explicit override when valid, otherwise
    /// <c>max(detectedInstalledVersion, BaselineClientVersion)</c>.
    /// </summary>
    public static string ResolveClientVersion(string? overrideVersion = null, string? detectedInstalledVersion = null)
    {
        if (TryParseSemVer(overrideVersion, out var explicitVer, out var normalizedOverride))
        {
            return normalizedOverride;
        }

        _ = TryParseSemVer(BaselineClientVersion, out var baseline, out _);
        if (TryParseSemVer(detectedInstalledVersion, out var detected, out var normalizedDetected) && detected > baseline)
        {
            return normalizedDetected;
        }

        return BaselineClientVersion;
    }

    public static string UserAgentFor(string? clientVersion = null) =>
        $"{Originator}/{ResolveClientVersion(clientVersion)}";

    public static bool TryParseSemVer(string? raw, out Version version, out string normalized)
    {
        version = new Version(0, 0, 0);
        normalized = "";
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        var dash = trimmed.IndexOf('-');
        if (dash > 0)
        {
            trimmed = trimmed[..dash];
        }

        var parts = trimmed.Split('.');
        if (parts.Length < 2 || parts.Length > 3)
        {
            return false;
        }

        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor))
        {
            return false;
        }

        var patch = 0;
        if (parts.Length == 3 && !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out patch))
        {
            return false;
        }

        version = new Version(major, minor, patch);
        normalized = string.Create(CultureInfo.InvariantCulture, $"{major}.{minor}.{patch}");
        return true;
    }

    /// <summary>Extracts non-secret identity fields and expiry from OAuth JWTs (display &amp; header routing only).</summary>
    public static CodexJwtIdentity ExtractIdentity(string? accessToken, string? idToken = null)
    {
        var idPayload = TryParseJwtPayload(idToken);
        var accessPayload = TryParseJwtPayload(accessToken);

        var email = ReadString(idPayload, "email")
            ?? ReadNestedString(idPayload, "https://api.openai.com/profile", "email")
            ?? ReadString(accessPayload, "email")
            ?? ReadNestedString(accessPayload, "https://api.openai.com/profile", "email");

        var plan = ReadNestedString(idPayload, "https://api.openai.com/auth", "chatgpt_plan_type")
            ?? ReadNestedString(accessPayload, "https://api.openai.com/auth", "chatgpt_plan_type")
            ?? ReadString(idPayload, "chatgpt_plan_type")
            ?? ReadString(accessPayload, "chatgpt_plan_type");

        var accountId = ReadString(accessPayload, "chatgpt_account_id")
            ?? ReadNestedString(accessPayload, "https://api.openai.com/auth", "chatgpt_account_id")
            ?? ReadString(idPayload, "chatgpt_account_id")
            ?? ReadNestedString(idPayload, "https://api.openai.com/auth", "chatgpt_account_id");

        var expiresAt = ReadExpiry(accessPayload);

        return new CodexJwtIdentity(email, plan, accountId, expiresAt);
    }

    public static string? ExtractChatGptAccountId(string? token) =>
        ExtractIdentity(token).ChatGptAccountId;

    public static DateTimeOffset? ExtractExpiresAt(string? token) =>
        ReadExpiry(TryParseJwtPayload(token));

    public static int? ExtractExpiresInSeconds(string? token, DateTimeOffset now)
    {
        if (ExtractExpiresAt(token) is not { } exp)
        {
            return null;
        }

        return Math.Max(60, (int)(exp - now).TotalSeconds);
    }

    private static JsonObject? TryParseJwtPayload(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var parts = token.Split('.');
        if (parts.Length < 2)
        {
            return null;
        }

        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            var pad = (4 - payload.Length % 4) % 4;
            if (pad > 0)
            {
                payload += new string('=', pad);
            }

            var bytes = Convert.FromBase64String(payload);
            return JsonNode.Parse(Encoding.UTF8.GetString(bytes)) as JsonObject;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or DecoderFallbackException)
        {
            return null;
        }
    }

    private static string? ReadString(JsonObject? obj, string key) =>
        obj?[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s)
            ? s.Trim()
            : null;

    private static string? ReadNestedString(JsonObject? obj, string ns, string key) =>
        obj?[ns] is JsonObject nested ? ReadString(nested, key) : null;

    private static DateTimeOffset? ReadExpiry(JsonObject? obj) =>
        obj?["exp"] is JsonValue v && v.TryGetValue<double>(out var seconds) && seconds > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000))
            : null;

    /// <summary>Validates and normalizes an optional HTTP/SOCKS proxy URL; returns null when empty.</summary>
    public static string? NormalizeProxyUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https" or "socks5" or "socks5h"))
        {
            throw new ArgumentException("Proxy URL must start with http://, https://, or socks5://.", nameof(raw));
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            throw new ArgumentException("Proxy URL must specify a host.", nameof(raw));
        }

        return trimmed;
    }

    public static HttpClient CreateHttpClient(string? proxyUrl, TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };

        var normalized = NormalizeProxyUrl(proxyUrl);
        if (normalized is not null)
        {
            handler.UseProxy = true;
            handler.Proxy = new WebProxy(normalized);
        }
        else
        {
            handler.UseProxy = true;
        }

        return new HttpClient(handler) { Timeout = timeout };
    }

    public static string MaskToken(string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return "••••";
        }

        if (token.Length <= 10)
        {
            return "••••" + token[^Math.Min(4, token.Length)..];
        }

        return $"{token[..4]}••••{token[^4..]}";
    }
}

public sealed record CodexJwtIdentity(
    string? Email,
    string? Plan,
    string? ChatGptAccountId,
    DateTimeOffset? ExpiresAtUtc);

/// <summary>Credentials parsed from a Codex CLI <c>auth.json</c> file.</summary>
public sealed record CodexAuthFileCredentials(
    string AccessToken,
    string RefreshToken,
    string? IdToken,
    string? AccountId,
    string? Email,
    string? Plan);

/// <summary>Parses Codex CLI <c>auth.json</c> login state (<c>{ "auth_mode": "chatgpt", "tokens": { ... } }</c>).</summary>
public static class CodexAuthFileParser
{
    public static CodexAuthFileCredentials? Parse(string json, out string? error)
    {
        error = null;
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            error = "Codex auth.json is not valid JSON.";
            return null;
        }

        if (root is not JsonObject obj)
        {
            error = "Codex auth.json must be a JSON object.";
            return null;
        }

        var mode = obj["auth_mode"] is JsonValue m && m.TryGetValue<string>(out var modeStr) ? modeStr : null;
        if (obj["tokens"] is not JsonObject tokens)
        {
            error = string.Equals(mode, "apikey", StringComparison.OrdinalIgnoreCase)
                ? "This Codex auth.json uses an API key login and has no ChatGPT subscription tokens."
                : "Codex auth.json does not contain a tokens object.";
            return null;
        }

        var access = ReadText(tokens, "access_token");
        var refresh = ReadText(tokens, "refresh_token");
        if (string.IsNullOrEmpty(access) || string.IsNullOrEmpty(refresh))
        {
            error = "Codex auth.json is missing access_token or refresh_token.";
            return null;
        }

        var idToken = ReadText(tokens, "id_token");
        var identity = CodexSubscriptionProtocol.ExtractIdentity(access, idToken);
        var accountId = ReadText(tokens, "account_id") ?? identity.ChatGptAccountId;
        return new CodexAuthFileCredentials(access, refresh, idToken, accountId, identity.Email, identity.Plan);
    }

    private static string? ReadText(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s)
            ? s.Trim()
            : null;
}

public enum ParsedCodexCredentialKind
{
    CodexAuthJson,
    RefreshToken,
}

public sealed record ParsedCodexCredential(
    ParsedCodexCredentialKind Kind,
    string AccessToken,
    string RefreshToken,
    string? IdToken = null,
    string? AccountId = null,
    string? Email = null,
    string? Plan = null);

/// <summary>Splits and classifies pasted Codex credentials (<c>auth.json</c> objects or <c>refresh_token</c> lines).</summary>
public static class CodexCredentialImportParser
{
    public const int MaxBatchImport = 200;

    public static List<string> SplitEntries(string? text)
    {
        var entries = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return entries;
        }

        var trimmed = text.Trim();
        if (trimmed[0] is '{' or '[')
        {
            try
            {
                switch (JsonNode.Parse(trimmed))
                {
                    case JsonObject obj:
                        entries.Add(obj.ToJsonString());
                        return entries;
                    case JsonArray arr:
                        foreach (var item in arr)
                        {
                            if (item is JsonObject o)
                            {
                                entries.Add(o.ToJsonString());
                            }
                            else if (item is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                            {
                                entries.Add(s.Trim());
                            }
                        }

                        return entries;
                }
            }
            catch (JsonException)
            {
                // Fall through to line-by-line parsing (e.g. NDJSON / one object per line).
            }
        }

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            if (line[0] == '{')
            {
                entries.Add(line);
                continue;
            }

            foreach (var piece in line.Split([',', ';', ' ', '\t', '\r'], StringSplitOptions.RemoveEmptyEntries))
            {
                var token = piece.Trim('"', '\'');
                if (token.Length > 0)
                {
                    entries.Add(token);
                }
            }
        }

        return entries;
    }

    public static ParsedCodexCredential? Classify(string entry, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(entry))
        {
            error = "Empty credential entry.";
            return null;
        }

        var trimmed = entry.Trim();
        if (trimmed[0] == '{')
        {
            var parsed = CodexAuthFileParser.Parse(trimmed, out var parseError);
            if (parsed is null)
            {
                error = parseError ?? "Invalid Codex auth.json.";
                return null;
            }

            return new ParsedCodexCredential(
                ParsedCodexCredentialKind.CodexAuthJson,
                parsed.AccessToken,
                parsed.RefreshToken,
                parsed.IdToken,
                parsed.AccountId,
                parsed.Email,
                parsed.Plan);
        }

        if (trimmed.StartsWith("sk-", StringComparison.Ordinal))
        {
            error = "This looks like a pay-as-you-go OpenAI API key (sk-...), not a ChatGPT subscription refresh token.";
            return null;
        }

        if (trimmed.Length < 20 || trimmed.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            error = "Not a recognized refresh token (you can also paste ~/.codex/auth.json contents).";
            return null;
        }

        return new ParsedCodexCredential(
            ParsedCodexCredentialKind.RefreshToken,
            AccessToken: "",
            RefreshToken: trimmed);
    }
}

/// <summary>Secret payload stored in <c>ISecretStore</c> for one subscription account.</summary>
public sealed class SubscriptionTokenSecret
{
    public string AccessToken { get; set; } = "";
    public string? RefreshToken { get; set; }
    public string? IdToken { get; set; }
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SubscriptionTokenSecret))]
internal sealed partial class SubscriptionSecretJsonContext : JsonSerializerContext;

/// <summary>PKCE (RFC 7636 S256) and cryptographically random state helpers.</summary>
public static class OAuthPkce
{
    private const string Unreserved = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~";

    public static (string Verifier, string Challenge) Create()
    {
        var bytes = RandomNumberGenerator.GetBytes(64);
        var sb = new StringBuilder(64);
        foreach (var b in bytes)
        {
            sb.Append(Unreserved[b % Unreserved.Length]);
        }

        var verifier = sb.ToString();
        return (verifier, ComputeChallenge(verifier));
    }

    public static string ComputeChallenge(string verifier)
    {
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static string NewState() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

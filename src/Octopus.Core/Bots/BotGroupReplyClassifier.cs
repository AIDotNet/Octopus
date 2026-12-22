using System.Text.RegularExpressions;

namespace Octopus.Core.Bots;

/// <summary>
/// Conservative classifier that distinguishes short, unambiguous provider/API failure replies
/// (e.g. region restrictions, quota/rate limits, HTTP 401/403/429/5xx errors) from successful task output
/// so group handoff turns do not report a provider outage as <see cref="BotGroupTurnStatus.Completed"/> (#426).
/// </summary>
public static partial class BotGroupReplyClassifier
{
    private const int MaxErrorOnlyReplyLength = 420;

    /// <summary>
    /// Returns a concise error summary when <paramref name="reply"/> is a short, error-only provider failure;
    /// otherwise returns <c>null</c> so normal work replies are never misclassified.
    /// </summary>
    public static string? TryExtractProviderError(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply))
        {
            return null;
        }

        var trimmed = reply.Trim();
        if (trimmed.Length > MaxErrorOnlyReplyLength || trimmed.Contains("```", StringComparison.Ordinal))
        {
            return null;
        }

        if (!ProviderErrorRegex().IsMatch(trimmed))
        {
            return null;
        }

        var firstLine = trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? trimmed;
        return firstLine.Length > 200 ? firstLine[..200] + "…" : firstLine;
    }

    [GeneratedRegex(
        @"(?i)(\b(?:region\s+(?:is\s+)?not\s+supported|unsupported\s+region|not\s+available\s+in\s+your\s+(?:country|region)|country,\s*region,\s*or\s*territory\s+not\s+supported|insufficient_quota|rate[\s_-]?limit(?:\s+exceeded|\s+reached)?|quota\s+exceeded|invalid_api_key|authentication\s+failed|unauthorized\s+access)\b|(?:\b(?:api|http|provider|request|upstream)\s*(?:error|failed(?:\s+with)?)\b.*?\b(?:401|403|429|500|502|503|504)\b)|(?:\b(?:401|403|429|502|503)\b.*?\b(?:forbidden|unauthorized|too\s+many\s+requests|bad\s+gateway|service\s+unavailable|region)\b)|(?:地区限制|不支持当前地区|所在地区不可用|额度不足|配额已用尽|请求频率超限))",
        RegexOptions.CultureInvariant)]
    private static partial Regex ProviderErrorRegex();
}

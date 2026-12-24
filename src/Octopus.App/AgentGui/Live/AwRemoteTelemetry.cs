using System.Globalization;
using Octopus.App.Activity;
using Octopus.Remote.Protocol;

namespace Octopus.App.AgentGui.Live;

/// <summary>Shows the telemetry a remote host reports in the composer's telemetry card, as a local session does (#487).</summary>
internal static class AwRemoteTelemetry
{
    public static void Apply(AwComposerState composer, AcpTelemetryMessage telemetry)
    {
        if (telemetry.CurrentTps is > 0)
        {
            composer.TelemetrySpeedText = Speed(telemetry.CurrentTps);
        }

        // The host reports the whole session each time, so a value it leaves out is cleared here.
        var cached = Tokens(telemetry.CachedTokens);
        composer.TelemetryAverageTpsText = Speed(telemetry.AverageTps);
        composer.TelemetryCacheHitText = Percent(telemetry.CacheHitRate);
        composer.TelemetrySessionCacheHitText = Percent(telemetry.SessionCacheHitRate);
        composer.TelemetryCacheReadText = cached;
        composer.CacheUsageText = cached.Length > 0 ? $"Cache {cached}" : string.Empty;
        composer.TelemetryInputTokensText = Tokens(telemetry.InputTokens);
        composer.TelemetryOutputTokensText = Tokens(telemetry.OutputTokens);
        composer.TelemetryThoughtTokensText = Tokens(telemetry.ThoughtTokens);
        composer.TelemetryLastDurationText = telemetry.LastTurnDurationSeconds is > 0 and { } seconds
            ? string.Create(CultureInfo.InvariantCulture, $"{seconds:0.#}s")
            : string.Empty;
        composer.TelemetrySessionCostText = telemetry.CostAmount is > 0 and { } cost
            ? string.Create(CultureInfo.InvariantCulture, $"{(string.IsNullOrWhiteSpace(telemetry.CostCurrency) ? "USD" : telemetry.CostCurrency)} {cost:0.####}")
            : string.Empty;
    }

    /// <summary>What plugins get for a remote session. The wire has no figures for the last turn alone, so those stay zero.</summary>
    public static SessionTelemetrySnapshot ToSnapshot(string itemId, AwAgentGuiTabState session, AcpTelemetryMessage telemetry) => new(
        itemId,
        session.AgentId,
        string.IsNullOrWhiteSpace(telemetry.AgentName) ? session.AgentName : telemetry.AgentName,
        telemetry.ModelId,
        telemetry.IsStreaming,
        telemetry.CurrentTps ?? 0,
        telemetry.AverageTps ?? 0,
        telemetry.IsTpsEstimated,
        telemetry.CacheHitRate,
        telemetry.SessionCacheHitRate,
        LastInputTokens: 0,
        LastOutputTokens: 0,
        LastThoughtTokens: 0,
        LastCachedReadTokens: 0,
        LastCachedWriteTokens: 0,
        LastTotalTokens: 0,
        telemetry.LastTurnDurationSeconds ?? 0,
        telemetry.InputTokens,
        telemetry.OutputTokens,
        telemetry.ThoughtTokens,
        telemetry.CachedTokens,
        TotalCachedWriteTokens: 0,
        telemetry.TotalTokens,
        telemetry.TurnCount,
        telemetry.ContextUsed ?? 0,
        telemetry.ContextSize ?? 0,
        (double?)telemetry.CostAmount,
        telemetry.CostCurrency,
        DateTimeOffset.UtcNow);

    private static string Speed(double? tps) =>
        tps is > 0 and { } value ? string.Create(CultureInfo.InvariantCulture, $"{value:0.#} tok/s") : string.Empty;

    /// <summary>The wire carries rates as fractions.</summary>
    private static string Percent(double? rate) =>
        rate is > 0 and { } value ? string.Create(CultureInfo.InvariantCulture, $"{value * 100.0:0.#}%") : string.Empty;

    private static string Tokens(long count) => count > 0 ? AwAgentTurnBridge.FormatTokenCount(count) : string.Empty;
}

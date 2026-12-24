using System.Globalization;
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

    private static string Speed(double? tps) =>
        tps is > 0 and { } value ? string.Create(CultureInfo.InvariantCulture, $"{value:0.#} tok/s") : string.Empty;

    /// <summary>The wire carries rates as fractions.</summary>
    private static string Percent(double? rate) =>
        rate is > 0 and { } value ? string.Create(CultureInfo.InvariantCulture, $"{value * 100.0:0.#}%") : string.Empty;

    private static string Tokens(long count) => count > 0 ? AwAgentTurnBridge.FormatTokenCount(count) : string.Empty;
}

using System.Globalization;
using Octopus.App.Activity;
using Octopus.App.Localization;
using Octopus.Remote.Protocol;

namespace Octopus.App.AgentGui.Live;

/// <summary>Shows the telemetry a remote host reports in the composer's telemetry card, as a local session does (#487).</summary>
internal static class AwRemoteTelemetry
{
    public static void Apply(AwAgentGuiTabState session, AcpTelemetryMessage telemetry)
    {
        if (telemetry.ContextSize is > 0 && telemetry.ContextUsed is >= 0)
        {
            var percent = Math.Clamp((double)telemetry.ContextUsed.Value / telemetry.ContextSize.Value * 100.0, 0.0, 100.0);
            session.ContextUsedTokens = telemetry.ContextUsed.Value;
            session.ContextWindowTokens = telemetry.ContextSize.Value;
            session.ContextUsagePercent = percent;
            session.ContextUsageLabel = string.Create(
                CultureInfo.InvariantCulture,
                $"{telemetry.ContextUsed.Value / 1000.0:0.#}k / {telemetry.ContextSize.Value / 1000.0:0.#}k");
        }
        else if (telemetry.ContextUsed is > 0)
        {
            session.ContextUsedTokens = telemetry.ContextUsed.Value;
            session.ContextWindowTokens = 0;
            session.ContextUsagePercent = 0;
            session.ContextUsageLabel = AwAgentTurnBridge.FormatTokenCount(telemetry.ContextUsed.Value);
        }
        else if (IsEmptyReset(telemetry))
        {
            session.ContextUsedTokens = 0;
            session.ContextWindowTokens = 0;
            session.ContextUsagePercent = 0;
            session.ContextUsageLabel = string.Empty;
        }

        session.SessionInputTokens = telemetry.InputTokens;
        session.SessionOutputTokens = telemetry.OutputTokens;
        session.SessionCacheReadTokens = telemetry.CachedTokens;
        session.SessionTotalTokens = telemetry.TotalTokens;
        session.SessionTurnCount = telemetry.TurnCount;
        session.SessionToolCallCount = telemetry.ToolCalls;
        if (telemetry.CostAmount is > 0)
        {
            session.SessionCostAmount = (double)telemetry.CostAmount.Value;
            if (!string.IsNullOrWhiteSpace(telemetry.CostCurrency))
            {
                session.SessionCostCurrency = telemetry.CostCurrency;
            }
        }
        else if (IsEmptyReset(telemetry))
        {
            session.SessionCostAmount = 0;
        }

        Apply(session.Composer, telemetry);
    }

    public static void Apply(AwComposerState composer, AcpTelemetryMessage telemetry)
    {
        if (telemetry.CurrentTps is > 0)
        {
            composer.TelemetrySpeedText = Speed(telemetry.CurrentTps, telemetry.IsTpsEstimated);
        }
        else if (IsEmptyReset(telemetry))
        {
            composer.TelemetrySpeedText = string.Empty;
        }

        composer.TelemetryStatusText = telemetry.IsStreaming
            ? string.Empty
            : telemetry.TurnCount switch
            {
                1 => AppLangResources.Get(AppLangResourceKind.AgentGuiTelemetryStatusTurnSingular),
                > 1 => AppLangResources.Format(AppLangResourceKind.AgentGuiTelemetryStatusTurns, telemetry.TurnCount),
                _ => string.Empty,
            };

        // The host reports the whole session each time, so a value it leaves out is cleared here.
        var cached = Tokens(telemetry.CachedTokens);
        composer.TelemetryAverageTpsText = Speed(telemetry.AverageTps, estimated: false);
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
        string.IsNullOrWhiteSpace(telemetry.ModelId) ? session.Composer.SelectedModelId : telemetry.ModelId,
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

    private static bool IsEmptyReset(AcpTelemetryMessage telemetry) =>
        telemetry.TurnCount == 0
        && !telemetry.IsStreaming
        && telemetry.TotalTokens == 0
        && telemetry.InputTokens == 0
        && telemetry.OutputTokens == 0
        && telemetry.CurrentTps is not > 0
        && telemetry.ContextUsed is not > 0
        && telemetry.ContextSize is not > 0
        && telemetry.CostAmount is not > 0;

    private static string Speed(double? tps, bool estimated) =>
        tps is > 0 and { } value
            ? string.Create(CultureInfo.InvariantCulture, $"{(estimated ? "~" : string.Empty)}{value:0.#} tok/s")
            : string.Empty;

    /// <summary>The wire carries rates as fractions.</summary>
    private static string Percent(double? rate) =>
        rate is > 0 and { } value ? string.Create(CultureInfo.InvariantCulture, $"{value * 100.0:0.#}%") : string.Empty;

    private static string Tokens(long count) => count > 0 ? AwAgentTurnBridge.FormatTokenCount(count) : string.Empty;
}

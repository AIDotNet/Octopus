using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Activity;
using Octopus.App.Localization;

namespace Octopus.App.AgentGui;

/// <summary>Formatted telemetry breakdown shown inside the composer footer hover card.</summary>
public sealed record ComposerFooterTelemetryDetails(
    string HeaderSubtitle,
    bool HasHeaderSubtitle,
    string StatusBadgeText,
    bool HasStatusBadge,
    bool IsStreaming,
    string CurrentTpsText,
    bool HasCurrentTps,
    string AverageTpsText,
    bool HasAverageTps,
    string CacheHitRateText,
    double CacheHitRatePercent,
    bool HasCacheHitRate,
    bool IsHighCacheHit,
    string SessionCacheHitRateText,
    bool HasSessionCacheHitRate,
    bool HasSpeedOrCacheSection,
    string TotalTokensText,
    bool HasTotalTokens,
    string InputTokensText,
    string CacheReadTokensText,
    bool HasCacheReadTokens,
    string CacheWriteTokensText,
    bool HasCacheWriteTokens,
    string OutputTokensText,
    string ThoughtTokensText,
    bool HasThoughtTokens,
    bool HasTokenRows,
    string LastTurnDurationText,
    bool HasLastTurnDuration,
    bool HasTokenSection,
    string ContextUsageText,
    double ContextUsagePercent,
    string ContextUsagePercentText,
    bool HasContextWindow,
    string CostText,
    bool HasCost,
    bool HasContextOrCostSection);

public sealed partial class AgentGuiTabViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasComposerFooterTelemetry))]
    public partial string ComposerFooterTelemetryText { get; private set; } = "";

    [ObservableProperty]
    public partial bool IsComposerFooterStreaming { get; private set; }

    [ObservableProperty]
    public partial string ComposerFooterTelemetryTooltip { get; private set; } = "";

    [ObservableProperty]
    public partial ComposerFooterTelemetryDetails? ComposerFooterTelemetryDetails { get; private set; }

    public bool HasComposerFooterTelemetry => !string.IsNullOrWhiteSpace(ComposerFooterTelemetryText);
    public string ComposerFooterShortcutHint => OperatingSystem.IsMacOS()
        ? AppLangResources.Get(AppLangResourceKind.AgentGuiComposerFooterShortcutsMac)
        : AppLangResources.Get(AppLangResourceKind.AgentGuiComposerFooterShortcutsOther);

    private void OnSessionTelemetryChanged(object? sender, SessionTelemetrySnapshot? snapshot)
    {
        if (_disposed) return;
        // Telemetry fires at 4 Hz for whichever tab is streaming; ignore snapshots belonging to other tabs.
        if (snapshot is not null && !string.Equals(snapshot.ItemId, _item.Id, StringComparison.Ordinal)) return;
        SetUi(RefreshComposerFooterTelemetry);
    }

    private void RefreshComposerFooterTelemetry()
    {
        if (_disposed || _telemetry is null) return;
        var snap = _telemetry.Get(_item.Id);
        if (snap is null)
        {
            ComposerFooterTelemetryText = "";
            IsComposerFooterStreaming = false;
            ComposerFooterTelemetryTooltip = "";
            ComposerFooterTelemetryDetails = null;
            return;
        }

        List<string> parts = [with(capacity: 2)];
        var currentTps = FormatTelemetryTps(snap.CurrentTps, snap.IsTpsEstimated);
        if (currentTps is not null)
        {
            parts.Add(currentTps);
        }
        else if (snap.IsStreaming)
        {
            parts.Add(AppLangResources.Get(AppLangResourceKind.AgentGuiComposerFooterStreaming));
        }

        if (snap.CacheHitRate is { } cacheRate && double.IsFinite(cacheRate))
        {
            var pct = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(Math.Clamp(cacheRate * 100.0, 0.0, 100.0), MidpointRounding.AwayFromZero):0}%");
            parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiComposerFooterCache, pct));
        }

        var text = parts.Count > 0 ? string.Join(" · ", parts) : "";
        ComposerFooterTelemetryText = text;
        IsComposerFooterStreaming = snap.IsStreaming;
        if (string.IsNullOrEmpty(text))
        {
            ComposerFooterTelemetryTooltip = "";
            ComposerFooterTelemetryDetails = null;
            return;
        }

        var details = BuildComposerFooterTelemetryDetails(snap, currentTps);
        ComposerFooterTelemetryDetails = details;
        ComposerFooterTelemetryTooltip = BuildComposerFooterTelemetryTooltip(snap, details);
    }

    private static ComposerFooterTelemetryDetails BuildComposerFooterTelemetryDetails(
        SessionTelemetrySnapshot snap,
        string? currentTps)
    {
        List<string> subtitleParts = [with(capacity: 2)];
        if (!string.IsNullOrWhiteSpace(snap.AgentName)) subtitleParts.Add(snap.AgentName);
        if (!string.IsNullOrWhiteSpace(snap.ModelId)) subtitleParts.Add(snap.ModelId);
        var headerSubtitle = string.Join(" · ", subtitleParts);

        string statusBadge;
        if (snap.IsStreaming)
        {
            statusBadge = AppLangResources.Get(AppLangResourceKind.AgentGuiTelemetryStatusStreaming);
        }
        else if (snap.TurnCount == 1)
        {
            statusBadge = AppLangResources.Get(AppLangResourceKind.AgentGuiTelemetryStatusTurnSingular);
        }
        else if (snap.TurnCount > 1)
        {
            statusBadge = AppLangResources.Format(AppLangResourceKind.AgentGuiTelemetryStatusTurns, snap.TurnCount);
        }
        else
        {
            statusBadge = "";
        }

        var hasCurrentTps = currentTps is not null;
        var currentTpsText = currentTps ?? "--";

        var avgTps = (snap.TurnCount > 1 || (snap.IsStreaming && snap.TurnCount >= 1 && snap.TotalOutputTokens > 0))
            ? FormatTelemetryTps(snap.AverageTps, estimated: false)
            : null;

        var hasCacheHitRate = snap.CacheHitRate is { } cr && double.IsFinite(cr);
        var cachePct = hasCacheHitRate ? Math.Clamp(snap.CacheHitRate!.Value * 100.0, 0.0, 100.0) : 0.0;
        var cacheHitRateText = hasCacheHitRate
            ? string.Create(CultureInfo.InvariantCulture, $"{Math.Round(cachePct, MidpointRounding.AwayFromZero):0}%")
            : "";

        var hasSessionCacheHitRate = snap.TurnCount > 1 && snap.SessionCacheHitRate is { } scr && double.IsFinite(scr);
        var sessionCacheHitRateText = hasSessionCacheHitRate
            ? string.Create(CultureInfo.InvariantCulture, $"{Math.Round(Math.Clamp(snap.SessionCacheHitRate!.Value * 100.0, 0.0, 100.0), MidpointRounding.AwayFromZero):0}%")
            : "";

        var hasSpeedOrCacheSection = hasCurrentTps || avgTps is not null || hasCacheHitRate || hasSessionCacheHitRate;

        var hasTotalTokens = snap.TotalTokens > 0;
        var totalTokensText = hasTotalTokens ? FormatTelemetryCompactCount(snap.TotalTokens) : "";
        var hasTokenRows = snap.TotalTokens > 0
            || snap.LastTotalTokens > 0
            || snap.TotalInputTokens > 0
            || snap.TotalOutputTokens > 0
            || snap.TotalCachedReadTokens > 0
            || snap.TotalCachedWriteTokens > 0
            || snap.TotalThoughtTokens > 0;

        var inputTokensText = $"{FormatTelemetryCompactCount(snap.TotalInputTokens)} / {FormatTelemetryCompactCount(snap.LastInputTokens)}";
        var cacheReadTokensText = $"{FormatTelemetryCompactCount(snap.TotalCachedReadTokens)} / {FormatTelemetryCompactCount(snap.LastCachedReadTokens)}";
        var hasCacheReadTokens = snap.TotalCachedReadTokens > 0 || snap.LastCachedReadTokens > 0;
        var cacheWriteTokensText = $"{FormatTelemetryCompactCount(snap.TotalCachedWriteTokens)} / {FormatTelemetryCompactCount(snap.LastCachedWriteTokens)}";
        var hasCacheWriteTokens = snap.TotalCachedWriteTokens > 0 || snap.LastCachedWriteTokens > 0;
        var outputTokensText = $"{FormatTelemetryCompactCount(snap.TotalOutputTokens)} / {FormatTelemetryCompactCount(snap.LastOutputTokens)}";
        var thoughtTokensText = $"{FormatTelemetryCompactCount(snap.TotalThoughtTokens)} / {FormatTelemetryCompactCount(snap.LastThoughtTokens)}";
        var hasThoughtTokens = snap.TotalThoughtTokens > 0 || snap.LastThoughtTokens > 0;

        var hasLastTurnDuration = double.IsFinite(snap.LastTurnDurationSeconds) && snap.LastTurnDurationSeconds > 0;
        var lastTurnDurationText = hasLastTurnDuration
            ? string.Create(CultureInfo.InvariantCulture, $"{snap.LastTurnDurationSeconds:0.00}s")
            : "";

        var hasTokenSection = hasTokenRows || hasLastTurnDuration;

        var hasContextWindow = snap.ContextSize > 0;
        var contextPercent = hasContextWindow
            ? Math.Clamp((double)snap.ContextUsed / snap.ContextSize * 100.0, 0.0, 100.0)
            : 0.0;
        var contextUsageText = hasContextWindow
            ? $"{FormatTelemetryCompactCount(snap.ContextUsed)} / {FormatTelemetryCompactCount(snap.ContextSize)}"
            : "";
        var contextPercentText = hasContextWindow
            ? string.Create(CultureInfo.InvariantCulture, $"{Math.Round(contextPercent, MidpointRounding.AwayFromZero):0}%")
            : "";

        var hasCost = snap.CostAmount is { } cost && double.IsFinite(cost) && cost > 0;
        var costText = hasCost ? FormatTelemetryCost(snap.CostAmount!.Value, snap.CostCurrency) : "";

        return new ComposerFooterTelemetryDetails(
            HeaderSubtitle: headerSubtitle,
            HasHeaderSubtitle: !string.IsNullOrEmpty(headerSubtitle),
            StatusBadgeText: statusBadge,
            HasStatusBadge: !string.IsNullOrEmpty(statusBadge),
            IsStreaming: snap.IsStreaming,
            CurrentTpsText: currentTpsText,
            HasCurrentTps: hasCurrentTps,
            AverageTpsText: avgTps ?? "",
            HasAverageTps: avgTps is not null,
            CacheHitRateText: cacheHitRateText,
            CacheHitRatePercent: cachePct,
            HasCacheHitRate: hasCacheHitRate,
            IsHighCacheHit: hasCacheHitRate && cachePct >= 70.0,
            SessionCacheHitRateText: sessionCacheHitRateText,
            HasSessionCacheHitRate: hasSessionCacheHitRate,
            HasSpeedOrCacheSection: hasSpeedOrCacheSection,
            TotalTokensText: totalTokensText,
            HasTotalTokens: hasTotalTokens,
            InputTokensText: inputTokensText,
            CacheReadTokensText: cacheReadTokensText,
            HasCacheReadTokens: hasCacheReadTokens,
            CacheWriteTokensText: cacheWriteTokensText,
            HasCacheWriteTokens: hasCacheWriteTokens,
            OutputTokensText: outputTokensText,
            ThoughtTokensText: thoughtTokensText,
            HasThoughtTokens: hasThoughtTokens,
            HasTokenRows: hasTokenRows,
            LastTurnDurationText: lastTurnDurationText,
            HasLastTurnDuration: hasLastTurnDuration,
            HasTokenSection: hasTokenSection,
            ContextUsageText: contextUsageText,
            ContextUsagePercent: contextPercent,
            ContextUsagePercentText: contextPercentText,
            HasContextWindow: hasContextWindow,
            CostText: costText,
            HasCost: hasCost,
            HasContextOrCostSection: hasContextWindow || hasCost);
    }

    private static string BuildComposerFooterTelemetryTooltip(
        SessionTelemetrySnapshot snap,
        ComposerFooterTelemetryDetails details)
    {
        List<string> lines = [with(capacity: 6)];
        if (details.HasHeaderSubtitle)
        {
            lines.Add(details.HeaderSubtitle);
        }

        if (details.HasCurrentTps)
        {
            var avgSuffix = details.HasAverageTps
                ? $" ({AppLangResources.Get(AppLangResourceKind.AgentGuiTelemetryAverageTps)}: {details.AverageTpsText})"
                : "";
            lines.Add($"{AppLangResources.Get(AppLangResourceKind.AgentGuiTelemetryCurrentTps)}: {details.CurrentTpsText}{avgSuffix}");
        }

        if (details.HasCacheHitRate)
        {
            var sessSuffix = details.HasSessionCacheHitRate
                ? $" ({AppLangResources.Get(AppLangResourceKind.AgentGuiTelemetrySessionCacheHit)}: {details.SessionCacheHitRateText})"
                : "";
            lines.Add($"{AppLangResources.Get(AppLangResourceKind.AgentGuiTelemetryCacheHit)}: {details.CacheHitRateText}{sessSuffix}");
        }

        if (details.HasTotalTokens)
        {
            lines.Add(
                $"{AppLangResources.Get(AppLangResourceKind.AgentGuiUsageDetailsTokens)}: {details.TotalTokensText} " +
                $"({AppLangResources.Get(AppLangResourceKind.AgentGuiTelemetryInput)} {FormatTelemetryCompactCount(snap.TotalInputTokens)} / " +
                $"{AppLangResources.Get(AppLangResourceKind.AgentGuiTelemetryCacheRead)} {FormatTelemetryCompactCount(snap.TotalCachedReadTokens)} / " +
                $"{AppLangResources.Get(AppLangResourceKind.AgentGuiTelemetryOutput)} {FormatTelemetryCompactCount(snap.TotalOutputTokens)})");
        }

        if (details.HasContextWindow)
        {
            lines.Add($"{AppLangResources.Get(AppLangResourceKind.AgentGuiTelemetryContextWindow)}: {details.ContextUsageText} ({details.ContextUsagePercentText})");
        }

        if (details.HasCost)
        {
            lines.Add($"{AppLangResources.Get(AppLangResourceKind.AgentGuiTelemetrySessionCost)}: {details.CostText}");
        }

        return string.Join('\n', lines);
    }

    private static string? FormatTelemetryTps(double tps, bool estimated)
    {
        if (!double.IsFinite(tps) || tps <= 0) return null;
        var num = tps >= 100
            ? tps.ToString("0", CultureInfo.InvariantCulture)
            : tps.ToString("0.0", CultureInfo.InvariantCulture);
        return $"{(estimated ? "~" : "")}{num} tok/s";
    }

    private static string FormatTelemetryCompactCount(long value)
    {
        if (value < 0) value = 0;
        if (value >= 1_000_000) return string.Create(CultureInfo.InvariantCulture, $"{value / 1_000_000.0:0.00}M");
        if (value >= 10_000) return string.Create(CultureInfo.InvariantCulture, $"{value / 1_000.0:0.0}k");
        if (value >= 1_000) return string.Create(CultureInfo.InvariantCulture, $"{value / 1_000.0:0.00}k");
        return value.ToString(CultureInfo.InvariantCulture);
    }

    private static string FormatTelemetryCost(double amount, string? currency)
    {
        var cur = string.IsNullOrWhiteSpace(currency) ? "USD" : currency.Trim();
        return string.Equals(cur, "USD", StringComparison.OrdinalIgnoreCase)
            ? string.Create(CultureInfo.InvariantCulture, $"${amount:0.0000}")
            : string.Create(CultureInfo.InvariantCulture, $"{cur} {amount:0.0000}");
    }
}

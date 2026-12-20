using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Acp.Process;
using Octopus.Agents;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Storage;
using Octopus.Terminal;
using TKCode.Arc.Localization;

namespace Octopus.App.Settings.Agents;

public sealed partial class AgentCliUpdates : ObservableObject, IDisposable
{
    public const string LocalSettingsSection = "local-agent-updates";

    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(1);
    private readonly IAgentCatalog _catalog;
    private readonly IAgentScanner _scanner;
    private readonly IAgentInstaller _installer;
    private readonly ISettingsStore _settings;
    private readonly IDialogService? _dialogs;
    private readonly AcpAdapterInstaller? _adapter;
    private readonly InstallFlow _flow;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, PendingOffer> _offers = new(StringComparer.Ordinal);
    private readonly HashSet<OfferKey> _dismissed = [];
    private readonly Dictionary<string, UpgradeOutcome> _outcomes = new(StringComparer.Ordinal);
    private ITimer? _timer;
    private CancellationTokenSource? _automaticCheck;
    private DateTimeOffset? _nextCheck;
    private bool _visible;
    private bool _hasChecked;
    private bool _disposed;
    private InstallIdentity? _updating;
    private BatchResult? _batch;

    public AgentCliUpdates(
        IAgentCatalog catalog, IAgentScanner scanner, IAgentInstaller installer, ISettingsStore settings,
        IDialogService? dialogs = null, ITerminalLaunchPlanner? launchPlanner = null, AcpAdapterInstaller? adapter = null,
        TimeProvider? clock = null)
    {
        _catalog = catalog;
        _scanner = scanner;
        _installer = installer;
        _settings = settings;
        _dialogs = dialogs;
        _adapter = adapter;
        _clock = clock ?? TimeProvider.System;
        _flow = new InstallFlow(installer, dialogs, launchPlanner, settings);
        _scanner.Changed += OnInputsChanged;
        _catalog.Changed += OnInputsChanged;
        _settings.Changed += OnInputsChanged;
        ArcLanguage.Changed += OnLanguageChanged;
    }

    [ObservableProperty]
    private bool _isChecking;

    [ObservableProperty]
    private bool _isUpdating;

    public bool HasOffers => _offers.Count > 0;
    public bool CanBatchUpdate => CanUpdateAll();
    public bool ShowNotice => _visible && _offers.Values.Any(offer => !_dismissed.Contains(offer.Key));
    public string OffersText => AppLangResources.Format(AppLangResourceKind.AgentCliUpdateCount, _offers.Count);

    public string StatusText
    {
        get
        {
            if (IsChecking) return AppLangResources.Get(AppLangResourceKind.AgentCliUpdateChecking);
            if (_updating is { } updating)
            {
                return AppLangResources.Format(AppLangResourceKind.AgentCliUpdateProgress, updating.Definition.Name);
            }
            if (_batch is { } batch)
            {
                return AppLangResources.Format(AppLangResourceKind.AgentCliUpdateSummary, batch.Succeeded, batch.Failed);
            }
            return _hasChecked ? OffersText : "";
        }
    }

    internal event EventHandler? StateChanged;

    internal AgentUpgradeOffer? GetOffer(AgentDefinition definition, AgentInstallation? installation) =>
        installation is not null && IsLaunchTarget(definition.Id, installation)
        && _offers.GetValueOrDefault(definition.Id) is { } pending
        && pending.Identity == InstallIdentity.Capture(definition, installation) ? pending.Offer : null;

    internal AgentUpgradeAttempt? GetOutcome(string id) => _outcomes.TryGetValue(id, out var outcome)
        && outcome.Identity == CurrentIdentity(id) ? outcome.Attempt : null;

    internal bool IsRunning(string id) => _updating?.Definition.Id == id;

    internal void SetWindowVisible(bool value)
    {
        if (_disposed || _visible == value) return;
        _visible = value;
        if (_visible) _nextCheck ??= _clock.GetUtcNow() + StartupDelay;
        else _automaticCheck?.Cancel();
        Schedule();
        Notify();
    }

    private bool CanCheck() => !_disposed && !IsChecking && !IsUpdating;

    [RelayCommand(CanExecute = nameof(CanCheck))]
    private Task CheckAsync() => RunCheckAsync(_lifetime.Token);

    private async Task RunCheckAsync(CancellationToken cancellationToken)
    {
        if (!CanCheck()) return;
        IsChecking = true;
        Notify();
        try
        {
            var candidates = _catalog.Definitions.Select(definition => CurrentIdentity(definition.Id)).OfType<InstallIdentity>().ToArray();
            var results = await Task.Run(async () =>
            {
                var offers = new PendingOffer?[candidates.Length];
                await Parallel.ForEachAsync(Enumerable.Range(0, candidates.Length),
                    new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
                    async (i, ct) =>
                    {
                        var identity = candidates[i];
                        try
                        {
                            var offer = await _installer.CheckForUpgradeAsync(identity.Definition, identity.Installation(), ct).ConfigureAwait(false);
                            if (offer is not null) offers[i] = new PendingOffer(identity, offer);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                        {
                            System.Diagnostics.Trace.TraceWarning("Agent CLI update check failed for {0} ({1}).", identity.Definition.Id, ex.GetType().Name);
                        }
                    }).ConfigureAwait(false);
                return offers;
            }, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            _hasChecked = true;
            _batch = null;
            RemoveStaleOffers();
            _offers.Clear();
            foreach (var pending in results.OfType<PendingOffer>())
            {
                if (CurrentIdentity(pending.Identity.Definition.Id) == pending.Identity)
                {
                    _offers[pending.Identity.Definition.Id] = pending;
                }
            }
            _nextCheck = _clock.GetUtcNow() + CheckInterval;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A hidden window resumes the same due check when it returns.
        }
        finally
        {
            IsChecking = false;
            Notify();
            Schedule();
        }
    }

    [RelayCommand]
    private void DismissNotice()
    {
        foreach (var offer in _offers.Values)
        {
            _dismissed.Add(offer.Key);
        }
        Notify();
    }

    private bool CanUpdateAll() => CanCheck() && _dialogs is not null && _offers.Values.Any(IsBatchEligible);

    private bool IsBatchEligible(PendingOffer item) =>
        item.Offer.Plan is { IsScript: false, Elevation: InstallElevation.None }
        && GetOutcome(item.Identity.Definition.Id)?.NeedsAdmin != true;

    [RelayCommand(CanExecute = nameof(CanUpdateAll))]
    private async Task UpdateAllAsync()
    {
        if (!CanUpdateAll() || _dialogs is null) return;
        var review = _offers.Values.Where(IsBatchEligible).OrderBy(o => o.Identity.Definition.Name, StringComparer.CurrentCulture).ToArray();
        IsUpdating = true;
        Notify();
        try
        {
            var commands = string.Join("\n\n", review.Select(item =>
                $"{item.Identity.Definition.Name.ReplaceLineEndings(" ")}  {item.Identity.Version} → {item.Offer.AvailableVersion}\n{item.Offer.Plan.CommandLine}"));
            var description = AppLangResources.Format(AppLangResourceKind.AgentCliUpdateReview, commands);
            if (!await _dialogs.ConfirmLongTextAsync(AppLangResources.Get(AppLangResourceKind.AgentCliUpdateAll),
                    description, AppLangResources.Get(AppLangResourceKind.AgentCliUpdateAll)))
            {
                return;
            }
            var succeeded = 0;
            var failed = 0;
            foreach (var entry in review)
            {
                if (_disposed) break;
                var result = await ExecuteAsync(entry.Identity, entry.Offer.Plan, entry.Offer.AvailableVersion, asAdmin: false, reviewed: true);
                if (result.Succeeded) succeeded++;
                else if (!result.Cancelled) failed++;
                _batch = new BatchResult(succeeded, failed);
                Notify();
            }
        }
        finally
        {
            FinishUpdate();
        }
    }

    internal async Task UpdateOneAsync(AgentDefinition definition, AgentInstallation installation, AgentInstallPlan manualPlan)
    {
        if (!CanCheck()) return;
        var identity = InstallIdentity.Capture(definition, installation);
        if (identity != CurrentIdentity(definition.Id)) return;
        var offer = GetOffer(definition, installation);
        var asAdmin = GetOutcome(definition.Id)?.NeedsAdmin == true;
        IsUpdating = true;
        Notify();
        try
        {
            _ = await ExecuteAsync(identity, offer?.Plan ?? manualPlan, offer?.AvailableVersion, asAdmin, reviewed: false);
        }
        finally
        {
            FinishUpdate();
        }
    }

    private async Task<AgentUpgradeAttempt> ExecuteAsync(
        InstallIdentity identity, AgentInstallPlan plan, string? target, bool asAdmin, bool reviewed)
    {
        var definition = identity.Definition;
        _updating = identity;
        Notify();
        var usesAdapter = string.Equals(definition.Acp?.Mode, "adapter", StringComparison.OrdinalIgnoreCase);
        var result = await _flow.UpgradeAgentAsync(
            definition.Id, definition.Name, identity.Version, plan, asAdmin, usesAdapter, _scanner,
            clearAdapterCache: usesAdapter && _adapter is not null ? () => _adapter.ClearCachedAdapter(definition.Id) : null,
            expectedPath: identity.Path, targetVersion: target, reviewed: reviewed,
            validate: () => RevalidateAsync(identity, plan, target, _lifetime.Token),
            cancellationToken: _lifetime.Token);

        if (!result.Cancelled && !reviewed) _batch = null;
        if (!result.Cancelled && CurrentIdentity(definition.Id) is { } updated
            && updated.Path == identity.Path && updated.Definition == identity.Definition && updated.Recipe == identity.Recipe)
        {
            _outcomes[definition.Id] = new UpgradeOutcome(updated, result);
            if (!result.Succeeded && target is not null
                && AgentUpgradePlanner.IsNewerVersion(identity.Version, result.NewVersion)
                && AgentUpgradePlanner.IsNewerVersion(result.NewVersion, target))
            {
                _offers[definition.Id] = new PendingOffer(updated, new AgentUpgradeOffer(plan, target));
            }
        }
        RemoveStaleOffers();
        return result;
    }

    private async Task<bool> RevalidateAsync(InstallIdentity identity, AgentInstallPlan consent, string? target, CancellationToken cancellationToken)
    {
        var definition = identity.Definition;
        await Task.Run(() => _scanner.ScanForUpgradeAsync(definition.Id, cancellationToken), cancellationToken);
        if (CurrentIdentity(definition.Id) != identity) return false;

        if (target is null)
        {
            var manual = await Task.Run(
                () => _installer.PlanUpgradeAsync(definition, identity.Installation(), cancellationToken), cancellationToken);
            return manual is not null && SamePlan(manual, consent) && CurrentIdentity(definition.Id) == identity;
        }

        var fresh = await Task.Run(
            () => _installer.CheckForUpgradeAsync(definition, identity.Installation(), cancellationToken), cancellationToken);
        if (fresh is not null && fresh.AvailableVersion == target && SamePlan(fresh.Plan, consent)
            && CurrentIdentity(definition.Id) == identity)
        {
            return true;
        }
        _offers.Remove(definition.Id);
        return false;
    }

    private static bool SamePlan(AgentInstallPlan first, AgentInstallPlan second) => first.ToolPath == second.ToolPath
        && first.Shell == second.Shell && first.Elevation == second.Elevation && first.IsScript == second.IsScript
        && first.Tool == second.Tool && first.ShellArguments.SequenceEqual(second.ShellArguments, StringComparer.Ordinal);

    private void FinishUpdate()
    {
        _updating = null;
        IsUpdating = false;
        Notify();
        Schedule();
    }

    internal bool IsLaunchTarget(string id, AgentInstallation installation) =>
        !_settings.Current.Agents.Profiles.TryGetValue(id, out var profile)
        || string.IsNullOrWhiteSpace(profile.Command)
        || AgentExecutables.IsSameExecutable(installation.Path, profile.Command);

    private InstallIdentity? CurrentIdentity(string id) =>
        _catalog.Find(id) is { } definition && _scanner.Find(id) is { } item && IsLaunchTarget(id, item)
            ? InstallIdentity.Capture(definition, item) : null;

    private void RemoveStaleOffers()
    {
        _dismissed.RemoveWhere(key => CurrentIdentity(key.Identity.Definition.Id) != key.Identity);
        foreach (var (id, outcome) in _outcomes.ToArray())
        {
            if (CurrentIdentity(id) != outcome.Identity) _outcomes.Remove(id);
        }
        foreach (var (id, entry) in _offers.ToArray())
        {
            if (CurrentIdentity(id) != entry.Identity) _offers.Remove(id);
        }
    }

    private void OnInputsChanged(object? sender, EventArgs e) => UiContext.PostToUi(() =>
    {
        if (_disposed) return;
        RemoveStaleOffers();
        Notify();
        Schedule();
    });

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => UiContext.PostToUi(Notify);

    private void Schedule()
    {
        _timer?.Dispose();
        _timer = null;
        if (!_visible || !CanCheck() || _scanner.IsScanning || _scanner.Current.ScannedAt == default || _nextCheck is not { } next) return;
        var due = next - _clock.GetUtcNow();
        _timer = _clock.CreateTimer(_ => Dispatcher.UIThread.Post(StartAutomaticCheck), null,
            due > TimeSpan.Zero ? due : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    private void StartAutomaticCheck()
    {
        if (!_visible || !CanCheck() || _scanner.IsScanning || _nextCheck > _clock.GetUtcNow() || _automaticCheck is not null) return;
        _ = RunAutomaticCheckAsync();
    }

    private async Task RunAutomaticCheckAsync()
    {
        using var visibility = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _automaticCheck = visibility;
        try
        {
            await RunCheckAsync(visibility.Token);
        }
        finally
        {
            _automaticCheck = null;
            Schedule();
        }
    }

    private void Notify()
    {
        if (_disposed) return;
        OnPropertyChanged(nameof(HasOffers));
        OnPropertyChanged(nameof(CanBatchUpdate));
        OnPropertyChanged(nameof(ShowNotice));
        OnPropertyChanged(nameof(OffersText));
        OnPropertyChanged(nameof(StatusText));
        CheckCommand.NotifyCanExecuteChanged();
        UpdateAllCommand.NotifyCanExecuteChanged();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _scanner.Changed -= OnInputsChanged;
        _catalog.Changed -= OnInputsChanged;
        _settings.Changed -= OnInputsChanged;
        ArcLanguage.Changed -= OnLanguageChanged;
        _timer?.Dispose();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private sealed record InstallIdentity(
        AgentDefinition Definition, string Path, string? RealPath, string? Version, long? Length, long? Timestamp, string Recipe)
    {
        public static InstallIdentity Capture(AgentDefinition definition, AgentInstallation installation) =>
            new(definition, installation.Path, installation.RealPath, installation.Version, installation.FileLength,
                installation.LastWriteUtcTicks, string.Join('\n', (definition.Detect?.InstallHints ?? []).Select(hint => hint.Kind + " " + hint.Command)));

        public AgentInstallation Installation() => new()
        {
            AgentId = Definition.Id,
            Path = Path,
            RealPath = RealPath,
            Version = Version,
            FileLength = Length,
            LastWriteUtcTicks = Timestamp,
        };
    }

    private sealed record PendingOffer(InstallIdentity Identity, AgentUpgradeOffer Offer)
    {
        public OfferKey Key => new(Identity, Offer.AvailableVersion, Offer.Plan.CommandLine, Offer.Plan.Elevation, Offer.Plan.ToolPath);
    }

    private sealed record OfferKey(InstallIdentity Identity, string Version, string Command, InstallElevation Elevation, string? ToolPath);
    private sealed record UpgradeOutcome(InstallIdentity Identity, AgentUpgradeAttempt Attempt);
    private sealed record BatchResult(int Succeeded, int Failed);
}

using Octopus.Acp.Process;
using Octopus.Agents;
using Octopus.App.Dialogs;
using Octopus.App.Localization;
using Octopus.App.Platform;
using Octopus.Core.Agents;
using Octopus.Storage;
using Octopus.Terminal;

namespace Octopus.App.Settings.Agents;

public sealed record AgentCliUpdateRow(string? Target, string? Message, bool IsError, bool IsRunning, bool NeedsAdmin, bool HasPlan, bool CanUpdate);

/// <summary>Owns local CLI offers for the lifetime of the workbench, including while Settings is closed.</summary>
public sealed class AgentCliUpdates : IDisposable
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(1);
    private readonly IAgentCatalog _catalog;
    private readonly IAgentScanner _scanner;
    private readonly IAgentInstaller _installer;
    private readonly ISettingsStore _settings;
    private readonly AwDialogCoordinator _dialogs;
    private readonly AwUiDispatcher _ui;
    private readonly TimeProvider _clock;
    private readonly AcpAdapterInstaller? _adapter;
    private readonly ITerminalLaunchPlanner? _planner;
    private readonly ITerminalConnectionFactory? _terminals;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, Candidate> _plans = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Outcome> _outcomes = new(StringComparer.Ordinal);
    private readonly HashSet<OfferKey> _dismissed = [];
    private CancellationTokenSource? _automatic;
    private ITimer? _timer;
    private DateTimeOffset? _due;
    private bool _visible;
    private bool _disposed;
    private bool _checked;
    private string? _running;
    private string? _missingRowError;
    private (int Succeeded, int Failed)? _batch;

    public AgentCliUpdates(
        IAgentCatalog catalog, IAgentScanner scanner, IAgentInstaller installer, ISettingsStore settings,
        AwDialogCoordinator dialogs, AwUiDispatcher ui, TimeProvider clock, AcpAdapterInstaller? adapter = null,
        ITerminalLaunchPlanner? planner = null, ITerminalConnectionFactory? terminals = null)
    {
        _catalog = catalog;
        _scanner = scanner;
        _installer = installer;
        _settings = settings;
        _dialogs = dialogs;
        _ui = ui;
        _clock = clock;
        _adapter = adapter;
        _planner = planner;
        _terminals = terminals;
        _scanner.Changed += OnInputsChanged;
        _catalog.Changed += OnInputsChanged;
        _settings.Changed += OnInputsChanged;
        AppLangResources.LanguageChanged += OnLanguageChanged;
    }

    public event EventHandler? Changed;

    public bool IsChecking { get; private set; }
    public bool IsUpdating { get; private set; }
    public bool IsBusy => IsChecking || IsUpdating || _scanner.IsScanning;
    public int Count => _plans.Values.Count(p => p.Target is not null);
    public bool ShowNotice => _visible && _plans.Values.Any(p => p.Target is not null && !_dismissed.Contains(p.Key));
    public bool CanUpdateAll => !IsBusy && _plans.Values.Any(IsEligible);
    public string OffersText => AppLangResources.Format(AppLangResourceKind.AgentCliUpdateCount, Count);

    public string StatusText
    {
        get
        {
            if (IsChecking) return AppLangResources.Get(AppLangResourceKind.AgentCliUpdateChecking);
            if (_running is { } id) return AppLangResources.Format(AppLangResourceKind.AgentCliUpdateProgress, [_catalog.Find(id)?.Name ?? id]);
            if (_batch is { } result)
            {
                return AppLangResources.Format(AppLangResourceKind.AgentCliUpdateSummary, result.Succeeded, result.Failed);
            }
            return _missingRowError ?? (_checked ? OffersText : "");
        }
    }

    public AgentCliUpdateRow? Row(string id)
    {
        var plan = _plans.GetValueOrDefault(id);
        var outcome = _outcomes.GetValueOrDefault(id);
        if (plan is null && outcome is null && id != _running) return null;
        return new(plan?.Target, outcome?.Message, outcome?.Failed == true, id == _running,
            outcome?.NeedsAdmin == true || plan?.Plan.Elevation == InstallElevation.Required, plan is not null, plan is not null && !IsBusy);
    }

    public void Dismiss()
    {
        foreach (var item in _plans.Values.Where(p => p.Target is not null)) _dismissed.Add(item.Key);
        Notify();
    }

    public void SetWindowVisible(bool visible)
    {
        if (_disposed || _visible == visible) return;
        _visible = visible;
        if (visible) _due ??= _clock.GetUtcNow() + StartupDelay;
        else _automatic?.Cancel();
        Notify();
    }

    public Task CheckAsync() => CheckAsync(automatic: false);

    private async Task CheckAsync(bool automatic)
    {
        if (_disposed || IsBusy) return;
        IsChecking = true;
        if (automatic) _automatic = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var ct = _automatic?.Token ?? _lifetime.Token;
        Notify();
        try
        {
            // The workbench may start from a populated disk cache and skip discovery. Refresh PATH
            // before querying registries, while keeping cached versions for unchanged executables.
            await Task.Run(() => _scanner.ScanAsync(ct), ct).ConfigureAwait(false);
            var candidates = await _ui.InvokeAsync(() => Task.FromResult(
                _catalog.Definitions.Select(d => Current(d.Id)).OfType<Identity>().ToArray()), ct).ConfigureAwait(false);
            var results = new Candidate?[candidates.Length];
            await Parallel.ForEachAsync(Enumerable.Range(0, candidates.Length),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (i, token) =>
                {
                    var identity = candidates[i];
                    try
                    {
                        var definition = identity.Definition;
                        var installation = identity.Installation();
                        var offer = await _installer.CheckForUpgradeAsync(definition, installation, token).ConfigureAwait(false);
                        var plan = offer?.Plan ?? await _installer.PlanUpgradeAsync(definition, installation, token).ConfigureAwait(false);
                        if (plan is not null) results[i] = new Candidate(identity, plan, offer?.AvailableVersion);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                    {
                        System.Diagnostics.Trace.TraceWarning("CLI check failed for {0} ({1}).", identity.Definition.Id, ex.GetType().Name);
                    }
                }).ConfigureAwait(false);
            await _ui.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested) return;
                InvalidateStale();
                _plans.Clear();
                foreach (var result in results.OfType<Candidate>())
                {
                    if (Current(result.Id) == result.Identity) _plans[result.Id] = result;
                }
                _batch = null;
                _missingRowError = null;
                _checked = true;
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Hiding the window leaves the check due for the next time it is shown.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceWarning("CLI scan failed ({0}).", ex.GetType().Name);
        }
        finally
        {
            await _ui.InvokeAsync(() =>
            {
                if (!ct.IsCancellationRequested) _due = _clock.GetUtcNow() + CheckInterval;
                _automatic?.Dispose();
                _automatic = null;
                IsChecking = false;
                Notify();
            }).ConfigureAwait(false);
        }
    }

    private bool IsEligible(Candidate item) => item.Target is not null
        && item.Plan is { IsScript: false, Elevation: InstallElevation.None }
        && _outcomes.GetValueOrDefault(item.Id)?.NeedsAdmin != true;

    public Task UpdateAllAsync() => CanUpdateAll
        ? RunAsync([.. _plans.Values.Where(IsEligible).OrderBy(c => c.Identity.Definition.Name, StringComparer.CurrentCulture)], batch: true)
        : Task.CompletedTask;

    public Task UpdateOneAsync(string id) => _plans.TryGetValue(id, out var plan)
        ? RunAsync([plan], batch: false) : Task.CompletedTask;

    private async Task RunAsync(Candidate[] review, bool batch)
    {
        if (_disposed || IsBusy || _dialogs.IsOpen || review.Length == 0) return;
        var ct = _lifetime.Token;
        var elevate = !batch && (review[0].Plan.Elevation == InstallElevation.Required
            || _outcomes.GetValueOrDefault(review[0].Id)?.NeedsAdmin == true);
        IsUpdating = true;
        Notify();
        try
        {
            var confirmed = batch ? ConfirmBatchAsync(review) : ConfirmOneAsync(review[0], elevate);
            if (!await confirmed.WaitAsync(ct).ConfigureAwait(false)) return;
            var succeeded = 0;
            var failed = 0;
            foreach (var entry in review)
            {
                await _ui.InvokeAsync(() =>
                {
                    _running = entry.Id;
                    _missingRowError = null;
                    _batch = null;
                    Notify();
                }, ct).ConfigureAwait(false);
                var result = await Task.Run(() => ExecuteAsync(entry, elevate, ct), ct).ConfigureAwait(false);
                await _ui.InvokeAsync(() =>
                {
                    var current = Current(entry.Id);
                    if (current != entry.Identity || result.Kind == ResultKind.Changed) _plans.Remove(entry.Id);
                    if (result.Kind == ResultKind.Cancelled) return;
                    if (current is null || current.Path != entry.Identity.Path || current.Definition != entry.Identity.Definition
                        || current.Recipe != entry.Identity.Recipe)
                    {
                        if (result.Kind == ResultKind.Verified) result = ChangedResult();
                        if (!batch) _missingRowError = result.Message;
                    }
                    else
                    {
                        _outcomes[entry.Id] = new Outcome(current, result);
                        if (result.Kind == ResultKind.BelowTarget) _plans[entry.Id] = entry with { Identity = current };
                    }
                    if (result.Kind == ResultKind.Verified) succeeded++;
                    else failed++;
                    if (batch) _batch = (succeeded, failed);
                }, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The application is closing.
        }
        finally
        {
            await _ui.InvokeAsync(() =>
            {
                _running = null;
                IsUpdating = false;
                Notify();
            }).ConfigureAwait(false);
        }
    }

    private Task<bool> ConfirmBatchAsync(Candidate[] review)
    {
        var commands = string.Join("\n\n", review.Select(item =>
            $"{item.Identity.Definition.Name.ReplaceLineEndings(" ")}  {item.Identity.Version} → {item.Target}\n{item.Plan.CommandLine}"));
        var title = AppLangResources.Get(AppLangResourceKind.AgentCliUpdateAll);
        return _dialogs.ShowLongTextAsync(title, AppLangResources.Format(AppLangResourceKind.AgentCliUpdateReview, [commands]), title);
    }

    private Task<bool> ConfirmOneAsync(Candidate entry, bool elevate)
    {
        var definition = entry.Identity.Definition;
        var terminal = UsesTerminal(entry.Plan, elevate);
        var command = terminal ? _installer.BuildTerminalCommand(entry.Plan, elevate).Arguments[^1] : entry.Plan.CommandLine;
        var description = (elevate, terminal, entry.Plan.IsScript) switch
        {
            (true, true, _) => AppLangResourceKind.SettingsInstallSudoDescription,
            (true, false, _) => AppLangResourceKind.SettingsInstallUacDescription,
            (_, true, _) => AppLangResourceKind.SettingsInstallScriptTerminalDescription,
            (_, _, true) => AppLangResourceKind.SettingsInstallAgentScriptDescription,
            _ when entry.Plan.Elevation == InstallElevation.Possible => AppLangResourceKind.SettingsInstallMayPromptDescription,
            _ => AppLangResourceKind.SettingsInstallAgentDescription,
        };
        var note = AppLangResources.Get(entry.UsesAdapter
            ? AppLangResourceKind.SettingsUpdateSessionsAndAdapterNote : AppLangResourceKind.SettingsUpdateSessionsNote);
        var version = entry.Target is null ? "" : $"{entry.Identity.Version} → {entry.Target}\n\n";
        return _dialogs.ShowLongTextAsync(AppLangResources.Format(AppLangResourceKind.SettingsUpdateAgentTitle, [definition.Name]),
            version + AppLangResources.Format(description, [command]) + "\n\n" + note,
            AppLangResources.Get(elevate ? AppLangResourceKind.SettingsUpdateAsAdmin : AppLangResourceKind.SettingsUpdateAgent));
    }

    private bool UsesTerminal(AgentInstallPlan plan, bool elevate) => !_installer.CanElevateInBackground && (elevate || plan.IsScript);

    private async Task<Result> ExecuteAsync(Candidate entry, bool elevate, CancellationToken cancellationToken)
    {
        try
        {
            // A review dialog may stay open while the active installation or the upstream release changes.
            var ct = cancellationToken;
            await _scanner.ScanForUpgradeAsync(entry.Id, ct).ConfigureAwait(false);
            if (!await MatchesAsync(entry, ct).ConfigureAwait(false)) return ChangedResult();

            var definition = entry.Identity.Definition;
            var installation = entry.Identity.Installation();
            var fresh = entry.Target is null ? null : await _installer.CheckForUpgradeAsync(definition, installation, ct).ConfigureAwait(false);
            var plan = entry.Target is null
                ? await _installer.PlanUpgradeAsync(definition, installation, ct).ConfigureAwait(false)
                : fresh?.Plan;
            if (plan is null || fresh?.AvailableVersion != entry.Target || !SamePlan(plan, entry.Plan)
                || !await MatchesAsync(entry, ct).ConfigureAwait(false))
            {
                return ChangedResult();
            }

            ct.ThrowIfCancellationRequested();
            if (UsesTerminal(plan, elevate))
            {
                var exitCode = await _ui.InvokeAsync(() => RunTerminalAsync(entry, plan, elevate), ct).WaitAsync(ct).ConfigureAwait(false);
                if (exitCode is null) return new Result(ResultKind.Cancelled, "");
                if (exitCode != 0) return Failed(AppLangResources.Format(AppLangResourceKind.AccountLoginStatusExited, exitCode));
            }
            else
            {
                var result = elevate
                    ? await _installer.InstallElevatedAsync(plan, ct).ConfigureAwait(false)
                    : await _installer.InstallAsync(plan, ct).ConfigureAwait(false);
                if (!result.Succeeded)
                {
                    if (result.NeedsAdmin && !elevate)
                    {
                        return new Result(ResultKind.NeedsAdmin, AppLangResources.Get(AppLangResourceKind.AgentCliUpdateNeedsAdmin));
                    }
                    return Failed(result.Output);
                }
            }

            var scan = await _scanner.ScanForUpgradeAsync(entry.Id, ct).ConfigureAwait(false);
            var updated = scan.Installations.FirstOrDefault(i => i.AgentId == entry.Id && i.Path == installation.Path);
            var version = updated?.Version;
            var verification = AgentUpgradePlanner.GetVerificationFailure(installation.Version, version, entry.Target);
            switch (verification)
            {
                case AgentUpgradeVerification.VersionUnavailable:
                    return new Result(ResultKind.Failed, AppLangResources.Get(AppLangResourceKind.AgentCliUpdateVersionUnavailable));
                case AgentUpgradeVerification.NoIncrease:
                    return new Result(ResultKind.Failed,
                        AppLangResources.Format(AppLangResourceKind.AgentCliUpdateNoIncrease, [installation.Version]));
                case AgentUpgradeVerification.BelowTarget:
                    return new Result(ResultKind.BelowTarget,
                        AppLangResources.Format(AppLangResourceKind.AgentCliUpdateBelowTarget, [version, entry.Target]));
            }

            if (!await _ui.InvokeAsync(() => Task.FromResult(Current(entry.Id) is { } current
                && current.Path == installation.Path && current.Version == version && current.Definition == definition
                && current.Recipe == entry.Identity.Recipe), ct).ConfigureAwait(false))
            {
                return ChangedResult();
            }

            var cleared = entry.UsesAdapter && _adapter?.ClearCachedAdapter(entry.Id) == true;
            return new Result(ResultKind.Verified, AppLangResources.Format(cleared
                ? AppLangResourceKind.SettingsUpdateSucceededWithAdapter : AppLangResourceKind.SettingsUpdateSucceeded, [version]));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceWarning("CLI update failed for {0} ({1}).", entry.Id, ex.GetType().Name);
            return Failed(ex.Message);
        }
    }

    private Task<int?> RunTerminalAsync(Candidate entry, AgentInstallPlan plan, bool elevate)
    {
        if (_planner is null || _terminals is null || _dialogs.IsOpen || Current(entry.Id) != entry.Identity)
        {
            return Task.FromResult<int?>(null);
        }
        var command = _installer.BuildTerminalCommand(plan, elevate);
        var spec = _planner.PlanAgent(command, null, _settings.Current.Terminal.Shell);
        var title = AppLangResources.Format(AppLangResourceKind.SettingsUpdateTerminalTitle, [entry.Identity.Definition.Name]);
        var hint = AppLangResources.Get(elevate
            ? AppLangResourceKind.SettingsInstallTerminalSudoHint : AppLangResourceKind.SettingsInstallTerminalHint);
        return _dialogs.RunUpdateTerminalAsync(title, hint, spec, _terminals, _ui, _lifetime.Token);
    }

    private static Result Failed(string output)
    {
        var lastLine = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        return new Result(ResultKind.Failed, AppLangResources.Format(AppLangResourceKind.SettingsUpdateAgentFailed, [lastLine ?? ""]));
    }

    private static Result ChangedResult() =>
        new(ResultKind.Changed, AppLangResources.Get(AppLangResourceKind.AgentCliUpdateChanged));

    private Task<bool> MatchesAsync(Candidate entry, CancellationToken cancellationToken) =>
        _ui.InvokeAsync(() => Task.FromResult(Current(entry.Id) == entry.Identity), cancellationToken);

    private static bool SamePlan(AgentInstallPlan first, AgentInstallPlan second) => first.ToolPath == second.ToolPath
        && first.Shell == second.Shell && first.Elevation == second.Elevation && first.IsScript == second.IsScript
        && first.CommandLine == second.CommandLine && first.Tool == second.Tool
        && first.ShellArguments.SequenceEqual(second.ShellArguments, StringComparer.Ordinal);

    private Identity? Current(string id)
    {
        if (_catalog.Find(id) is not { } definition || _scanner.Find(id) is not { } item) return null;
        if (_settings.Current.Agents.Profiles.TryGetValue(id, out var profile) && !string.IsNullOrWhiteSpace(profile.Command)
            && !AgentExecutables.IsSameExecutable(item.Path, profile.Command))
        {
            return null;
        }
        return new Identity(definition, item.Path, item.RealPath, item.Version, item.FileLength, item.LastWriteUtcTicks,
            string.Join('\n', (definition.Detect?.InstallHints ?? []).Select(hint => hint.Kind + " " + hint.Command)));
    }

    private void InvalidateStale()
    {
        foreach (var (id, plan) in _plans.ToArray())
        {
            if (Current(id) != plan.Identity) _plans.Remove(id);
        }
        foreach (var (id, outcome) in _outcomes.ToArray())
        {
            if (Current(id) != outcome.Identity) _outcomes.Remove(id);
        }
        _dismissed.RemoveWhere(key => Current(key.Identity.Definition.Id) != key.Identity);
    }

    private void OnInputsChanged(object? sender, EventArgs e) => _ui.Post(() =>
    {
        if (_disposed) return;
        var before = (_plans.Count, _outcomes.Count);
        InvalidateStale();
        // Unrelated settings writes must not rerender the shell or reset the check timer.
        if (!ReferenceEquals(sender, _settings) || before != (_plans.Count, _outcomes.Count)) Notify();
    });

    private void OnLanguageChanged(object? sender, string language) => _ui.Post(Notify);

    private void Notify()
    {
        if (_disposed) return;
        _timer?.Dispose();
        _timer = null;
        if (_visible && !IsBusy && _due is { } next)
        {
            var delay = next - _clock.GetUtcNow();
            _timer = _clock.CreateTimer(_ => _ui.Post(StartAutomaticCheck), null,
                delay > TimeSpan.Zero ? delay : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void StartAutomaticCheck()
    {
        if (_visible && _due <= _clock.GetUtcNow()) _ = CheckAsync(automatic: true);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _scanner.Changed -= OnInputsChanged;
        _catalog.Changed -= OnInputsChanged;
        _settings.Changed -= OnInputsChanged;
        AppLangResources.LanguageChanged -= OnLanguageChanged;
        _timer?.Dispose();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private sealed record Identity(
        AgentDefinition Definition, string Path, string? RealPath, string? Version, long? Length, long? Timestamp, string Recipe)
    {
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

    private sealed record Candidate(Identity Identity, AgentInstallPlan Plan, string? Target)
    {
        public string Id => Identity.Definition.Id;
        public bool UsesAdapter => string.Equals(Identity.Definition.Acp?.Mode, "adapter", StringComparison.OrdinalIgnoreCase);
        public OfferKey Key => new(Identity, Target, Plan.CommandLine, Plan.Elevation, Plan.ToolPath);
    }

    private sealed record OfferKey(Identity Identity, string? Target, string Command, InstallElevation Elevation, string? ToolPath);
    private enum ResultKind { Verified, Failed, BelowTarget, Changed, NeedsAdmin, Cancelled }
    private sealed record Result(ResultKind Kind, string Message);
    private sealed record Outcome(Identity Identity, Result Result)
    {
        public string Message => Result.Message;
        public bool Failed => Result.Kind != ResultKind.Verified;
        public bool NeedsAdmin => Result.Kind == ResultKind.NeedsAdmin;
    }
}

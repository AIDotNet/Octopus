using Octopus.App.Collab;
using Octopus.App.Common.Abstractions;
using Octopus.App.Dialogs;
using Octopus.App.Localization;

namespace Octopus.App.Fleet;

/// <summary>
/// Shows the full text of work bound for the production zone and waits for the user. Only one question is on screen at a
/// time, and never in place of another dialog: opening a dialog cancels the open one.
/// </summary>
public sealed class AwDeviceDispatchGate(AwDialogCoordinator dialogs, IUiDispatcher ui, TimeProvider? time = null) : IDeviceDispatchGate
{
    // Shorter than the time after which agents give up on a tool call, so they learn that nobody answered.
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(4);

    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly Lock _gate = new();
    private readonly List<(string DeviceId, string Text)> _approved = [];
    private int _waiting;

    /// <summary>Raised on any thread when <see cref="Waiting"/> changes.</summary>
    public event EventHandler? Changed;

    /// <summary>Dispatches that wait for an answer.</summary>
    public int Waiting => Volatile.Read(ref _waiting);

    /// <summary>Lets one dispatch pass whose text the user just confirmed in the workbench itself.</summary>
    public IDisposable Approve(string deviceId, string text)
    {
        var entry = (deviceId, text);
        lock (_gate)
        {
            _approved.Add(entry);
        }

        return new Approval(() =>
        {
            lock (_gate)
            {
                _ = _approved.Remove(entry);
            }
        });
    }

    public async Task<bool> ConfirmAsync(DeviceDispatchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_gate)
        {
            if (_approved.Remove((request.DeviceId, request.Text)))
            {
                return true;
            }
        }

        _ = Interlocked.Increment(ref _waiting);
        Changed?.Invoke(this, EventArgs.Empty);
        using var limit = new CancellationTokenSource(Timeout, time ?? TimeProvider.System);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        var hasTurn = false;
        try
        {
            await _turn.WaitAsync(linked.Token).ConfigureAwait(false);
            hasTurn = true;
            while (true)
            {
                await WhenDialogsCloseAsync(linked.Token).ConfigureAwait(false);
                var answer = await ui.InvokeAsync(() => dialogs.IsOpen ? Task.FromResult<bool?>(null) : AskAsync(request, linked.Token)).ConfigureAwait(false);
                if (answer is { } decided)
                {
                    return decided;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (hasTurn) _ = _turn.Release();
            _ = Interlocked.Decrement(ref _waiting);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task<bool?> AskAsync(DeviceDispatchRequest request, CancellationToken cancellationToken) =>
        await dialogs.ConfirmAsync(
            AppLangResources.Format(
                request.IsFollowUp ? AppLangResourceKind.FleetGateFollowUpTitle : AppLangResourceKind.FleetGateTitle, request.DeviceName),
            request.ZoneName is { Length: > 0 } zoneName
                ? AppLangResources.Format(AppLangResourceKind.FleetGateBodyZone, request.CallerTitle, zoneName, request.Text)
                : AppLangResources.Format(AppLangResourceKind.FleetGateBody, request.CallerTitle, request.Text),
            AppLangResources.Get(AppLangResourceKind.FleetGateConfirm),
            isDanger: true,
            cancellationToken).ConfigureAwait(false);

    private async Task WhenDialogsCloseAsync(CancellationToken cancellationToken)
    {
        while (dialogs.IsOpen)
        {
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged(object? sender, EventArgs e)
            {
                if (!dialogs.IsOpen) _ = closed.TrySetResult();
            }

            dialogs.Changed += OnChanged;
            try
            {
                if (dialogs.IsOpen) await closed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                dialogs.Changed -= OnChanged;
            }
        }
    }

    private sealed class Approval(Action end) : IDisposable
    {
        public void Dispose() => end();
    }
}

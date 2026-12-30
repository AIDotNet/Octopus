namespace Octopus.App.Collab;

/// <summary>Work that is about to go to a computer in a confirmation-gated zone.</summary>
/// <param name="AgentId">Null when the target picks its default agent, and for follow-ups.</param>
/// <param name="ZoneName">Display name of the zone requiring confirmation; null defaults to the production zone.</param>
public sealed record DeviceDispatchRequest(
    string DeviceId,
    string DeviceName,
    string CallerItemId,
    string CallerTitle,
    string? AgentId,
    string? Permission,
    string Text,
    bool IsFollowUp,
    string? ZoneName = null);

/// <summary>Asks the user to confirm a dispatch to the production zone. Without one, such dispatches are refused.</summary>
public interface IDeviceDispatchGate
{
    /// <summary>False when the user refused or did not answer in time.</summary>
    Task<bool> ConfirmAsync(DeviceDispatchRequest request, CancellationToken cancellationToken = default);
}

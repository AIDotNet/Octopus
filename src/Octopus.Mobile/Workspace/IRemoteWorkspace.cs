using System.Collections.ObjectModel;
using Octopus.Terminal;

namespace Octopus.Mobile.Workspace;

/// <summary>Account session seam for sign-in, sign-out, OAuth, Apple Sign-In, and custom relay server state.</summary>
public interface IAccountSession
{
    bool IsSignedIn { get; }
    bool IsLocalOnly { get; }
    string DisplayName { get; }
    string? Email { get; }
    string? Server { get; }
    string WalletBalanceText { get; }

    event Action? Changed;

    Task SignInAsync(string? server = null, CancellationToken cancellationToken = default);
    void UseLocalOnly();
    Task SignOutAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Unified mobile remote workspace seam bridging pages/view models to real E2E remote hosts
/// or <see cref="Demo.DemoWorkspace"/> for preview and deterministic headless tests.
/// </summary>
public interface IRemoteWorkspace
{
    ObservableCollection<RemoteHost> Hosts { get; }
    ObservableCollection<AccountDevice> OtherDevices { get; }
    ObservableCollection<PendingApproval> PendingApprovals { get; }
    bool MirrorsTerminals { get; }

    event Action? Changed;

    Task RefreshAsync(CancellationToken cancellationToken = default);
    void OnAppBackgrounded();
    void OnAppForegrounded();
    void OnNetworkChanged();

    Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost host, string password, CancellationToken cancellationToken = default);
    PairingAttempt BeginPairing(RemoteHost host);
    PairingAttempt BeginPairingByTarget(string target);
    Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken = default);
    Task RenameSessionAsync(RemoteSession session, string? title, CancellationToken cancellationToken = default);
    Task RestartSessionAsync(RemoteSession session, CancellationToken cancellationToken = default);
    Task CloseSessionAsync(RemoteSession session, CancellationToken cancellationToken = default);

    ITerminalConnectionFactory OpenTerminal(RemoteSession session);
    void CloseTerminal(RemoteSession session);
    Task ClaimSizeAsync(RemoteSession session, int columns, int rows);
    Task ReleaseSizeAsync(RemoteSession session);

    IReadOnlyList<ConversationEntry> GetConversationEntries(RemoteSession session);
    Task<ConversationEntry> SendConversationMessageAsync(RemoteSession session, string text, CancellationToken cancellationToken = default);
    Task ResolveApprovalAsync(PendingApproval approval, bool allow, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RemoteFileEntry>> ListFilesAsync(RemoteProject project, string? folder = null, CancellationToken cancellationToken = default);
    Task<RemoteFileContent> ReadFileAsync(RemoteProject project, string path, CancellationToken cancellationToken = default);
    Task SaveFileAsync(RemoteProject project, string path, string text, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RemoteChange>> GetChangesAsync(RemoteProject project, CancellationToken cancellationToken = default);

    Task<RemoteBot> CreateBotAsync(RemoteHost host, string name, string agentId, string soul, CancellationToken cancellationToken = default);
    Task ToggleScheduleAsync(BotCalendarEntry schedule, bool enabled, CancellationToken cancellationToken = default);
}

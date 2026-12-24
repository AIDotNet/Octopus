using System.Net.WebSockets;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Common;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.RemoteDesktop.AwAUI;

namespace Octopus.Mobile.Hosts;

/// <summary>The desktop and browser of an Octopus Cloud computer: connecting to it, and how touches act on it.</summary>
public sealed partial class CloudDesktopViewModel : ObservableObject, IDisposable
{
    private const float ZoomStep = 0.25f;
    private const float SmallestZoom = 0.75f;
    private const float LargestZoom = 2.5f;

    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;
    private readonly CancellationTokenSource _life = new();
    private bool _disposed;

    public CloudDesktopViewModel(RemoteHost host, IRemoteWorkspace workspace, INavigator navigator)
    {
        Host = host;
        _workspace = workspace;
        _navigator = navigator;
        ConnectAsync().SafeFireAndForget("DESKTOP");
    }

    public RemoteHost Host { get; }

    /// <summary>The live picture and input of the desktop; null while there is no connection.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnected), nameof(StatusText), nameof(ShowConnectCard), nameof(CanReconnect))]
    public partial RemoteDesktopSession? Session { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(ShowConnectCard), nameof(CanReconnect))]
    public partial bool IsConnecting { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorText { get; private set; }

    /// <summary>A finger moves the pointer like on a trackpad, or taps right where it lands.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InputModeText))]
    public partial bool IsTrackpad { get; private set; } = true;

    [ObservableProperty] public partial float Zoom { get; private set; } = 1f;
    [ObservableProperty] public partial bool IsKeyboardOpen { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendText))]
    public partial string TextDraft { get; set; } = "";

    public bool IsConnected => Session is not null;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);
    public bool ShowConnectCard => !IsConnected;
    public bool CanReconnect => !IsConnected && !IsConnecting;
    public bool CanSendText => TextDraft.Length > 0;
    public string InputModeText => MobileLangResources.Get(
        IsTrackpad ? MobileLangResourceKind.CloudDesktopModeTrackpad : MobileLangResourceKind.CloudDesktopModeDirect);

    public string StatusText => Host.Name + " · " + MobileLangResources.Get(IsConnected
        ? MobileLangResourceKind.CloudDesktopConnected
        : IsConnecting ? MobileLangResourceKind.CloudDesktopConnecting : MobileLangResourceKind.CloudDesktopDisconnected);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _life.Cancel();
        _life.Dispose();
        EndSessionAsync().SafeFireAndForget("DESKTOP");
    }

    [RelayCommand]
    private void Back() => _navigator.Back();

    [RelayCommand]
    private Task ReconnectAsync() => ConnectAsync();

    [RelayCommand]
    private void ToggleInputMode() => IsTrackpad = !IsTrackpad;

    [RelayCommand]
    private void ToggleKeyboard() => IsKeyboardOpen = !IsKeyboardOpen;

    [RelayCommand]
    private void ZoomIn() => Zoom = MathF.Min(LargestZoom, Zoom + ZoomStep);

    [RelayCommand]
    private void ZoomOut() => Zoom = MathF.Max(SmallestZoom, Zoom - ZoomStep);

    [RelayCommand]
    private async Task OpenBrowserAsync()
    {
        try
        {
            await _workspace.OpenCloudDesktopUrlAsync(Host, "about:blank", _life.Token);
        }
        catch (Exception e) when (IsExpected(e))
        {
            ShowError(e);
        }
    }

    private async Task ConnectAsync()
    {
        if (IsConnecting || _disposed) return;
        IsConnecting = true;
        ErrorText = null;
        try
        {
            await EndSessionAsync();
            var session = await _workspace.AttachCloudDesktopAsync(Host, cancellationToken: _life.Token);
            if (_disposed)
            {
                await session.DisposeAsync();
                return;
            }
            session.Rfb.Disconnected += OnDisconnected;
            Session = session;
        }
        catch (Exception e) when (IsExpected(e))
        {
            ShowError(e);
        }
        finally
        {
            IsConnecting = false;
        }
    }

    private async Task EndSessionAsync()
    {
        if (Session is not { } session) return;
        Session = null;
        session.Rfb.Disconnected -= OnDisconnected;
        await session.DisposeAsync();
    }

    private void OnDisconnected(string? reason) => UiDispatcher.Post(() =>
    {
        if (_disposed) return;
        ErrorText = string.IsNullOrWhiteSpace(reason) ? null : MobileLangResources.Format(MobileLangResourceKind.CloudDesktopFailed, reason);
        EndSessionAsync().SafeFireAndForget("DESKTOP");
    });

    private void ShowError(Exception e)
    {
        if (!_disposed) ErrorText = MobileLangResources.Format(MobileLangResourceKind.CloudDesktopFailed, e.Message);
    }

    private static bool IsExpected(Exception e) =>
        e is IOException or RemoteException or HandshakeException or OperationCanceledException or TimeoutException
            or NotSupportedException or WebSocketException or ObjectDisposedException;
}

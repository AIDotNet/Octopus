using System.Net.Sockets;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.AgentGui;
using Octopus.Storage;

namespace Octopus.App.Services;

/// <summary>The desktop opt-in listener and its most recently visited conversation targets.</summary>
internal sealed class ExternalCaptureDraftReceiver : IDisposable
{
    private static readonly List<WeakReference<AgentGuiTabViewModel>> RecentChats = [];
    private readonly string _directory;
    private readonly Window _window;
    private readonly Action _activate;
    private readonly ISettingsStore _settings;
    private CancellationTokenSource? _stopping;
    private Socket? _listener;
    private FileStream? _ownership;
    private bool _disposed;

    private ExternalCaptureDraftReceiver(string directory, Window window, Action activate, ISettingsStore settings)
    {
        _directory = directory;
        _window = window;
        _activate = activate;
        _settings = settings;
    }

    internal static bool IsSupported => OperatingSystem.IsMacOS();

    internal static IDisposable? Track(string dataDirectory, Window window, Action activate, ISettingsStore settings)
    {
        if (!IsSupported) return null;
        var receiver = new ExternalCaptureDraftReceiver(Path.Combine(dataDirectory, "capture"), window, activate, settings);
        settings.Changed += receiver.OnSettingsChanged;
        receiver.ApplySettings();
        return receiver;
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.UIThread.CheckAccess()) ApplySettings();
        else Dispatcher.UIThread.Post(ApplySettings);
    }

    private void ApplySettings()
    {
        if (_disposed) return;
        if (_settings.Current.AcceptExternalCaptures) Start();
        else Stop();
    }

    public void Dispose()
    {
        _disposed = true;
        _settings.Changed -= OnSettingsChanged;
        Stop();
        RecentChats.Clear();
    }

    internal static void Remember(AgentGuiTabViewModel model)
    {
        if (!IsSupported || (RecentChats.Count > 0 && RecentChats[^1].TryGetTarget(out var last)
            && ReferenceEquals(last, model)))
        {
            return;
        }

        RecentChats.RemoveAll(weak => !weak.TryGetTarget(out var existing) || ReferenceEquals(existing, model));
        RecentChats.Add(new(model));
    }

    private void Start()
    {
        if (_listener is not null) return;
        var bound = Bind(_directory);
        if (bound is not { } endpoint) return;
        _ownership = endpoint.Ownership;
        _listener = endpoint.Listener;
        _stopping = new();
        _ = ListenAsync(_listener, _stopping.Token);
    }

    private void Stop()
    {
        if (_listener is null) return;
        _stopping!.Cancel();
        _listener.Dispose();
        _ownership!.Dispose();
        _stopping.Dispose();
        _listener = null;
    }

    internal static (Socket Listener, FileStream Ownership)? Bind(string directory)
    {
        if (!OperatingSystem.IsMacOS()) return null;
        const UnixFileMode privateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        const UnixFileMode privateDirectory = privateFile | UnixFileMode.UserExecute;
        var path = Path.Combine(directory, "draft.sock");
        Socket? listener = null;
        FileStream? ownership = null;
        try
        {
            var entry = Directory.CreateDirectory(directory, privateDirectory);
            if (entry.LinkTarget is not null || File.GetUnixFileMode(directory) != privateDirectory) return null;

            var lockPath = Path.Combine(directory, "listener.lock");
            if (new FileInfo(lockPath).LinkTarget is not null) return null;
            ownership = new FileStream(lockPath, new FileStreamOptions
            {
                Mode = FileMode.OpenOrCreate,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                UnixCreateMode = privateFile,
            });

            File.Delete(path);
            listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(path));
            File.SetUnixFileMode(path, privateFile);
            listener.Listen(4);
            return (listener, ownership);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SocketException or ArgumentException)
        {
            listener?.Dispose();
            ownership?.Dispose();
            StartupTrace.LogException("external-capture:bind", error);
            return null;
        }
    }

    private async Task ListenAsync(Socket listener, CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                using var peer = await listener.AcceptAsync(stopping).ConfigureAwait(false);
                if (!IsCurrentUser(peer)) continue;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                using var stream = new NetworkStream(peer);
                var capture = await ExternalCaptureProtocol.ReadAsync(stream, timeout.Token).ConfigureAwait(false);
                var reply = capture is null ? ExternalCaptureProtocol.Reply(false, null)
                    : await DeliverAsync(capture, timeout.Token).ConfigureAwait(false);
                await stream.WriteAsync(reply, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                if (stopping.IsCancellationRequested) return;
            }
        }
    }

    private async Task<byte[]> DeliverAsync(ExternalCapture capture, CancellationToken ct)
    {
        var placement = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!_settings.Current.AcceptExternalCaptures) return null;
            foreach (var target in Enumerable.Reverse(RecentChats.ToArray()))
            {
                if (!target.TryGetTarget(out var model) || !model.CanReceiveExternalCapture) continue;
                var chip = model.TryAddExternalCapture(capture);
                if (chip is null) return null;
                _activate();
                return capture.WantsCardBounds
                    ? CaptureCardPlacement.WaitAsync(_window, () => FindCard(model, chip), ct)
                    : Task.FromResult<CaptureCardPlacement?>(null);
            }
            return null;
        }, DispatcherPriority.Normal, ct).GetTask().ConfigureAwait(false);
        if (placement is null) return ExternalCaptureProtocol.Reply(false, null);

        var card = await placement.ConfigureAwait(false);
        return ExternalCaptureProtocol.Reply(true, card?.Target);
    }

    private CaptureCardPlacement? FindCard(AgentGuiTabViewModel model, AttachmentChipViewModel chip)
    {
        var card = _window.GetVisualDescendants().OfType<Border>().FirstOrDefault(border =>
            border.Name == "ExternalCaptureThumbnail" && ReferenceEquals(border.DataContext, chip)
            && border.IsEffectivelyVisible && border.FindAncestorOfType<AgentGuiTabView>()?.DataContext == model);
        if (card is null || !card.IsArrangeValid || card.Bounds.Width <= 0 || card.Bounds.Height <= 0) return null;

        var origin = card.PointToScreen(default);
        var end = card.PointToScreen(new Point(card.Bounds.Width, card.Bounds.Height));
        return new(card, new Rect(origin.X, origin.Y, end.X - origin.X, end.Y - origin.Y));
    }

    internal static bool IsCurrentUser(Socket peer) =>
        GetPeerId(peer.SafeHandle, out var user, out _) == 0 && user == GetEffectiveUserId();

    [DllImport("libSystem.B.dylib", EntryPoint = "getpeereid")]
    private static extern int GetPeerId(SafeHandle socket, out uint user, out uint group);

    [DllImport("libSystem.B.dylib", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();
}

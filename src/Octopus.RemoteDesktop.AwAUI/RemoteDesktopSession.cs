using Octopus.Remote.Client;
using Octopus.Remote.Desktop;

namespace Octopus.RemoteDesktop.AwAUI;

/// <summary>
/// Owns an active encrypted <see cref="RemoteDesktopStream"/> paired with a pure-C# <see cref="RfbClient"/>.
/// Shared by both desktop (<c>Octopus.App</c>) and mobile (<c>Octopus.Mobile</c>) remote desktop views.
/// </summary>
public sealed class RemoteDesktopSession : IAsyncDisposable
{
    private readonly RemoteDesktopStream _stream;
    private readonly RfbClient _rfb;
    private int _disposed;

    private RemoteDesktopSession(RemoteDesktopStream stream, RfbClient rfb)
    {
        _stream = stream;
        _rfb = rfb;
    }

    public RfbClient Rfb => _rfb;
    public RfbFramebuffer Framebuffer => _rfb.Framebuffer;
    public string SessionId => _stream.SessionId;
    public bool ChromeRunning => _stream.ChromeRunning;

    public static async Task<RemoteDesktopSession> AttachAsync(
        RemoteHostClient hostClient,
        int width = 1280,
        int height = 800,
        bool launchChrome = true,
        string? initialUrl = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hostClient);
        var stream = await hostClient.AttachDesktopAsync(width, height, launchChrome, initialUrl, cancellationToken).ConfigureAwait(false);
        var rfb = new RfbClient(stream.Input, stream.Output);
        try
        {
            await rfb.ConnectAsync(cancellationToken).ConfigureAwait(false);
            return new RemoteDesktopSession(stream, rfb);
        }
        catch
        {
            await rfb.DisposeAsync().ConfigureAwait(false);
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _rfb.DisposeAsync().ConfigureAwait(false);
        await _stream.DisposeAsync().ConfigureAwait(false);
    }
}

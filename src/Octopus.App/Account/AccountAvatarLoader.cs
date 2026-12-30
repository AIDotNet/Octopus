using Octopus.App.Files;
using Octopus.Remote.Relay;

namespace Octopus.App.Account;

internal sealed class AccountAvatarLoader(HttpClient client)
{
    public static readonly AccountAvatarLoader Shared = new(new HttpClient(new HttpClientHandler { UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = RelayAccountClient.MaxAvatarBytes,
    });

    private volatile CachedAvatar? _cached;

    public string? Find(string url) => _cached is { } entry && entry.Url == url ? entry.Source : null;

    public async Task<string?> LoadAsync(string url, CancellationToken cancellationToken)
    {
        if (RelayAccountInfo.CleanAvatarUrl(url) is not { } address) return null;
        if (Find(url) is { } cached) return cached;

        try
        {
            var bytes = await client.GetByteArrayAsync(address, cancellationToken).ConfigureAwait(false);
            if (AwImageProbe.TryRead(bytes) is not { Width: <= 4096, Height: <= 4096 } image) return null;
            var type = image.FormatName switch
            {
                "PNG" => "png",
                "JPEG" => "jpeg",
                "GIF" => "gif",
                "WebP" => "webp",
                _ => null,
            };
            if (type is null) return null;

            // Arc accepts data URIs but treats HTTP URLs as file paths.
            var source = $"data:image/{type};base64,{Convert.ToBase64String(bytes)}";
            _cached = new(url, source);
            return source;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
        {
            return null;
        }
    }

    private sealed record CachedAvatar(string Url, string Source);
}

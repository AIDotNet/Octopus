using Octopus.App.Account;
using Xunit;

namespace Octopus.App.Tests;

public sealed class AccountAvatarTests
{
    private const string Url = "https://example.test/avatar";
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";

    [Fact]
    public async Task Remote_avatar_becomes_a_cached_data_uri_for_Arc()
    {
        using var handler = new AvatarHandler(Convert.FromBase64String(Png));
        using var client = new HttpClient(handler);
        var loader = new AccountAvatarLoader(client);
        var source = await loader.LoadAsync(Url, TestContext.Current.CancellationToken);
        Assert.Equal("data:image/png;base64," + Png, source);
        Assert.Same(source, loader.Find(Url));
        Assert.Null(loader.Find(Url + "/other"));
    }

    [Fact]
    public async Task Invalid_response_leaves_initials_available_and_is_not_cached()
    {
        using var handler = new AvatarHandler("not an image"u8.ToArray());
        using var client = new HttpClient(handler);
        var loader = new AccountAvatarLoader(client);
        Assert.Null(await loader.LoadAsync(Url, TestContext.Current.CancellationToken));
        Assert.Null(loader.Find(Url));
    }

    private sealed class AvatarHandler(byte[] bytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(bytes) });
    }
}

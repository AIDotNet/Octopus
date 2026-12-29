using System.Net;
using Octopus.App.Bots;
using Octopus.App.Localization;
using Octopus.Core.Bots;
using Octopus.Platform;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.App.Tests;

public sealed partial class RemoteBotConversationParityTests
{
    [Fact]
    public async Task Google_browser_grant_is_sent_to_the_selected_host_only_after_consent()
    {
        var ct = TestContext.Current.CancellationToken;
        using var browser = new TestGoogleBrowser();
        using var http = new HttpClient(new TestGoogleTokens());
        var connectors = new BotConnectorRuntime(new MemorySecretStore(), browser, http);
        await using var fixture = await Fixture.CreateAsync(connectors: connectors);
        var bridge = ConnectManagedBot(fixture);
        var bot = bridge.Bots.Single(b => b.Id == "bot-1");
        var snapshot = ManagedBot();
        var configured = false;
        fixture.Host.ConnectorConfigured = request =>
        {
            configured = request.BotId == bot.Id && request.AppId == "google" && request.Url == BotCatalog.GoogleWorkspaceUrl
                && BotOAuthCredential.TryDeserialize(request.BearerToken, out var grant) && grant is { CanRefresh: true, AccessToken: "test-access" };
            snapshot.Connectors.Add(new BotConnectorMessage { AppId = "google", HasSecret = configured, Enabled = true });
            return snapshot;
        };
        bridge.RemoteBotsFetcher = (_, _) => Task.FromResult<IReadOnlyList<BotMessage>>([snapshot]);
        Assert.Equal(AppLangResourceKind.BotGoogleSetup, fixture.Wait(bridge.ConnectGoogleAsync(bot, "", "", ct)));
        Assert.False(configured);
        Assert.Equal(AppLangResourceKind.BotConnectorOAuthSuccess,
            fixture.Wait(bridge.ConnectGoogleAsync(bot, "desktop.apps.googleusercontent.com", "example", ct)));
        Assert.True(configured);
        Assert.Equal("offline", browser.Query["access_type"]);
        Assert.Equal("S256", browser.Query["code_challenge_method"]);
        Assert.Equal(GoogleWorkspaceOAuth.Scopes, browser.Query["scope"]);
        Assert.False(browser.Query.ContainsKey("client_secret"));
        Assert.True(fixture.Wait(connectors.GoogleWorkspace.AuthorizeAsync("", "", ct)).Succeeded);
    }

    [Fact]
    public async Task Google_servers_use_one_grant_and_only_official_endpoints()
    {
        var ct = TestContext.Current.CancellationToken;
        var runtime = new BotConnectorRuntime(new MemorySecretStore());
        var binding = new BotConnectorBinding { AppId = "google", Url = BotCatalog.GoogleWorkspaceUrl, AuthMode = "oauth" };
        var bot = new BotDefinition { Connectors = [binding] };
        Assert.Empty(await runtime.BuildAcpMcpServersAsync(bot, ct));
        await runtime.SetOAuthCredentialAsync(bot.Id, binding.Id, new BotOAuthCredential("test-access"), ct);
        binding.HasSecret = true;
        var servers = await runtime.BuildAcpMcpServersAsync(bot, ct);
        Assert.Equal(["google-gmail", "google-calendar", "google-drive", "google-docs"], servers.Select(s => s.Name));
        Assert.All(servers, server =>
        {
            Assert.EndsWith(".googleapis.com/mcp/v1", server.Url, StringComparison.Ordinal);
            Assert.Equal("Bearer test-access", server.Headers["Authorization"]);
        });
        binding.Url = "https://example.invalid/mcp";
        Assert.Empty(await runtime.BuildAcpMcpServersAsync(bot, ct));
    }

    [Fact]
    public async Task Google_refresh_uses_the_stored_grant_without_opening_the_browser()
    {
        using var http = new HttpClient(new TestGoogleTokens());
        var runtime = new BotConnectorRuntime(new MemorySecretStore(), httpClient: http);
        var ct = TestContext.Current.CancellationToken;
        var grant = new BotOAuthCredential("expired", "test-refresh", DateTimeOffset.UnixEpoch, GoogleWorkspaceOAuth.TokenEndpoint,
            "desktop.apps.googleusercontent.com", "example", "client_secret_post");
        await runtime.SetOAuthCredentialAsync("bot", "connector", grant, ct);
        Assert.Equal("test-access", await runtime.GetTokenAsync("bot", "connector", ct));
    }

    private sealed class TestGoogleBrowser : IFileOpener, IDisposable
    {
        private readonly HttpClient _http = new(new HttpClientHandler { UseProxy = false });
        public Dictionary<string, string> Query { get; private set; } = [];

        public bool OpenUrl(string url)
        {
            var uri = new Uri(url);
            Assert.Equal("accounts.google.com", uri.Host);
            Query = BotMcpOAuthClient.ParseQueryString(uri.Query[1..]);
            var callback = new Uri(Query["redirect_uri"]);
            Assert.True(callback.IsLoopback);
            _ = _http.GetStringAsync(new Uri(callback, "?code=test-code&state=" + Query["state"]), TestContext.Current.CancellationToken);
            return true;
        }

        public void Open(string path) => throw new NotSupportedException();
        public void Reveal(string path) => throw new NotSupportedException();
        public void Dispose() => _http.Dispose();
    }

    private sealed class TestGoogleTokens : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(GoogleWorkspaceOAuth.TokenEndpoint, request.RequestUri?.AbsoluteUri);
            Assert.NotNull(request.Content);
            var form = await request.Content.ReadAsStringAsync(cancellationToken);
            if (form.Contains("grant_type=refresh_token", StringComparison.Ordinal))
            {
                Assert.Contains("refresh_token=test-refresh", form, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains("code_verifier=", form, StringComparison.Ordinal);
                Assert.Contains("code=test-code", form, StringComparison.Ordinal);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"access_token":"test-access","refresh_token":"test-refresh","expires_in":3600}"""),
            };
        }
    }
}

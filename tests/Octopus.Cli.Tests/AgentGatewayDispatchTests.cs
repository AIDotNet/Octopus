using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Bots;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Platform.Linux;
using Octopus.Platform.MacOS;
using Octopus.Platform.Windows;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Runtime.Headless;
using Octopus.Storage;
using Xunit;

namespace Octopus.Cli.Tests;

public sealed class AgentGatewayDispatchTests
{
    [Fact]
    public async Task Codex_dispatch_inherits_sender_without_persisting_grants_and_device_default_works_independently()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var root = Directory.CreateTempSubdirectory("octopus-gateway-dispatch-");
        try
        {
            await using var a = Services(root.CreateSubdirectory("a").FullName);
            await using var b = Services(root.CreateSubdirectory("b").FullName);
            using var aId = await a.GetRequiredService<RemoteIdentityProvider>().GetAsync();
            using var bId = await b.GetRequiredService<RemoteIdentityProvider>().GetAsync();
            await using var aHost = await StartAsync(a, aId, bId);
            await using var bHost = await StartAsync(b, bId, aId);
            var aClient = a.GetRequiredService<RemoteClientRuntime>();
            var bClient = b.GetRequiredService<RemoteClientRuntime>();
            aClient.Hosts.Add(bId.PublicKey, new DeviceDescription("B", DeviceKind.Desktop), [$"ws://127.0.0.1:{bHost.LanPort}"]);
            var dispatcher = await aClient.ConnectAsync(bId.Id).WaitAsync(ct);
            Assert.True(dispatcher.SupportsLlmGateway);
            var host = b.GetRequiredService<HeadlessHostWorkspace>();
            var project = await host.CreateProjectAsync(new CreateProjectMessage { Path = root.CreateSubdirectory("repo").FullName });
            var workspace = b.GetRequiredService<IProjectService>().Projects.Single(p => p.Id == project.Id);
            using var upstream = StartUpstream();
            var provider = await a.GetRequiredService<IModelProviderService>().SaveAsync(new ModelProviderRecord
            {
                Id = "gateway-test",
                Name = "Private upstream",
                BaseUrl = upstream.Prefixes.Single() + "v1",
                Protocol = ProviderProtocol.OpenAIResponses,
                Models = [new ManagedModelSpec { Id = "gateway-model" }],
                AllowRemoteTunnel = true,
            }, cancellationToken: ct);
            var gateways = a.GetRequiredService<AgentGatewayService>();
            var route = new AgentGatewayPolicy("codex", true, ProviderProtocol.OpenAIResponses, [provider.Id], true, [bId.Id]);
            gateways.Save(route);
            var launch = await DispatchAsync();
            Assert.Equal(aId.Id, launch.GatewayDeviceId);
            Assert.Equal("auto", b.GetRequiredService<AgentGatewayService>().Preference);
            Assert.NotNull(launch.TunnelProvider);
            var stored = System.Text.Json.JsonSerializer.Serialize(launch, OctopusJsonContext.Default.AgentLaunchOptions);
            Assert.DoesNotContain(launch.TunnelProvider.GrantToken, stored);
            Assert.Contains(aId.Id, stored);
            Assert.Equal("gateway-model", Assert.Single(launch.TunnelProvider.Models).Id);
            await CheckRequestAsync(upstream, launch.TunnelLoopbackBaseUrl + "/v1/responses", ct);

            var bot = await dispatcher.CreateBotAsync(new CreateBotMessage { Name = "Gateway bot", AgentId = "codex" }, ct);
            var chat = await dispatcher.CreateBotChatAsync(new CreateBotChatMessage { BotId = bot.Id }, ct);
            var savedBot = b.GetRequiredService<IBotService>().Bots.Single(item => item.Id == bot.Id);
            Assert.Equal(aId.Id, savedBot.Chats.Single(item => item.Id == chat.Id).GatewayDeviceId);
            Assert.Null(savedBot.BackendRef);

            workspace.AgentBackends["codex"] = AgentBackendRefs.Account(AgentAccountRecord.DefaultId);
            Assert.Null((await DispatchAsync()).TunnelProvider);
            workspace.AgentBackends.Remove("codex");
            gateways.Save(route with { ProviderIds = ["missing"] });
            await Assert.ThrowsAsync<RemoteException>(() => DispatchAsync());
            gateways.Save(route);
            var native = await DispatchAsync(AgentBackendRefs.Account(AgentAccountRecord.DefaultId));
            Assert.Null(native.GatewayDeviceId);
            Assert.Null(native.TunnelProvider);
            b.GetRequiredService<AgentGatewayService>().SetPreference("native");
            Assert.Null((await DispatchAsync()).TunnelProvider);
            await aClient.SetGatewayDefaultAsync(bId.Id, true, ct);
            Assert.Equal(aId.Id, b.GetRequiredService<AgentGatewayService>().Preference);

            // B now runs its own task, without an inbound launch or access to A's provider configuration.
            var resolver = b.GetRequiredService<IAgentBackendResolver>();
            var codex = b.GetRequiredService<IAgentCatalog>().Find("codex") ?? throw new InvalidOperationException();
            var restored = System.Text.Json.JsonSerializer.Deserialize(stored, OctopusJsonContext.Default.AgentLaunchOptions);
            Assert.NotNull(restored);
            Assert.Null(restored.TunnelProvider);
            b.GetRequiredService<AgentGatewayService>().SetPreference("native");
            var resumed = await resolver.ResolveAsync(codex, new AgentProfile(), workspace, restored, ct);
            using var resumedLease = resumed.Lease;
            Assert.Equal(AgentBackendRefs.Tunnel(aId.Id), resumed.BackendRef);
            await aClient.SetGatewayDefaultAsync(bId.Id, true, ct);
            var backend = await resolver.ResolveAsync(codex, new AgentProfile(), workspace, cancellationToken: ct);
            using var lease = backend.Lease;
            Assert.Equal(AgentBackendRefs.Tunnel(aId.Id), backend.BackendRef);
            Assert.NotNull(backend.Environment);
            Assert.True(backend.Environment.ContainsKey("CODEX_HOME"));
            Assert.NotNull(backend.Provider);
            Assert.Equal("gateway-model", Assert.Single(backend.Provider.Models).Id);
            await CheckRequestAsync(upstream, backend.Provider.BaseUrl + "/responses", ct);
            // Muse drops the tunnel prefix for its initial discovery GET. Only its local bearer can recover the route.
            var museRoute = route with { AgentId = "muse" };
            gateways.Save(museRoute);
            var museLaunch = await DispatchAsync(agentId: "muse");
            Assert.Equal(AgentSurface.Terminal, museLaunch.Surface);
            await Assert.ThrowsAsync<RemoteException>(() => DispatchAsync(agentId: "muse", surface: ItemSurfaces.Gui));
            var muse = b.GetRequiredService<IAgentCatalog>().Find("muse") ?? throw new InvalidOperationException();
            var terminal = await resolver.ResolveAsync(muse, new AgentProfile(), workspace, museLaunch, ct);
            using var terminalLease = terminal.Lease;
            Assert.True(terminal.RequiresTerminal);
            Assert.NotNull(terminal.Environment);
            Assert.NotNull(terminal.Provider);
            var catalog = new Uri(new Uri(terminal.Provider.BaseUrl), "/muse-code/models");
            using var discovery = new HttpClient(new HttpClientHandler { UseProxy = false });
            using var missing = await discovery.GetAsync(catalog, ct);
            Assert.False(missing.IsSuccessStatusCode);
            discovery.DefaultRequestHeaders.Authorization = new("Bearer", terminal.Environment["META_API_KEY"]);
            Assert.Contains("gateway-model", await discovery.GetStringAsync(catalog, ct));
            await CheckRequestAsync(upstream, terminal.Provider.BaseUrl + "/responses", ct);
            gateways.Save(museRoute with { AllowedDeviceIds = [] });
            using var denied = await discovery.GetAsync(catalog, ct);
            Assert.False(denied.IsSuccessStatusCode);

            var inbound = Assert.Single(await bClient.GetGatewayDevicesAsync(ct));
            Assert.Contains("codex", inbound.AgentIds);
            Assert.Null(inbound.Preference);

            // With a separate pairing B can also contact the gateway as a client.
            bClient.Hosts.Add(aId.PublicKey, new DeviceDescription("A", DeviceKind.Desktop), [$"ws://127.0.0.1:{aHost.LanPort}"]);
            var outbound = await bClient.ConnectAsync(aId.Id).WaitAsync(ct);
            Assert.True(outbound.SupportsLlmGateway);
            var endpoint = await bClient.OpenAsync(aId.Id, "codex", ct);
            Assert.NotNull(endpoint);
            using var outboundLease = endpoint.Lease;
            await CheckRequestAsync(upstream, endpoint.BaseUrl + "/responses", ct);
            gateways.Save(route with { AllowedDeviceIds = [] });
            Assert.Empty(Assert.Single(await bClient.GetGatewayDevicesAsync(ct)).AgentIds);
            await Assert.ThrowsAsync<RemoteException>(() => bClient.OpenAsync(aId.Id, "codex", ct));
            await Assert.ThrowsAsync<RemoteException>(() => resolver.ResolveAsync(codex, new AgentProfile(), workspace, launch, ct));
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
            using var content = new StringContent("""{"model":"gateway-model"}""", Encoding.UTF8, "application/json");
            using var revoked = await client.PostAsync(new Uri(endpoint.BaseUrl + "/responses"), content, ct);
            Assert.Equal(HttpStatusCode.Forbidden, revoked.StatusCode);
            await aClient.SetGatewayDefaultAsync(bId.Id, false, ct);
            Assert.Equal("auto", b.GetRequiredService<AgentGatewayService>().Preference);

            async Task<AgentLaunchOptions> DispatchAsync(string? backendRef = null, string agentId = "codex", string? surface = null)
            {
                var created = await dispatcher.CreateItemAsync(new CreateItemMessage
                {
                    AgentId = agentId,
                    Surface = surface,
                    Kind = ItemKinds.Agent,
                    ProjectId = project.Id,
                    BackendRef = backendRef,
                }, ct);
                return workspace.Items.Single(i => i.Id == created.Id).Launch ?? throw new InvalidOperationException();
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static ServiceProvider Services(string path)
    {
        var services = new ServiceCollection();
        if (OperatingSystem.IsMacOS()) services.AddMacOSPlatform();
        else if (OperatingSystem.IsWindows()) services.AddWindowsPlatform();
        else services.AddLinuxPlatform();
        services.AddOctopusHeadlessRuntime();
        services.Replace(ServiceDescriptor.Singleton<IAppPaths>(new FixedAppPaths(path)));
        services.Replace(ServiceDescriptor.Singleton<ISecretStore>(sp => new FileSecretStore(sp.GetRequiredService<IAppPaths>())));
        services.Replace(ServiceDescriptor.Singleton<IAgentScanner>(new Scanner()));
        var provider = services.BuildServiceProvider();
        provider.GetRequiredService<ISettingsStore>().Load();
        return provider;
    }

    private static async Task<RemoteHostService> StartAsync(ServiceProvider services, DeviceIdentity id, DeviceIdentity peer)
    {
        var workspace = services.GetRequiredService<HeadlessHostWorkspace>();
        await workspace.InitializeAsync();
        var peers = new PairedPeerStore(null);
        peers.Add(peer.PublicKey, new DeviceDescription("peer", DeviceKind.Desktop));
        var host = new RemoteHostService(id, () => new DeviceDescription("host", DeviceKind.Desktop), peers, workspace, HeadlessHostHello.Build());
        host.StartLan(0, IPAddress.Loopback);
        return host;
    }

    private static HttpListener StartUpstream()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var server = new HttpListener();
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        return server;
    }

    private static async Task CheckRequestAsync(HttpListener server, string url, CancellationToken cancellationToken)
    {
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        using var content = new StringContent("""{"model":"gateway-model"}""", Encoding.UTF8, "application/json");
        var receive = server.GetContextAsync();
        var pending = client.PostAsync(new Uri(url), content, cancellationToken);
        if (await Task.WhenAny(receive, pending).WaitAsync(cancellationToken) == pending)
        {
            using var failed = await pending;
            Assert.Fail($"Gateway returned {failed.StatusCode} before reaching upstream.");
        }
        var context = await receive;
        Assert.Equal("/v1/responses", context.Request.Url?.AbsolutePath);
        using var reader = new StreamReader(context.Request.InputStream);
        Assert.Contains("gateway-model", await reader.ReadToEndAsync(cancellationToken));
        context.Response.ContentType = "text/event-stream";
        context.Response.Close("data: done\n\n"u8.ToArray(), false);
        using var response = await pending;
        Assert.Equal("data: done\n\n", await response.Content.ReadAsStringAsync(cancellationToken));
    }

    private sealed class Scanner : IAgentScanner
    {
        public AgentScanResult Current { get; } = new()
        {
            Installations =
            [
                new AgentInstallation { AgentId = "codex", Path = "codex", Version = "test" },
                new AgentInstallation { AgentId = "muse", Path = "muse", Version = "test" },
            ],
        };

        public bool IsScanning => false;
        public event EventHandler? Changed { add { } remove { } }
        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public AgentInstallation? Find(string id) => Current.Installations.FirstOrDefault(i => i.AgentId == id);
    }
}

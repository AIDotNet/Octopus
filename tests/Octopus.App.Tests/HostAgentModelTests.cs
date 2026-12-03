using System.Collections.Concurrent;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.Core.Agents;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class HostAgentModelTests
{
    [Fact]
    public async Task Slow_agent_does_not_block_listing_or_other_agents_and_notifications_do_not_create_a_refresh_loop()
    {
        var slow = new TaskCompletionSource<IReadOnlyList<AgentOption>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var discovery = new Discovery((definition, _) => definition.Id == "slow" ? slow.Task : Task.FromResult<IReadOnlyList<AgentOption>>([new() { Id = "fast/live" }]));
        using var cache = new HostAgentModels(discovery, () => fastReady.TrySetResult());
        var profile = new AgentProfile();
        Assert.Equal("slow/static", Assert.Single(cache.GetModels(Agent("slow"), "/host/slow", profile)).Id);
        cache.GetModels(Agent("fast"), "/host/fast", profile);
        await fastReady.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.False(slow.Task.IsCompleted);
        Assert.Equal(["fast/live", "fast/static"], cache.GetModels(Agent("fast"), "/host/fast", profile).Select(model => model.Id));
        for (var i = 0; i < 5; i++) cache.GetModels(Agent("fast"), "/host/fast", profile);
        Assert.Equal(1, discovery.Calls.Count(call => call == "fast"));
        slow.TrySetResult([]);
    }

    [Fact]
    public async Task Changed_host_profile_never_reuses_another_profiles_models()
    {
        var completed = new SemaphoreSlim(0);
        var discovery = new Discovery((_, environment) => Task.FromResult<IReadOnlyList<AgentOption>>([new() { Id = environment!["HERMES_HOME"] + "/model" }]));
        using var cache = new HostAgentModels(discovery, () => completed.Release());
        var first = new AgentProfile { Env = new() { ["HERMES_HOME"] = "first" } };
        var second = new AgentProfile { Env = new() { ["HERMES_HOME"] = "second" } };
        cache.GetModels(Agent("hermes"), "/host/hermes", first);
        Assert.True(await completed.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        Assert.DoesNotContain(cache.GetModels(Agent("hermes"), "/host/hermes", second), option => option.Id == "first/model");
        Assert.True(await completed.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        Assert.Equal(["second/model", "hermes/static"], cache.GetModels(Agent("hermes"), "/host/hermes", second).Select(model => model.Id));
    }

    [AvaloniaFact]
    public async Task Real_host_list_uses_discovery_of_installed_enabled_agents_and_returns_only_model_metadata()
    {
        var discovery = AppHost.Get<FakeModelDiscovery>();
        discovery.ModelsByAgent["opencode"] = [new() { Id = "host/provider-model", Label = "Host model" }];
        AppHost.Get<ISettingsStore>().Update(settings =>
        {
            settings.Agents.Profiles["opencode"] = new AgentProfile { Model = "host/default", Env = new() { ["OPENCODE_CONFIG"] = "/host/config.json" } };
            settings.Agents.Profiles["codex"] = new AgentProfile { Enabled = false };
        });
        var host = AppHost.Get<HostWorkspace>();
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.AgentCatalogChanged += () => changed.TrySetResult();
        await host.ListAgentsAsync();
        var deadline = Environment.TickCount64 + 3000;
        while (!changed.Task.IsCompleted && Environment.TickCount64 < deadline)
        {
            Frames.Pump();
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
        Assert.True(changed.Task.IsCompleted);
        var listed = await host.ListAgentsAsync();
        var openCode = listed.Single(agent => agent.Id == "opencode");
        Assert.Contains(openCode.Models, option => option.Id == "host/provider-model" && option.Label == "Host model");
        Assert.Equal("host/default", openCode.DefaultModel);
        Assert.DoesNotContain(listed, agent => agent.Id == "codex" || agent.Id == "hermes");
        Assert.DoesNotContain(discovery.Calls, call => call.AgentId == "codex" || call.AgentId == "hermes");
        var call = Assert.Single(discovery.Calls, call => call.AgentId == "opencode");
        Assert.Equal("/host/config.json", call.Env!["OPENCODE_CONFIG"]);
        Assert.Equal("/usr/local/bin/opencode", call.Executable);
    }

    private static AgentDefinition Agent(string id) => new()
    {
        Id = id,
        Capabilities = new AgentCapabilities { Model = new ModelCapability { Discover = new ModelDiscoverySpec { Args = ["models"] }, Options = [new() { Id = id + "/static" }] } },
    };

    private sealed class Discovery(Func<AgentDefinition, IReadOnlyDictionary<string, string>?, Task<IReadOnlyList<AgentOption>>> discover) : IModelDiscovery
    {
        public ConcurrentBag<string> Calls { get; } = [];
        public Task<IReadOnlyList<AgentOption>> DiscoverAsync(AgentDefinition definition, string executable, bool refresh = false,
            CancellationToken cancellationToken = default, IReadOnlyDictionary<string, string>? environmentOverrides = null)
        {
            Calls.Add(definition.Id);
            return discover(definition, environmentOverrides);
        }
    }
}

using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Xunit;

namespace Octopus.App.Tests;

public sealed class PiCliMcpInjectorTests
{
    [Fact]
    public async Task CollabCliMcpInjector_PlansPiExtension_AndCleansUpOnLeaseDispose()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.CacheDirectory);

        var catalog = new AgentCatalog(session.Paths);
        var pi = catalog.Find("pi");
        Assert.NotNull(pi);
        Assert.Equal(AgentCliMcpModes.PiExtension, pi!.CliMcp?.Mode);
        Assert.Equal("0.99.0", pi.CliMcp?.MinVersion);

        var fakeForwarder = Path.Combine(session.Paths.CacheDirectory, "octopus-signal");
        await File.WriteAllTextAsync(fakeForwarder, "#!/bin/sh\n", ct);

        using var server = new CollabMcpServer();
        Assert.True(server.Start());
        using var injector = new CollabCliMcpInjector(server, session.Paths, catalog);
        var item = new ProjectItem
        {
            Id = "pi-item-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "pi",
            Title = "Pi Terminal",
        };

        var plan = injector.Plan(pi, item, fakeForwarder, "pi", installedVersion: "1.11.0");
        Assert.NotNull(plan);
        Assert.Equal(2, plan!.Arguments.Count);
        Assert.Equal("--extension", plan.Arguments[0]);
        var extPath = plan.Arguments[1];
        Assert.EndsWith(".mjs", extPath, StringComparison.Ordinal);
        Assert.True(File.Exists(extPath));

        var token = plan.Environment[CollabMcpServer.TokenEnvVariable];
        Assert.False(string.IsNullOrWhiteSpace(token));
        Assert.Equal(item.Id, plan.Environment[CollabMcpServer.ItemIdEnvVariable]);
        Assert.False(string.IsNullOrWhiteSpace(plan.Environment[CollabMcpServer.UrlEnvVariable]));

        var scriptText = await File.ReadAllTextAsync(extPath, ct);
        Assert.DoesNotContain(token, scriptText, StringComparison.Ordinal);
        Assert.Contains("registerMcpServer", scriptText, StringComparison.Ordinal);
        Assert.Contains("delete process.env[TOKEN_ENV]", scriptText, StringComparison.Ordinal);
        Assert.Contains("\"direct\"", scriptText, StringComparison.Ordinal);
        Assert.Contains("octopus-collab", scriptText, StringComparison.Ordinal);

        plan.Lease!.Dispose();
        Assert.False(File.Exists(extPath));
    }

    [Fact]
    public async Task CollabCliMcpInjector_PiExtension_FailsClosedBelowMinVersionOrUnknownVersion()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.CacheDirectory);

        var catalog = new AgentCatalog(session.Paths);
        var pi = catalog.Find("pi");
        Assert.NotNull(pi);

        var fakeForwarder = Path.Combine(session.Paths.CacheDirectory, "octopus-signal");
        await File.WriteAllTextAsync(fakeForwarder, "#!/bin/sh\n", ct);

        using var server = new CollabMcpServer();
        Assert.True(server.Start());
        using var injector = new CollabCliMcpInjector(server, session.Paths, catalog);
        var item = new ProjectItem
        {
            Id = "pi-item-old",
            Kind = ProjectItemKind.Agent,
            AgentId = "pi",
            Title = "Old Pi",
        };

        Assert.Null(injector.Plan(pi!, item, fakeForwarder, "pi", installedVersion: "0.98.9"));
        Assert.Null(injector.Plan(pi!, item, fakeForwarder, "pi", installedVersion: null));
        Assert.Null(injector.Plan(pi!, item, fakeForwarder, "not-pi", installedVersion: "1.11.0"));
    }
}

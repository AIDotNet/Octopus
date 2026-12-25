using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Octopus.Core.Agents;
using Octopus.Platform;

namespace Octopus.Agents.Tests;

public sealed class ManagedNodeRuntimeTests : IDisposable
{
    private const string Range = "^24.22.3 || >=26.13.1";
    private const string CacheError = "npm error code EACCES\nnpm error path /home/x/.npm/_cacache/tmp/1";

    private readonly TempDir _dir = new();
    private readonly List<string> _requests = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    [Theory]
    [InlineData("v24.22.3", true)]
    [InlineData("v24.30.0", true)]
    [InlineData("v26.13.1", true)]
    [InlineData("v27.0.0", true)]
    [InlineData("v24.16.0", false)]
    [InlineData("v25.9.0", false)]
    [InlineData("v26.13.0", false)]
    [InlineData("", false)]
    public void Node_version_is_compared_with_the_engines_range(string version, bool expected) =>
        Assert.Equal(expected, ManagedNodeRuntime.Satisfies(version, Range));

    [Fact]
    public async Task Ensure_unpacks_node_once_and_leaves_no_download_behind()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The fixture is a Unix archive.");
        var node = Runtime(_ => Archive());

        await node.EnsureAsync(cancellationToken: Token);
        await node.EnsureAsync(cancellationToken: Token);

        Assert.True(File.Exists(node.NpmPath));
        Assert.Single(_requests);
        Assert.Equal([node.Prefix], Directory.GetFileSystemEntries(Path.GetDirectoryName(node.Prefix)!));
        Assert.Equal([Path.Combine(node.Prefix, "bin")], ManagedNodeRuntime.CommandDirectories(_dir.Path));
    }

    [Fact]
    public async Task A_failing_or_tampered_source_falls_back_to_the_mirror()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The fixture is a Unix archive.");
        var node = Runtime(host => host == "nodejs.org" ? [1, 2, 3] : Archive());

        await node.EnsureAsync(cancellationToken: Token);

        Assert.Equal(["nodejs.org", "cdn.npmmirror.com"], _requests);
        Assert.True(File.Exists(node.NpmPath));
    }

    [Fact]
    public async Task Nothing_is_installed_when_no_source_matches_the_checksum()
    {
        var node = Runtime(_ => [1, 2, 3]);

        await Assert.ThrowsAsync<InvalidDataException>(() => node.EnsureAsync(cancellationToken: Token));

        Assert.False(Directory.Exists(node.Prefix));
        Assert.Empty(ManagedNodeRuntime.CommandDirectories(_dir.Path));
    }

    [Fact]
    public async Task Users_of_the_npm_mirror_get_node_from_the_mirror_first()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The fixture is a Unix archive.");
        await Runtime(_ => Archive(), "https://registry.npmmirror.com").EnsureAsync(cancellationToken: Token);
        Assert.Equal(["cdn.npmmirror.com"], _requests);
    }

    [Theory]
    [InlineData(null, true, true)]
    [InlineData("v24.16.0", true, true)]
    [InlineData("v26.15.1", false, true)]
    [InlineData("v26.15.1", true, false)]
    public async Task The_plan_uses_the_managed_node_unless_the_computers_own_is_suitable_and_writable(string? version, bool writable, bool managed)
    {
        var tools = new Dictionary<string, string[]> { ["bash"] = ["/bin/bash"], ["npm"] = ["/usr/bin/npm"] };
        if (version is not null) tools["node"] = ["/usr/bin/node"];
        var node = Runtime(_ => Archive());
        var installer = Installer(tools, node, (_, args) => args[0] == "--version" ? Ok(version + "\n") : Ok("/usr\n"), writable);

        var plan = await installer.PlanAsync(Agent(), Token);

        Assert.NotNull(plan);
        Assert.Equal(managed, plan.UsesManagedNode);
        Assert.Equal(InstallElevation.None, plan.Elevation);
        Assert.Equal(managed ? node.NpmPath : "/usr/bin/npm", plan.ToolPath);
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task A_computer_without_npm_installs_in_one_step()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The fixture is a Unix archive.");
        var node = Runtime(_ => Archive());
        var calls = new List<(string File, string[] Args)>();
        var installer = Installer(new() { ["bash"] = ["/bin/bash"] }, node, (file, args) =>
        {
            calls.Add((file, args));
            return Ok("");
        });

        var option = Assert.Single(await installer.ListOptionsAsync(Agent(), Token));
        Assert.Null(option.MissingTool);
        var result = await installer.InstallAsync(option.Plan!, Token);

        Assert.True(result.Succeeded, result.Output);
        var call = Assert.Single(calls);
        Assert.Equal(node.NpmPath, call.File);
        Assert.Equal(["install", "-g", "demo@latest", "--prefix", AgentUpgradePlanner.Normalize(node.Prefix)], call.Args);
    }

    [Fact]
    public async Task A_failed_install_keeps_its_npm_cache_for_the_next_try_and_a_success_clears_it()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The fixture is a Unix archive.");
        var node = Runtime(_ => Archive());
        var succeed = false;
        var runner = new FakeRunner((_, _, env) =>
        {
            Directory.CreateDirectory(env!["NPM_CONFIG_CACHE"]);
            return succeed ? Ok("") : new ProcessResult(1, "", "npm error network", false);
        });
        var installer = new AgentInstaller(runner, new FakeLocator(new() { ["bash"] = ["/bin/bash"] }), new FakeLoginEnvironment(), () => [],
            isWindows: false, managedNode: node);
        var plan = (await installer.PlanAsync(Agent(), Token))!;

        Assert.False((await installer.InstallAsync(plan, Token)).Succeeded);
        Assert.True(Directory.Exists(node.NpmCache));

        succeed = true;
        Assert.True((await installer.InstallAsync(plan, Token)).Succeeded);
        Assert.False(Directory.Exists(node.NpmCache));
    }

    [Fact]
    public async Task A_failed_node_download_is_reported_as_a_network_problem()
    {
        var installer = Installer(new() { ["bash"] = ["/bin/bash"] }, Runtime(_ => null), (_, _) => Ok(""));

        var result = await installer.InstallAsync((await installer.PlanAsync(Agent(), Token))!, Token);

        Assert.False(result.Succeeded);
        Assert.False(result.NeedsAdmin);
        Assert.True(Jobs.AgentJobQueue.LooksLikeNetworkError(result.Output));
    }

    [Fact]
    public async Task Removing_an_agent_uses_the_npm_that_installed_it()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Uses the Unix layout of an npm prefix.");
        var node = Runtime(_ => Archive());
        var installer = Installer(new() { ["bash"] = ["/bin/bash"], ["npm"] = ["/usr/bin/npm"], [node.NpmPath] = [node.NpmPath] }, node, (_, _) => Ok("/usr\n"));
        var installation = new AgentInstallation
        {
            AgentId = "demo",
            Path = Path.Combine(node.Prefix, "bin", "demo"),
            RealPath = Path.Combine(node.Prefix, "lib", "node_modules", "demo", "cli.js"),
        };

        var plan = await installer.PlanRemoveAsync(Agent(), installation, Token);

        Assert.NotNull(plan);
        Assert.Equal(node.NpmPath, plan.ToolPath);
        Assert.Equal(["uninstall", "-g", "demo", "--prefix", node.Prefix], plan.DirectArguments);
    }

    [Fact]
    public async Task An_unwritable_npm_cache_is_replaced_by_a_temporary_one_instead_of_asking_for_admin()
    {
        var caches = new List<string?>();
        var runner = new FakeRunner((_, args, env) =>
        {
            if (args.First() == "prefix") return Ok("/usr\n");
            var cache = env!.GetValueOrDefault("NPM_CONFIG_CACHE");
            caches.Add(cache);
            return cache is null ? new ProcessResult(1, "", CacheError, false) : Ok("added 1 package");
        });
        var installer = new AgentInstaller(runner, new FakeLocator(new() { ["bash"] = ["/bin/bash"], ["npm"] = ["/usr/bin/npm"] }),
            new FakeLoginEnvironment(), () => [], isWindows: false, (_, _) => Task.FromResult(true));

        var result = await installer.InstallAsync((await installer.PlanAsync(Agent(node: null), Token))!, Token);

        Assert.True(result.Succeeded);
        Assert.Equal(2, caches.Count);
        Assert.Null(caches[0]);
        Assert.False(Directory.Exists(caches[1]));
    }

    [Fact]
    public async Task An_agent_in_the_managed_prefix_is_launched_with_its_own_node()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The fixture is a Unix archive.");
        var node = Runtime(_ => Archive());
        await node.EnsureAsync(cancellationToken: Token);
        var bin = Path.Combine(node.Prefix, "bin");
        var dsh = Path.Combine(bin, "dsh");

        var command = new AgentCommandCompiler(new TestShellBuilder()).Compile(
            new AgentCompileRequest(Builtins.Get("deepseek-harness"), new AgentProfile(), null, PermissionModes.Default, dsh));

        Assert.Equal(Path.Combine(bin, "node"), command.Executable);
        Assert.Equal([dsh], command.Arguments);
        // The user's older Node comes later, even when the managed folder was already on the path.
        Assert.Equal($"{bin}:/usr/bin:{bin}", ManagedNodeRuntime.PathFor(dsh, $"/usr/bin:{bin}"));
        Assert.Equal("/usr/bin", ManagedNodeRuntime.PathFor("/usr/bin/dsh", "/usr/bin"));
    }

    private static ProcessResult Ok(string output) => new(0, output, "", false);

    private static AgentDefinition Agent(string? node = Range) => new()
    {
        Id = "demo",
        Name = "Demo",
        Detect = new AgentDetect { InstallHints = [new AgentInstallHint { Kind = "npm", Command = "npm install -g demo@latest", Node = node }] },
    };

    private static AgentInstaller Installer(
        Dictionary<string, string[]> tools, ManagedNodeRuntime node, Func<string, string[], ProcessResult> run, bool writable = true) =>
        new(new FakeRunner((file, args, _) => run(file, [.. args])), new FakeLocator(tools), new FakeLoginEnvironment(), () => [], isWindows: false,
            (_, _) => Task.FromResult(writable), managedNode: node);

    /// <summary><paramref name="respond"/> gets the host; null answers 503. The expected checksum is that of <see cref="Archive"/>.</summary>
    private ManagedNodeRuntime Runtime(Func<string, byte[]?> respond, string? registry = null) =>
        new(_dir.Path, isWindows: false, new NodePackage("node-test.tar.gz", Convert.ToHexStringLower(SHA256.HashData(Archive()))),
            new Web(host =>
            {
                _requests.Add(host);
                return respond(host);
            }), () => registry);

    private static readonly byte[] ArchiveBytes = BuildArchive();

    private static byte[] Archive() => ArchiveBytes;

    private static byte[] BuildArchive()
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip))
        {
            foreach (var name in new[] { "node", "npm" })
            {
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "node-test/bin/" + name)
                {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes("#!/bin/sh\n")),
                });
            }
        }
        return output.ToArray();
    }

    private sealed class Web(Func<string, byte[]?> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request.RequestUri!.Host) is { } body
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }
}

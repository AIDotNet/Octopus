using Octopus.Acp.Process;
using Octopus.Agents.Providers;
using Octopus.Core.Agents;
using Octopus.Core.Settings;
using Octopus.Platform;

namespace Octopus.Acp.Tests;

public class AcpLaunchResolverTests
{
    private sealed class FakeLocator(Dictionary<string, string> binaries) : IExecutableLocator
    {
        public IReadOnlyList<string> FindAll(string name, string? pathOverride = null) =>
            binaries.TryGetValue(name, out var full) ? [full] : [];
    }

    private sealed class FakeLoginEnv : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>
            {
                ["PATH"] = "/usr/local/bin:/usr/bin",
            });
    }

    [Theory]
    [InlineData("/bin/sh")]
    [InlineData("/bin/dash")]
    public async Task Host_mode_routes_rpc_children_through_one_host_area(string shell)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "rpi Host areas are Unix-only.");
        if (OperatingSystem.IsWindows()) return;
        Assert.SkipWhen(shell == "/bin/dash" && !File.Exists(shell), "dash is not installed.");
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempAppPaths();
        var binDir = Path.Combine(paths.DataDirectory, "bin with space");
        Directory.CreateDirectory(binDir);
        var fakeRpi = Path.Combine(binDir, "rpi");
        await File.WriteAllTextAsync(fakeRpi, "#!/bin/sh\nprintf '%s|' \"$@\"\n", ct);
        File.SetUnixFileMode(fakeRpi, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var locator = new FakeLocator(new() { ["rpi"] = fakeRpi });
        var resolver = new AcpLaunchResolver(locator, new FakeLoginEnv(), appPaths: paths);
        var def = new AgentDefinition
        {
            Id = "rpi",
            Name = "rpi",
            Detect = new() { Executables = ["rpi"] },
            Acp = new() { Mode = "native", Args = ["--acp"], HostMode = true },
        };
        var install = new AgentInstallation { AgentId = "rpi", Path = fakeRpi, Version = "1.4.0" };

        var plan = await resolver.ResolveAsync(def, install, new AgentSettings(), "/tmp/repo", PermissionModes.Default, cancellationToken: ct);

        Assert.True(plan.Environment.TryGetValue("RPI_BIN", out var wrapper));
        Assert.NotNull(wrapper);
        Assert.True(File.Exists(wrapper));
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(wrapper));
        // The ACP server itself still starts as usual; only its rpc children are re-routed.
        Assert.Equal("--acp", plan.Arguments.Single());

        Assert.Equal("--host|octopus|--mode|rpc|", await RunWrapperAsync(shell, wrapper, ["--mode", "rpc"], ct));
        Assert.Equal("--host|octopus|--mode=rpc|", await RunWrapperAsync(shell, wrapper, ["--mode=rpc"], ct));
        Assert.Equal("--host|custom|--mode|rpc|", await RunWrapperAsync(shell, wrapper, ["--host", "custom", "--mode", "rpc"], ct));
        Assert.Equal("--version|", await RunWrapperAsync(shell, wrapper, ["--version"], ct));

        // Command override with prefix arguments preserves prefix args in the generated wrapper.
        var envRunner = "/usr/bin/env";
        var prefixSettings = new AgentSettings();
        prefixSettings.ProfileOf("rpi").Command = $"{envRunner} RPI_TEST_FLAG=1 \"{fakeRpi}\"";
        var prefixPlan = await resolver.ResolveAsync(def, install, prefixSettings, "/tmp/repo", PermissionModes.Default, cancellationToken: ct);
        Assert.True(prefixPlan.Environment.TryGetValue("RPI_BIN", out var prefixWrapper));
        Assert.NotNull(prefixWrapper);
        Assert.Equal("--host|octopus|--mode|rpc|", await RunWrapperAsync(shell, prefixWrapper, ["--mode", "rpc"], ct));
    }

    private static async Task<string> RunWrapperAsync(string shell, string wrapperPath, string[] args, CancellationToken ct)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(shell)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(wrapperPath);
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }
        using var proc = System.Diagnostics.Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        Assert.Equal(0, proc.ExitCode);
        return stdout;
    }

    [Theory]
    [InlineData("droid", "droid")]
    [InlineData("crow", "crow-cli")]
    public async Task Gateway_settings_reach_the_native_or_adapter_acp_subcommand(string agentId, string executable)
    {
        using var paths = new TempAppPaths();
        var ct = TestContext.Current.CancellationToken;
        var agent = new Octopus.Agents.AgentCatalog(paths).Find(agentId);
        Assert.NotNull(agent);
        var materializer = new ProviderMaterializer(paths, paths.DataDirectory);
        var gateway = new RemoteTunnelProviderSpec
        {
            GrantToken = "test-only",
            Protocol = ProviderProtocol.OpenAIChat,
            Models = [new() { Id = "first" }, new() { Id = "chosen" }],
        };
        var config = materializer.MaterializeTunnel(agent, gateway, "http://127.0.0.1:45111/v1", "chosen");
        var locator = new FakeLocator(new() { [executable] = Path.Combine(paths.DataDirectory, executable) });
        var resolver = new AcpLaunchResolver(locator, new FakeLoginEnv(), appPaths: paths);
        var plan = await resolver.ResolveAsync(agent, null, new AgentSettings(), paths.DataDirectory, PermissionModes.Default,
            accountEnv: config.Environment, unsetEnv: config.UnsetEnvironment, extraArgs: config.ExtraArgs,
            initialModelId: config.ModelPrefix + "chosen", cancellationToken: ct);

        Assert.Equal("oct-tunnel-test-only", plan.Environment[ProviderMaterializer.ProviderKeyEnvName]);
        Assert.DoesNotContain("oct-tunnel-test-only", plan.Arguments);
        if (agentId == "crow")
        {
            var directory = plan.Environment["CROW_CONFIG_DIR"];
            Assert.Equal(["acp", "--config-dir", directory], plan.Arguments);
            Assert.True(File.Exists(Path.Combine(directory, "config.yaml")));
        }
        else
        {
            Assert.NotNull(config.ExtraArgs);
            var settingsFile = config.ExtraArgs[1];
            Assert.Equal(["exec", "--output-format", "acp", "--settings", settingsFile, "--model", "custom:octopus-chosen"], plan.Arguments);
            Assert.True(File.Exists(settingsFile));
        }
    }

    [Fact]
    public async Task Resolves_native_acp_with_env_and_grok_full_access_insertion()
    {
        var locator = new FakeLocator(new() { ["grok"] = "/usr/local/bin/grok" });
        var resolver = new AcpLaunchResolver(locator, new FakeLoginEnv());
        var def = new AgentDefinition
        {
            Id = "grok",
            Name = "Grok",
            Detect = new() { Executables = ["grok"] },
            Acp = new()
            {
                Mode = "native",
                Args = ["agent", "stdio"],
                FullAccessArgs = ["--always-approve"],
                Env = new() { ["GROK_ACP"] = "1" },
                Dialect = "grok",
            },
        };
        var install = new AgentInstallation { AgentId = "grok", Path = "/usr/local/bin/grok", Version = "1.0.0" };
        var plan = await resolver.ResolveAsync(def, install, new AgentSettings(), "/tmp/repo", PermissionModes.Full);

        Assert.Equal("/usr/local/bin/grok", plan.Executable);
        Assert.Equal(["agent", "--always-approve", "stdio"], plan.Arguments);
        Assert.Equal("1", plan.Environment["GROK_ACP"]);
        Assert.Equal("grok", plan.DialectId);
    }

    [Fact]
    public async Task An_agent_in_the_managed_node_folder_finds_that_node_before_the_users()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Uses the Unix layout of an npm prefix.");
        using var paths = new TempAppPaths();
        var bin = Path.Combine(paths.DataDirectory, "node", "v1.0.0", "bin");
        Directory.CreateDirectory(bin);
        await File.WriteAllTextAsync(Path.Combine(bin, "..", ".octopus-node"), "", TestContext.Current.CancellationToken);
        var dsh = Path.Combine(bin, "dsh");
        var definition = new Octopus.Agents.AgentCatalog(paths).Find("deepseek-harness")!;
        var resolver = new AcpLaunchResolver(new FakeLocator(new() { [dsh] = dsh }), new FakeLoginEnv());

        var plan = await resolver.ResolveAsync(definition, new AgentInstallation { AgentId = definition.Id, Path = dsh },
            new AgentSettings(), "/tmp/repo", PermissionModes.Default, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(dsh, plan.Executable);
        Assert.StartsWith(bin + ":", plan.Environment["PATH"], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1.5.14", false)]
    [InlineData("1.5.15", true)]
    public async Task Agy_native_acp_enforces_minimum_version(string version, bool shouldResolve)
    {
        using var paths = new TempAppPaths();
        var definition = new Octopus.Agents.AgentCatalog(paths).Find("agy")!;
        Assert.Equal("1.5.15", definition.Acp!.MinVersion);
        var resolver = new AcpLaunchResolver(new FakeLocator(new() { ["agy"] = "/usr/local/bin/agy" }), new FakeLoginEnv());
        var installation = new AgentInstallation { AgentId = "agy", Path = "/usr/local/bin/agy", Version = version };

        if (!shouldResolve)
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                resolver.ResolveAsync(definition, installation, new AgentSettings(), "/tmp/repo", PermissionModes.Default));
            Assert.Contains("below the minimum ACP version (1.5.15)", ex.Message);
            return;
        }

        var plan = await resolver.ResolveAsync(definition, installation, new AgentSettings(), "/tmp/repo", PermissionModes.Default);
        Assert.Equal("/usr/local/bin/agy", plan.Executable);
        Assert.Contains("acp", plan.Arguments);
    }

    [Fact]
    public async Task Resolves_adapter_local_binary_then_npx_fallback_and_respects_native_only()
    {
        var def = new AgentDefinition
        {
            Id = "claude",
            Name = "Claude Code",
            Acp = new()
            {
                Mode = "adapter",
                Dialect = "claude-acp",
                Adapter = new()
                {
                    RegistryId = "claude-acp",
                    Executables = ["claude-agent-acp"],
                    NpxPackage = "@agentclientprotocol/claude-agent-acp",
                },
            },
        };

        // 1. Local adapter present -> prefers local binary even under NativeOnly.
        var localResolver = new AcpLaunchResolver(
            new FakeLocator(new() { ["claude-agent-acp"] = "/usr/local/bin/claude-agent-acp", ["npx"] = "/usr/local/bin/npx" }),
            new FakeLoginEnv());
        var nativeOnly = new AgentSettings { AcpAdapterPolicy = AcpAdapterPolicy.NativeOnly };
        Assert.True(localResolver.CanLaunchAcp(def, null, nativeOnly));
        var localPlan = await localResolver.ResolveAsync(def, null, nativeOnly, "/tmp/repo", PermissionModes.Default);
        Assert.Equal("/usr/local/bin/claude-agent-acp", localPlan.Executable);

        // 2. Only npx present -> refused under NativeOnly, allowed under UseLocalRunners.
        var npxResolver = new AcpLaunchResolver(
            new FakeLocator(new() { ["npx"] = "/usr/local/bin/npx" }),
            new FakeLoginEnv());
        Assert.False(npxResolver.CanLaunchAcp(def, null, nativeOnly));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            npxResolver.ResolveAsync(def, null, nativeOnly, "/tmp/repo", PermissionModes.Default));

        var runners = new AgentSettings { AcpAdapterPolicy = AcpAdapterPolicy.UseLocalRunners };
        Assert.True(npxResolver.CanLaunchAcp(def, null, runners));
        var npxPlan = await npxResolver.ResolveAsync(def, null, runners, "/tmp/repo", PermissionModes.Default);
        Assert.Equal("/usr/local/bin/npx", npxPlan.Executable);
        Assert.Equal(["-y", "@agentclientprotocol/claude-agent-acp"], npxPlan.Arguments);
        Assert.Equal(TimeSpan.FromSeconds(180), npxPlan.InitializeTimeout);
    }

    private sealed class TempAppPaths : IAppPaths, IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("octopus-acp-test-").FullName;
        public string DataDirectory => Path.Combine(_root, "data");
        public string CacheDirectory => Path.Combine(_root, "cache");
        public void Dispose() { try { Directory.Delete(_root, true); } catch { } }
    }

    [Fact]
    public async Task Prefers_cached_managed_adapter_and_propagates_native_executable_env_var()
    {
        using var paths = new TempAppPaths();
        var registry = new AcpRegistryClient(paths);
        var installer = new AcpAdapterInstaller(paths, registry);

        var binDir = Path.Combine(installer.AdapterRoot("claude"), "npm", "node_modules", ".bin");
        Directory.CreateDirectory(binDir);
        var fakeAdapter = Path.Combine(binDir, OperatingSystem.IsWindows() ? "claude-agent-acp.cmd" : "claude-agent-acp");
        await File.WriteAllTextAsync(fakeAdapter, "#!/bin/sh\n");

        var claudeDef = new Octopus.Agents.AgentCatalog(paths).Find("claude")!;
        Assert.True(claudeDef.Acp!.Adapter!.NpxOmitOptionalWhenInstalled);
        Assert.Equal("CLAUDE_CODE_EXECUTABLE", claudeDef.Acp.Adapter.NativeExecutableEnvVar);

        var resolver = new AcpLaunchResolver(
            new FakeLocator(new()),
            new FakeLoginEnv(),
            adapterInstaller: installer);
        var install = new AgentInstallation { AgentId = "claude", Path = "/opt/claude/bin/claude", Version = "2.1.0" };
        var plan = await resolver.ResolveAsync(claudeDef, install, new AgentSettings(), "/tmp/repo", PermissionModes.Default);

        Assert.Equal(fakeAdapter, plan.Executable);
        Assert.Equal("/opt/claude/bin/claude", plan.Environment["CLAUDE_CODE_EXECUTABLE"]);
        Assert.Equal(TimeSpan.FromSeconds(60), plan.InitializeTimeout);
    }

    [Fact]
    public async Task Adapter_uses_profile_command_override_for_native_executable_env_var()
    {
        using var paths = new TempAppPaths();
        var registry = new AcpRegistryClient(paths);
        var installer = new AcpAdapterInstaller(paths, registry);

        var binDir = Path.Combine(installer.AdapterRoot("claude"), "npm", "node_modules", ".bin");
        Directory.CreateDirectory(binDir);
        var fakeAdapter = Path.Combine(binDir, OperatingSystem.IsWindows() ? "claude-agent-acp.cmd" : "claude-agent-acp");
        await File.WriteAllTextAsync(fakeAdapter, "#!/bin/sh\n");

        var claudeDef = new Octopus.Agents.AgentCatalog(paths).Find("claude")!;
        var resolver = new AcpLaunchResolver(
            new FakeLocator(new() { ["rec"] = "/Users/token/.local/bin/rec" }),
            new FakeLoginEnvWithVar("CLAUDE_CODE_EXECUTABLE", "/stale/shell/claude"),
            adapterInstaller: installer);

        var settings = new AgentSettings();
        settings.Profiles["claude"] = new AgentProfile { Command = "rec" };
        var install = new AgentInstallation { AgentId = "claude", Path = "/opt/claude/bin/claude", Version = "2.1.0" };

        var plan = await resolver.ResolveAsync(claudeDef, install, settings, "/tmp/repo", PermissionModes.Default);

        Assert.Equal(fakeAdapter, plan.Executable);
        Assert.Equal("/Users/token/.local/bin/rec", plan.Environment["CLAUDE_CODE_EXECUTABLE"]);
        Assert.EndsWith("→ rec", plan.SourceLabel);
    }

    [Fact]
    public async Task Adapter_respects_explicit_profile_env_over_profile_command()
    {
        using var paths = new TempAppPaths();
        var registry = new AcpRegistryClient(paths);
        var installer = new AcpAdapterInstaller(paths, registry);

        var binDir = Path.Combine(installer.AdapterRoot("claude"), "npm", "node_modules", ".bin");
        Directory.CreateDirectory(binDir);
        var fakeAdapter = Path.Combine(binDir, OperatingSystem.IsWindows() ? "claude-agent-acp.cmd" : "claude-agent-acp");
        await File.WriteAllTextAsync(fakeAdapter, "#!/bin/sh\n");

        var claudeDef = new Octopus.Agents.AgentCatalog(paths).Find("claude")!;
        var resolver = new AcpLaunchResolver(
            new FakeLocator(new() { ["rec"] = "/Users/token/.local/bin/rec" }),
            new FakeLoginEnv(),
            adapterInstaller: installer);

        var settings = new AgentSettings();
        settings.Profiles["claude"] = new AgentProfile
        {
            Command = "rec",
            Env = new Dictionary<string, string> { ["CLAUDE_CODE_EXECUTABLE"] = "/explicit/bin/claude" },
        };
        var install = new AgentInstallation { AgentId = "claude", Path = "/opt/claude/bin/claude", Version = "2.1.0" };

        var plan = await resolver.ResolveAsync(claudeDef, install, settings, "/tmp/repo", PermissionModes.Default);

        Assert.Equal("/explicit/bin/claude", plan.Environment["CLAUDE_CODE_EXECUTABLE"]);
        Assert.DoesNotContain("→ rec", plan.SourceLabel);
    }

    [Fact]
    public async Task Adapter_wraps_profile_command_with_prefix_arguments_on_unix()
    {
        if (OperatingSystem.IsWindows()) return;

        using var paths = new TempAppPaths();
        var registry = new AcpRegistryClient(paths);
        var installer = new AcpAdapterInstaller(paths, registry);

        var binDir = Path.Combine(installer.AdapterRoot("claude"), "npm", "node_modules", ".bin");
        Directory.CreateDirectory(binDir);
        var fakeAdapter = Path.Combine(binDir, "claude-agent-acp");
        await File.WriteAllTextAsync(fakeAdapter, "#!/bin/sh\n");

        var claudeDef = new Octopus.Agents.AgentCatalog(paths).Find("claude")!;
        var resolver = new AcpLaunchResolver(
            new FakeLocator(new() { ["rec"] = "/Users/token/.local/bin/rec" }),
            new FakeLoginEnv(),
            adapterInstaller: installer);

        var settings = new AgentSettings();
        settings.Profiles["claude"] = new AgentProfile { Command = "rec cli --profile work" };
        var install = new AgentInstallation { AgentId = "claude", Path = "/opt/claude/bin/claude", Version = "2.1.0" };

        var plan = await resolver.ResolveAsync(claudeDef, install, settings, "/tmp/repo", PermissionModes.Default);

        var wrapper = plan.Environment["CLAUDE_CODE_EXECUTABLE"];
        Assert.NotEqual("/Users/token/.local/bin/rec", wrapper);
        Assert.True(File.Exists(wrapper));
        var content = await File.ReadAllTextAsync(wrapper);
        Assert.Contains("exec /Users/token/.local/bin/rec cli --profile work \"$@\"", content);
    }

    [Fact]
    public async Task Native_acp_resolves_profile_command_from_path_with_prefix_args()
    {
        var locator = new FakeLocator(new() { ["my-grok"] = "/Users/token/.local/bin/my-grok" });
        var resolver = new AcpLaunchResolver(locator, new FakeLoginEnv());
        var def = new AgentDefinition
        {
            Id = "grok",
            Name = "Grok",
            Detect = new() { Executables = ["grok"] },
            Acp = new()
            {
                Mode = "native",
                Args = ["agent", "stdio"],
                Dialect = "grok",
            },
        };
        var settings = new AgentSettings();
        settings.Profiles["grok"] = new AgentProfile { Command = "my-grok --profile work" };

        var plan = await resolver.ResolveAsync(def, null, settings, "/tmp/repo", PermissionModes.Default);

        Assert.Equal("/Users/token/.local/bin/my-grok", plan.Executable);
        Assert.Equal(["--profile", "work", "agent", "stdio"], plan.Arguments);
    }

    [Fact]
    public async Task Codex_adapter_preserves_explicit_third_party_env_passes_codex_path_and_injects_initial_model()
    {
        using var paths = new TempAppPaths();
        var registry = new AcpRegistryClient(paths);
        var installer = new AcpAdapterInstaller(paths, registry);

        var binDir = Path.Combine(installer.AdapterRoot("codex"), "npm", "node_modules", ".bin");
        Directory.CreateDirectory(binDir);
        var fakeAdapter = Path.Combine(binDir, OperatingSystem.IsWindows() ? "codex-acp.cmd" : "codex-acp");
        await File.WriteAllTextAsync(fakeAdapter, "#!/bin/sh\n");

        var codexDef = new Octopus.Agents.AgentCatalog(paths).Find("codex")!;
        Assert.Equal("CODEX_PATH", codexDef.Acp!.Adapter!.NativeExecutableEnvVar);
        Assert.False(codexDef.Acp.Adapter.ResolveWindowsBatchShim);
        Assert.Contains(codexDef.Capabilities.Env!.Known, v => v.Name == "OPENAI_BASE_URL");

        var resolver = new AcpLaunchResolver(
            new FakeLocator(new()),
            new FakeLoginEnvWithVar("OPENAI_API_KEY", "sk-shell-stale"),
            adapterInstaller: installer);

        var settings = new AgentSettings();
        settings.Profiles["codex"] = new AgentProfile
        {
            Env = new Dictionary<string, string>
            {
                ["OPENAI_API_KEY"] = "sk-third-party",
                ["OPENAI_BASE_URL"] = "http://127.0.0.1:3425/backend-api/codex",
            },
            Features = new Dictionary<string, string>
            {
                ["codexHome"] = "/tmp/custom-codex",
            },
        };
        var install = new AgentInstallation { AgentId = "codex", Path = "/usr/local/bin/codex", Version = "0.171.0" };

        // Even when account isolation passes unsetEnv for OPENAI_API_KEY and CODEX_HOME, explicit profile/feature env MUST win!
        var plan = await resolver.ResolveAsync(
            codexDef,
            install,
            settings,
            "/tmp/repo",
            PermissionModes.Default,
            accountEnv: null,
            unsetEnv: ["OPENAI_API_KEY", "CODEX_HOME"],
            initialModelId: "deepseek-v4-pro",
            initialEffortId: "high");

        Assert.Equal(fakeAdapter, plan.Executable);
        Assert.Equal("/usr/local/bin/codex", plan.Environment["CODEX_PATH"]);
        Assert.Equal("sk-third-party", plan.Environment["OPENAI_API_KEY"]);
        Assert.Equal("http://127.0.0.1:3425/backend-api/codex", plan.Environment["OPENAI_BASE_URL"]);
        Assert.Equal("/tmp/custom-codex", plan.Environment["CODEX_HOME"]);
        Assert.DoesNotContain("OPENAI_API_KEY", plan.UnsetEnvironment);
        Assert.DoesNotContain("CODEX_HOME", plan.UnsetEnvironment);
        Assert.Contains("\"model\":\"deepseek-v4-pro\"", plan.Environment["CODEX_CONFIG"]);
        Assert.Contains("\"model_reasoning_effort\":\"high\"", plan.Environment["CODEX_CONFIG"]);
    }

    [Fact]
    public async Task Codex_adapter_injects_browser_access_host_environment()
    {
        using var paths = new TempAppPaths();
        using var browserAccessHost = new Octopus.Agents.Providers.CodexBrowserAccessHost(paths);
        var registry = new AcpRegistryClient(paths);
        var installer = new AcpAdapterInstaller(paths, registry);

        var binDir = Path.Combine(installer.AdapterRoot("codex"), "npm", "node_modules", ".bin");
        Directory.CreateDirectory(binDir);
        var fakeAdapter = Path.Combine(binDir, OperatingSystem.IsWindows() ? "codex-acp.cmd" : "codex-acp");
        await File.WriteAllTextAsync(fakeAdapter, "#!/bin/sh\n", TestContext.Current.CancellationToken);

        var codexDef = new Octopus.Agents.AgentCatalog(paths).Find("codex")!;
        var resolver = new AcpLaunchResolver(
            new FakeLocator(new()),
            new FakeLoginEnv(),
            adapterInstaller: installer,
            codexBrowserAccessHost: browserAccessHost);

        var install = new AgentInstallation { AgentId = "codex", Path = "/usr/local/bin/codex", Version = "0.171.0" };
        var plan = await resolver.ResolveAsync(
            codexDef,
            install,
            new AgentSettings(),
            "/tmp/repo",
            PermissionModes.Default,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(browserAccessHost.IsRunning);
        Assert.Equal(browserAccessHost.PipePath, plan.Environment[Octopus.Agents.Providers.CodexBrowserAccessHost.PipePathEnv]);
        Assert.Equal(browserAccessHost.ExecutorId, plan.Environment[Octopus.Agents.Providers.CodexBrowserAccessHost.ExecutorIdEnv]);
        Assert.Equal(browserAccessHost.VerifyingIdentityBase64, plan.Environment[Octopus.Agents.Providers.CodexBrowserAccessHost.VerifyingIdentityEnv]);
    }

    [Fact]
    public async Task Native_acp_enforces_min_version_and_allows_profile_command_override()
    {
        var locator = new FakeLocator(new()
        {
            ["my-agent"] = "/usr/local/bin/my-agent",
            ["custom-agent"] = "/opt/bin/custom-agent",
        });
        var resolver = new AcpLaunchResolver(locator, new FakeLoginEnv());
        var def = new AgentDefinition
        {
            Id = "my-agent",
            Name = "MyAgent",
            Detect = new() { Executables = ["my-agent"] },
            Acp = new()
            {
                Mode = "native",
                MinVersion = "1.5.0",
                Args = ["acp"],
            },
        };

        var oldInstall = new AgentInstallation { AgentId = "my-agent", Path = "/usr/local/bin/my-agent", Version = "1.4.9" };
        Assert.False(resolver.CanLaunchAcp(def, oldInstall, new AgentSettings()));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            resolver.ResolveAsync(def, oldInstall, new AgentSettings(), "/tmp/repo", PermissionModes.Default));
        Assert.Contains("1.5.0", ex.Message);

        var okInstall = new AgentInstallation { AgentId = "my-agent", Path = "/usr/local/bin/my-agent", Version = "1.5.0" };
        Assert.True(resolver.CanLaunchAcp(def, okInstall, new AgentSettings()));
        var okPlan = await resolver.ResolveAsync(def, okInstall, new AgentSettings(), "/tmp/repo", PermissionModes.Default);
        Assert.Equal("/usr/local/bin/my-agent", okPlan.Executable);

        // Explicit profile.Command override bypasses detected version gate.
        var overrideSettings = new AgentSettings();
        overrideSettings.Profiles["my-agent"] = new AgentProfile { Command = "custom-agent" };
        Assert.True(resolver.CanLaunchAcp(def, oldInstall, overrideSettings));
        var overridePlan = await resolver.ResolveAsync(def, oldInstall, overrideSettings, "/tmp/repo", PermissionModes.Default);
        Assert.Equal("/opt/bin/custom-agent", overridePlan.Executable);
    }

    [Fact]
    public async Task Resolves_remote_websocket_and_streamable_http_launch_plans()
    {
        var resolver = new AcpLaunchResolver(new FakeLocator(new()), new FakeLoginEnv());
        var wsDef = new AgentDefinition
        {
            Id = "remote-ws",
            Name = "Remote WS",
            Acp = new()
            {
                Mode = "native",
                Transport = "websocket",
                Endpoint = "wss://acp.example.com:8443/v1",
                Headers = new() { ["Authorization"] = "Bearer tok-1" },
                Dialect = "generic",
            },
        };

        Assert.True(resolver.CanLaunchAcp(wsDef, null, new AgentSettings()));
        var plan = await resolver.ResolveAsync(wsDef, null, new AgentSettings(), "/tmp/repo", PermissionModes.Default);
        Assert.Equal("websocket", plan.Transport);
        Assert.Equal("wss://acp.example.com:8443/v1", plan.Endpoint);
        Assert.Equal("Bearer tok-1", plan.Headers!["Authorization"]);
        Assert.Equal("websocket acp.example.com:8443", plan.SourceLabel);

        var badHttpDef = new AgentDefinition
        {
            Id = "remote-bad",
            Name = "Remote Bad",
            Acp = new() { Mode = "native", Transport = "http", Endpoint = "" },
        };
        Assert.False(resolver.CanLaunchAcp(badHttpDef, null, new AgentSettings()));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            resolver.ResolveAsync(badHttpDef, null, new AgentSettings(), "/tmp/repo", PermissionModes.Default));
    }

    [Fact]
    public async Task Pi_native_acp_used_when_version_meets_minimum()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempAppPaths();
        var definition = new Octopus.Agents.AgentCatalog(paths).Find("pi")!;
        var resolver = new AcpLaunchResolver(new FakeLocator(new() { ["pi"] = "/usr/local/bin/pi" }), new FakeLoginEnv());
        var installation = new AgentInstallation { AgentId = "pi", Path = "/usr/local/bin/pi", Version = "0.99.0" };

        Assert.True(resolver.CanLaunchAcp(definition, installation, new AgentSettings()));
        var plan = await resolver.ResolveAsync(
            definition,
            installation,
            new AgentSettings(),
            "/tmp/repo",
            PermissionModes.Default,
            cancellationToken: ct);
        Assert.Equal("/usr/local/bin/pi", plan.Executable);
        Assert.Equal("pi-rpc", plan.Transport);
        Assert.Equal("1", plan.Environment["PI_SKIP_VERSION_CHECK"]);
    }

    [Fact]
    public async Task Pi_below_min_version_falls_back_to_pi_acp_adapter_with_stdio_transport()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempAppPaths();
        var definition = new Octopus.Agents.AgentCatalog(paths).Find("pi")!;
        var resolver = new AcpLaunchResolver(
            new FakeLocator(new() { ["pi"] = "/usr/local/bin/pi", ["pi-acp"] = "/usr/local/bin/pi-acp" }),
            new FakeLoginEnv());
        var installation = new AgentInstallation { AgentId = "pi", Path = "/usr/local/bin/pi", Version = "0.73.1" };
        var settings = new AgentSettings { AcpAdapterPolicy = AcpAdapterPolicy.UseLocalRunners };

        Assert.True(resolver.CanLaunchAcp(definition, installation, settings));
        var plan = await resolver.ResolveAsync(
            definition,
            installation,
            settings,
            "/tmp/repo",
            PermissionModes.Default,
            cancellationToken: ct);
        Assert.Equal("/usr/local/bin/pi-acp", plan.Executable);
        Assert.Equal("stdio", plan.Transport);
        Assert.Equal("/usr/local/bin/pi", plan.Environment["PI_ACP_PI_COMMAND"]);
    }

    [Fact]
    public async Task Pi_below_min_version_native_only_without_adapter_fails_with_upgrade_message()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempAppPaths();
        var definition = new Octopus.Agents.AgentCatalog(paths).Find("pi")!;
        var resolver = new AcpLaunchResolver(
            new FakeLocator(new() { ["pi"] = "/usr/local/bin/pi" }),
            new FakeLoginEnv());
        var installation = new AgentInstallation { AgentId = "pi", Path = "/usr/local/bin/pi", Version = "0.73.1" };
        var settings = new AgentSettings { AcpAdapterPolicy = AcpAdapterPolicy.NativeOnly };

        Assert.False(resolver.CanLaunchAcp(definition, installation, settings));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            resolver.ResolveAsync(definition, installation, settings, "/tmp/repo", PermissionModes.Default, cancellationToken: ct));
        Assert.Contains("0.73.1", ex.Message);
        Assert.Contains("0.99.0", ex.Message);
        Assert.Contains("upgrade", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Codex_launch_resolution_resyncs_isolated_codex_home_before_spawn()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempAppPaths();
        var fakeHome = Path.Combine(paths.DataDirectory, "home");
        var nativeCodexDir = Path.Combine(fakeHome, ".codex");
        Directory.CreateDirectory(nativeCodexDir);
        var nativeConfig = Path.Combine(nativeCodexDir, "config.toml");
        const string pipeA = @"\\.\pipe\codex-computer-use-1111";
        const string pipeB = @"\\.\pipe\codex-computer-use-2222";

        await File.WriteAllTextAsync(
            nativeConfig,
            $$"""
            [mcp_servers.node_repl]
            command = "node_repl.exe"

            [mcp_servers.node_repl.env]
            SKY_CUA_NATIVE_PIPE_DIRECTORY = "{{pipeA.Replace("\\", "\\\\", StringComparison.Ordinal)}}"
            """,
            ct);

        var codex = new Octopus.Agents.AgentCatalog(paths).Find("codex")!;
        var materializer = new ProviderMaterializer(paths, fakeHome);
        var provider = new ModelProviderRecord
        {
            Id = "codex-acp-sync",
            Name = "Relay",
            Protocol = ProviderProtocol.OpenAIResponses,
            BaseUrl = "https://relay.example/v1",
            Models = [new ManagedModelSpec { Id = "gpt-5.4", Enabled = true }],
        };
        var mat = materializer.Materialize(codex, provider, "sk-codex");
        var isolatedConfig = Path.Combine(mat.Environment["CODEX_HOME"], "config.toml");
        Assert.Equal(pipeA, CodexNativeConfigSync.TryReadSkyCuaPipe(isolatedConfig));

        await File.WriteAllTextAsync(
            nativeConfig,
            $$"""
            [mcp_servers.node_repl]
            command = "node_repl.exe"

            [mcp_servers.node_repl.env]
            SKY_CUA_NATIVE_PIPE_DIRECTORY = "{{pipeB.Replace("\\", "\\\\", StringComparison.Ordinal)}}"
            """,
            ct);

        var locator = new FakeLocator(new() { ["codex-acp"] = "/usr/local/bin/codex-acp" });
        var resolver = new AcpLaunchResolver(locator, new FakeLoginEnv(), providerMaterializer: materializer);
        var plan = await resolver.ResolveAsync(
            codex,
            new AgentInstallation { AgentId = "codex", Path = "/usr/local/bin/codex" },
            new AgentSettings(),
            paths.DataDirectory,
            PermissionModes.Default,
            accountEnv: mat.Environment,
            cancellationToken: ct);

        Assert.Equal(mat.Environment["CODEX_HOME"], plan.Environment["CODEX_HOME"]);
        Assert.Equal(pipeB, CodexNativeConfigSync.TryReadSkyCuaPipe(isolatedConfig));
    }

    private sealed class FakeLoginEnvWithVar(string key, string value) : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>
            {
                ["PATH"] = "/usr/local/bin:/usr/bin",
                [key] = value,
            });
    }
}

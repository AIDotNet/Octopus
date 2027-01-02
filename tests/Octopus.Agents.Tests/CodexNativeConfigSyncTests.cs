using Octopus.Agents.Mcp;
using Octopus.Agents.Providers;
using Octopus.Core.Agents;
using Octopus.Core.Mcp;
using Octopus.Platform;

namespace Octopus.Agents.Tests;

public sealed class CodexNativeConfigSyncTests : IDisposable
{
    private readonly string _tempDir;
    private readonly FixedAppPaths _paths;
    private readonly AgentCatalog _catalog;
    private readonly string _fakeHome;
    private readonly string _nativeCodexDir;
    private readonly string _nativeConfigPath;

    public CodexNativeConfigSyncTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "octopus-codex-cua-sync-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _paths = new FixedAppPaths(Path.Combine(_tempDir, "app"));
        _catalog = new AgentCatalog(_paths);
        _fakeHome = Path.Combine(_tempDir, "home");
        _nativeCodexDir = Path.Combine(_fakeHome, ".codex");
        Directory.CreateDirectory(_nativeCodexDir);
        _nativeConfigPath = Path.Combine(_nativeCodexDir, "config.toml");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch (IOException) { }
    }

    private static ModelProviderRecord ThirdPartyProvider() => new()
    {
        Id = "codex-relay",
        Name = "Third Party Relay",
        Protocol = ProviderProtocol.OpenAIResponses,
        BaseUrl = "https://relay.example/v1",
        Models = [new ManagedModelSpec { Id = "gpt-5.4", Enabled = true }],
        Headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["X-Tenant"] = "demo" },
    };

    [Fact]
    public void SyncIsolatedCodexConfig_updates_rotated_pipe_and_preserves_octopus_provider_header()
    {
        const string pipeA = @"\\.\pipe\codex-computer-use-11111111-1111-1111-1111-111111111111";
        const string pipeB = @"\\.\pipe\codex-computer-use-22222222-2222-2222-2222-222222222222";

        File.WriteAllText(_nativeConfigPath,
            $$"""
            [mcp_servers.node_repl]
            command = "C:\\Codex\\node_repl.exe"

            [mcp_servers.node_repl.env]
            SKY_CUA_NATIVE_PIPE_DIRECTORY = "{{pipeA.Replace("\\", "\\\\", StringComparison.Ordinal)}}"

            [projects."/work/demo"]
            trust_level = "trusted"
            """);

        var materializer = new ProviderMaterializer(_paths, _fakeHome)
        {
            WindowsPipeEnumerator = () => [],
        };
        var codex = _catalog.Find("codex")!;
        var result = materializer.Materialize(codex, ThirdPartyProvider(), "sk-test");
        var isolatedHome = result.Environment["CODEX_HOME"];
        var isolatedConfig = Path.Combine(isolatedHome, "config.toml");

        Assert.Equal(pipeA, CodexNativeConfigSync.TryReadSkyCuaPipe(isolatedConfig));

        // Codex Desktop restarts and rotates SKY_CUA_NATIVE_PIPE_DIRECTORY in native ~/.codex/config.toml.
        File.WriteAllText(_nativeConfigPath,
            $$"""
            [mcp_servers.node_repl]
            command = "C:\\Codex\\node_repl.exe"

            [mcp_servers.node_repl.env]
            SKY_CUA_NATIVE_PIPE_DIRECTORY = "{{pipeB.Replace("\\", "\\\\", StringComparison.Ordinal)}}"

            [projects."/work/demo"]
            trust_level = "trusted"
            """);

        Assert.True(materializer.SyncIsolatedCodexConfig(isolatedHome));
        Assert.False(materializer.SyncIsolatedCodexConfig(isolatedHome), "Second sync with unchanged content must be a no-op.");

        var updatedToml = File.ReadAllText(isolatedConfig);
        Assert.Equal(pipeB, CodexNativeConfigSync.TryReadSkyCuaPipe(isolatedConfig));
        Assert.Contains("model_provider = \"octopus\"", updatedToml);
        Assert.Contains("base_url = \"https://relay.example/v1\"", updatedToml);
        Assert.Contains("\"X-Tenant\" = \"demo\"", updatedToml);
        Assert.Contains("[projects.\"/work/demo\"]", updatedToml);
        Assert.DoesNotContain(pipeA.Replace("\\", "\\\\", StringComparison.Ordinal), updatedToml);
    }

    [Fact]
    public void SyncIsolatedCodexConfig_migrates_legacy_unmarked_overlay_without_clobbering_provider_section()
    {
        const string oldPipe = @"\\.\pipe\codex-computer-use-aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        const string newPipe = @"\\.\pipe\codex-computer-use-bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";

        var isolatedHome = Path.Combine(_paths.DataDirectory, "provider-homes", "codex", "legacy-provider");
        Directory.CreateDirectory(isolatedHome);
        var isolatedConfig = Path.Combine(isolatedHome, "config.toml");
        File.WriteAllText(isolatedConfig,
            $$"""
            # Managed by Octopus (provider overlay — native ~/.codex/config.toml is untouched)
            cli_auth_credentials_store = "file"
            model_provider = "octopus"
            model = "gpt-5.4"

            [model_providers.octopus]
            name = "Legacy Relay"
            base_url = "https://legacy-relay.example/v1"
            env_key = "OCTOPUS_PROVIDER_KEY"
            wire_api = "responses"
            requires_openai_auth = false

            [mcp_servers.node_repl]
            command = "node_repl.exe"

            [mcp_servers.node_repl.env]
            SKY_CUA_NATIVE_PIPE_DIRECTORY = "{{oldPipe.Replace("\\", "\\\\", StringComparison.Ordinal)}}"
            """);

        File.WriteAllText(_nativeConfigPath,
            $$"""
            [mcp_servers.node_repl]
            command = "node_repl.exe"

            [mcp_servers.node_repl.env]
            SKY_CUA_NATIVE_PIPE_DIRECTORY = "{{newPipe.Replace("\\", "\\\\", StringComparison.Ordinal)}}"
            """);

        Assert.True(CodexNativeConfigSync.SyncIsolatedCodexConfig(isolatedHome, _nativeConfigPath, () => []));
        var updated = File.ReadAllText(isolatedConfig);
        Assert.Equal(newPipe, CodexNativeConfigSync.TryReadSkyCuaPipe(isolatedConfig));
        Assert.Contains("base_url = \"https://legacy-relay.example/v1\"", updated);
        Assert.Contains(CodexNativeConfigSync.NativeSectionsMarker, updated);
        Assert.DoesNotContain(oldPipe.Replace("\\", "\\\\", StringComparison.Ordinal), updated);
    }

    [Fact]
    public void SyncIsolatedCodexConfig_never_modifies_unmanaged_codex_home_or_native_config()
    {
        var userCustomHome = Path.Combine(_tempDir, "custom-codex-home");
        Directory.CreateDirectory(userCustomHome);
        var customConfig = Path.Combine(userCustomHome, "config.toml");
        const string original = "model_provider = \"openai\"\n";
        File.WriteAllText(customConfig, original);
        File.WriteAllText(_nativeConfigPath, "[mcp_servers.node_repl]\ncommand = \"node_repl.exe\"\n");

        Assert.False(CodexNativeConfigSync.SyncIsolatedCodexConfig(userCustomHome, _nativeConfigPath, () => []));
        Assert.Equal(original, File.ReadAllText(customConfig));
        Assert.False(CodexNativeConfigSync.SyncIsolatedCodexConfig(_nativeCodexDir, _nativeConfigPath, () => []));
    }

    [Fact]
    public void Materialize_codex_substitutes_single_active_windows_pipe_when_native_config_pipe_is_stale()
    {
        const string staleNativePipe = @"\\.\pipe\codex-computer-use-11111111-0000-0000-0000-000000000001";
        const string liveActivePipeName = "codex-computer-use-22222222-0000-0000-0000-000000000002";
        const string expectedLivePipe = @"\\.\pipe\" + liveActivePipeName;

        File.WriteAllText(_nativeConfigPath,
            $$"""
            [mcp_servers.node_repl]
            command = "node_repl.exe"

            [mcp_servers.node_repl.env]
            SKY_CUA_NATIVE_PIPE_DIRECTORY = "{{staleNativePipe.Replace("\\", "\\\\", StringComparison.Ordinal)}}"
            """);

        var materializer = new ProviderMaterializer(_paths, _fakeHome)
        {
            WindowsPipeEnumerator = () => [liveActivePipeName],
        };

        var result = materializer.Materialize(_catalog.Find("codex")!, ThirdPartyProvider(), "sk-live");
        var isolatedConfig = Path.Combine(result.Environment["CODEX_HOME"], "config.toml");

        Assert.Equal(expectedLivePipe, CodexNativeConfigSync.TryReadSkyCuaPipe(isolatedConfig));
    }

    [Fact]
    public void ResolveLiveSkyCuaPipe_keeps_configured_value_when_alive_ambiguous_or_non_pipe_path()
    {
        const string configured = @"\\.\pipe\codex-computer-use-1111";
        const string otherA = "codex-computer-use-2222";
        const string otherB = "codex-computer-use-3333";

        // Configured pipe is active -> keep it even if another pipe exists.
        Assert.Equal(
            configured,
            CodexNativeConfigSync.ResolveLiveSkyCuaPipe(configured, () => ["codex-computer-use-1111", otherA]));

        // Configured pipe is dead, two active pipes -> ambiguous, keep configured.
        Assert.Equal(
            configured,
            CodexNativeConfigSync.ResolveLiveSkyCuaPipe(configured, () => [otherA, otherB]));

        // Configured pipe is dead, zero active pipes -> keep configured.
        Assert.Equal(
            configured,
            CodexNativeConfigSync.ResolveLiveSkyCuaPipe(configured, () => []));

        // Non-pipe directory path (e.g. macOS Unix socket directory) -> untouched.
        const string macSocketDir = "/tmp/codex-computer-use-abc";
        Assert.Equal(
            macSocketDir,
            CodexNativeConfigSync.ResolveLiveSkyCuaPipe(macSocketDir, () => [otherA]));
    }

    [Theory]
    [InlineData("[mcp_servers.node_repl.env]\nSKY_CUA_NATIVE_PIPE_DIRECTORY = \"\\\\\\\\.\\\\pipe\\\\codex-computer-use-old\"\n")]
    [InlineData("[mcp_servers.\"node_repl\".env]\nSKY_CUA_NATIVE_PIPE_DIRECTORY = '\\\\.\\pipe\\codex-computer-use-old'\n")]
    [InlineData("[mcp_servers.node_repl]\nenv.SKY_CUA_NATIVE_PIPE_DIRECTORY = \"\\\\\\\\.\\\\pipe\\\\codex-computer-use-old\"\n")]
    [InlineData("[mcp_servers.node_repl]\ncommand = \"node_repl.exe\"\nenv = { FOO = \"bar\", SKY_CUA_NATIVE_PIPE_DIRECTORY = \"\\\\\\\\.\\\\pipe\\\\codex-computer-use-old\" }\n")]
    public void PatchSkyCuaPipeInToml_updates_all_supported_toml_shapes(string inputToml)
    {
        const string livePipe = @"\\.\pipe\codex-computer-use-new";
        var patched = CodexNativeConfigSync.PatchSkyCuaPipeInToml(inputToml, livePipe);

        Assert.Equal(livePipe, CodexNativeConfigSync.TryReadSkyCuaPipeFromText(patched));
        Assert.DoesNotContain("codex-computer-use-old", patched, StringComparison.Ordinal);
    }

    [Fact]
    public void McpConfigInjector_refreshes_imported_node_repl_pipe_dynamically()
    {
        const string staleImportedPipe = @"\\.\pipe\codex-computer-use-old-imported";
        const string nativePipe = @"\\.\pipe\codex-computer-use-live-native";

        File.WriteAllText(_nativeConfigPath,
            $$"""
            [mcp_servers.node_repl]
            command = "node_repl.exe"

            [mcp_servers.node_repl.env]
            SKY_CUA_NATIVE_PIPE_DIRECTORY = "{{nativePipe.Replace("\\", "\\\\", StringComparison.Ordinal)}}"
            """);

        var record = new McpServerRecord
        {
            Name = "node_repl",
            Enabled = true,
            Command = "node_repl.exe",
            AssignMode = McpAssignModes.All,
            Env = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [CodexNativeConfigSync.SkyCuaNativePipeDirectoryEnv] = staleImportedPipe,
            },
        };

        var injector = new McpConfigInjector(_nativeConfigPath, () => []);
        var resolved = injector.ResolveForAgent([record], "codex");

        var cfg = Assert.Single(resolved);
        Assert.Equal(nativePipe, cfg.Env[CodexNativeConfigSync.SkyCuaNativePipeDirectoryEnv]);
        Assert.Equal(staleImportedPipe, record.Env[CodexNativeConfigSync.SkyCuaNativePipeDirectoryEnv]);

        var legacy = new AcpMcpServerConfig
        {
            Name = "node_repl",
            Enabled = true,
            Command = "node_repl.exe",
            Env = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [CodexNativeConfigSync.SkyCuaNativePipeDirectoryEnv] = staleImportedPipe,
            },
        };
        var filtered = McpConfigInjector.FilterLegacyAcpServers([legacy], null, _nativeConfigPath, () => []);
        Assert.Equal(nativePipe, Assert.Single(filtered).Env[CodexNativeConfigSync.SkyCuaNativePipeDirectoryEnv]);
        Assert.Equal(staleImportedPipe, legacy.Env[CodexNativeConfigSync.SkyCuaNativePipeDirectoryEnv]);
    }

    [Fact]
    public async Task CodexNativeConfigWatcher_mirrors_native_config_changes_to_isolated_homes()
    {
        var ct = TestContext.Current.CancellationToken;
        const string pipeA = @"\\.\pipe\codex-computer-use-aaaa";
        const string pipeB = @"\\.\pipe\codex-computer-use-bbbb";

        File.WriteAllText(_nativeConfigPath,
            $$"""
            [mcp_servers.node_repl]
            command = "node_repl.exe"

            [mcp_servers.node_repl.env]
            SKY_CUA_NATIVE_PIPE_DIRECTORY = "{{pipeA.Replace("\\", "\\\\", StringComparison.Ordinal)}}"
            """);

        var materializer = new ProviderMaterializer(_paths, _fakeHome)
        {
            WindowsPipeEnumerator = () => [],
        };
        var isolatedHome = materializer.Materialize(_catalog.Find("codex")!, ThirdPartyProvider(), "sk-watch")
            .Environment["CODEX_HOME"];
        var isolatedConfig = Path.Combine(isolatedHome, "config.toml");
        Assert.Equal(pipeA, CodexNativeConfigSync.TryReadSkyCuaPipe(isolatedConfig));

        var syncedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new CodexNativeConfigWatcher(materializer, _fakeHome, TimeSpan.FromMilliseconds(40));
        watcher.Synced += (_, _) => syncedTcs.TrySetResult();
        watcher.Start();

        File.WriteAllText(_nativeConfigPath,
            $$"""
            [mcp_servers.node_repl]
            command = "node_repl.exe"

            [mcp_servers.node_repl.env]
            SKY_CUA_NATIVE_PIPE_DIRECTORY = "{{pipeB.Replace("\\", "\\\\", StringComparison.Ordinal)}}"
            """);

        await syncedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(pipeB, CodexNativeConfigSync.TryReadSkyCuaPipe(isolatedConfig));
    }

    [Fact]
    public void ExtractSafeSections_preserves_multiline_arrays_and_trailing_pipe_separator()
    {
        const string stalePipeWithSlash = @"\\.\pipe\codex-computer-use-old\";
        const string expectedLivePipe = @"\\.\pipe\codex-computer-use-live\";

        File.WriteAllText(_nativeConfigPath,
            $$"""
            [model_providers.secret]
            api_key = "should-not-copy"

            [mcp_servers.node_repl]
            command = "node_repl.exe"
            args = [
                ["--nested"]
            ]

            [mcp_servers.node_repl.env]
            SKY_CUA_NATIVE_PIPE_DIRECTORY = "{{stalePipeWithSlash.Replace("\\", "\\\\", StringComparison.Ordinal)}}"
            """);

        var extracted = CodexNativeConfigSync.ExtractSafeSections(_nativeConfigPath, () => ["codex-computer-use-live"]);
        Assert.Contains("[\"--nested\"]", extracted, StringComparison.Ordinal);
        Assert.DoesNotContain("should-not-copy", extracted, StringComparison.Ordinal);
        Assert.Equal(expectedLivePipe, CodexNativeConfigSync.TryReadSkyCuaPipeFromText(extracted));
        Assert.False(CodexNativeConfigSync.SyncIsolatedCodexConfig(_tempDir, "", () => []));
    }

    [Fact]
    public void SyncIsolatedCodexConfig_preserves_crlf_headers_without_spurious_rewrite()
    {
        var isolatedHome = Path.Combine(_tempDir, "isolated-crlf");
        Directory.CreateDirectory(isolatedHome);
        var isolatedConfig = Path.Combine(isolatedHome, "config.toml");

        const string nativeToml = "[mcp_servers.demo]\r\ncommand = \"demo.exe\"\r\n";
        File.WriteAllText(_nativeConfigPath, nativeToml);

        var header = "# Octopus managed Codex provider overlay (third-party)\r\n"
            + "model_provider = \"octopus\"\r\n"
            + "model = \"gpt-5\"\r\n"
            + "\r\n"
            + "[model_providers.octopus]\r\n"
            + "name = \"Octopus\"\r\n";
        var initial = CodexNativeConfigSync.ComposeManagedConfig(
            header,
            CodexNativeConfigSync.ExtractSafeSections(_nativeConfigPath, () => []));
        File.WriteAllText(isolatedConfig, initial);

        Assert.False(CodexNativeConfigSync.SyncIsolatedCodexConfig(isolatedHome, _nativeConfigPath, () => []));
        Assert.Equal(initial, File.ReadAllText(isolatedConfig));
    }
}

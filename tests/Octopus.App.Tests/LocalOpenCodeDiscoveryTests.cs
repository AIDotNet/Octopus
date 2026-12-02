using Avalonia.Headless.XUnit;
using Octopus.Acp.Process;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Composition;
using Octopus.Core.Agents;
using Octopus.Core.Settings;
using Octopus.Platform;
using Octopus.Platform.Windows;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class LocalOpenCodeDiscoveryTests
{
    [AvaloniaTheory, FreshApp]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Desktop_bundled_cli_is_found_after_a_standalone_install_and_reaches_native_entrypoints(bool standaloneOnPath)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("octopus-opencode-discovery-").FullName;
        try
        {
            var paths = new Paths(root);
            var definition = new AgentCatalog(paths).Find("opencode")!;
            var desktopDirectory = Assert.Single(definition.Detect.ExtraDirs, d => d.Contains("ai.opencode.desktop", StringComparison.Ordinal));
            var resources = Path.GetFullPath(AgentSearchPaths.Expand(desktopDirectory, root, name => name == "LOCALAPPDATA" ? root : null));
            Directory.CreateDirectory(resources);
            var executable = Path.Combine(resources, "opencode-cli.exe");
            await File.WriteAllTextAsync(executable, "probe fixture", TestContext.Current.CancellationToken);
            var gui = Path.Combine(Path.GetDirectoryName(resources)!, "OpenCode.exe");
            await File.WriteAllTextAsync(gui, "not a CLI", TestContext.Current.CancellationToken);
            var standaloneDirectory = Path.Combine(root, "standalone");
            if (standaloneOnPath)
            {
                Directory.CreateDirectory(standaloneDirectory);
                executable = Path.Combine(standaloneDirectory, "opencode.exe");
                await File.WriteAllTextAsync(executable, "standalone CLI", TestContext.Current.CancellationToken);
            }
            // Scan only the expanded stable directory, not the desktop GUI or abandoned updater directories.
            definition.Detect.ExtraDirs = [resources];
            var catalog = new Catalog(definition);
            var runner = new VersionRunner(executable);
            var locator = new WindowsExecutableLocator(".exe;.cmd");
            var login = new FixedLogin(standaloneOnPath ? standaloneDirectory : "");
            var scanner = new AgentScanner(catalog, locator, runner, login, paths, () => []);
            using var dialog = new NewBotDialogViewModel(catalog, scanner, AppHost.Get<ISettingsStore>());
            Assert.Empty(dialog.AgentOptions);
            var install = Assert.Single((await scanner.ScanAsync(TestContext.Current.CancellationToken)).Installations);
            Assert.Equal(executable, install.Path);
            Assert.Equal("2.2.5", install.Version);
            Assert.Equal(executable, Assert.Single(runner.Executables));

            Frames.Pump();
            Assert.Equal("opencode", Assert.Single(dialog.AgentOptions).Value);
            Assert.Equal("opencode", dialog.SelectedAgentId);
            var resolver = new AcpLaunchResolver(locator, login);
            var settings = new AgentSettings();
            Assert.True(resolver.CanLaunchAcp(definition, install, settings));
            var plan = await resolver.ResolveAsync(definition, install, settings, root, PermissionModes.Default,
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(executable, plan.Executable);
            Assert.Contains("acp", plan.Arguments);
            Assert.False(resolver.CanLaunchAcp(definition,
                new AgentInstallation { AgentId = "opencode", Path = executable, Version = "1.0.0" }, settings));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class Paths(string root) : IAppPaths
    {
        public string DataDirectory => Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");
    }

    private sealed class Catalog(AgentDefinition definition) : IAgentCatalog
    {
        public IReadOnlyList<AgentDefinition> Definitions { get; } = [definition];
        public AgentDefinition? Find(string id) => id == definition.Id ? definition : null;
        public void Reload() { }
        public event EventHandler? Changed { add { } remove { } }
    }

    private sealed class FixedLogin(string path) : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["PATH"] = path });
    }

    private sealed class VersionRunner(string executable) : IProcessRunner
    {
        public List<string> Executables { get; } = [];
        public Task<ProcessResult> RunAsync(string fileName, IEnumerable<string> arguments,
            IReadOnlyDictionary<string, string>? environment = null, string? workingDirectory = null,
            TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            Executables.Add(fileName);
            Assert.Equal(executable, fileName);
            Assert.Equal(new[] { "--version" }, arguments);
            return Task.FromResult(new ProcessResult(0, "opencode v2.2.5\n", "", false));
        }
    }
}

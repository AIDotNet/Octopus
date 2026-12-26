using AwAUI;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Agents;
using Octopus.App.Composition;
using Octopus.App.Dialogs;
using Octopus.App.Localization;
using Octopus.App.Platform;
using Octopus.App.Settings.Agents;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class Issue538AgentUninstallTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Script_installed_agent_shows_manual_uninstall_dialog_and_reveals_path()
    {
        using var session = AwTestApp.Fresh();
        var definition = new AgentDefinition
        {
            Id = "claude",
            Name = "Claude Code",
            Detect = new AgentDetect
            {
                Executables = ["claude"],
                InstallHints = [new AgentInstallHint { Kind = "script", Command = "curl -fsSL https://claude.ai/install.sh | bash" }],
            },
        };
        var installation = new AgentInstallation
        {
            AgentId = "claude",
            Path = "/Users/tester/.local/bin/claude",
            RealPath = "/Users/tester/.local/share/claude/versions/2.0.0",
            Version = "2.0.0",
        };
        var catalog = new StaticCatalog(definition);
        var scanner = new StaticScanner(installation);
        var installer = new NullRemoveInstaller();
        var dialogs = new AwDialogCoordinator();
        var opener = new RecordingFileOpener();

        using var updates = new AgentCliUpdates(
            catalog,
            scanner,
            installer,
            session.Settings,
            dialogs,
            new AwUiDispatcher(null),
            TimeProvider.System,
            opener: opener);

        var removeTask = updates.RemoveAsync("claude", cancellationToken: Token);
        var request = Assert.IsType<AwLongTextDialogRequest>(dialogs.ActivePayload);
        Assert.Contains(installation.Path, request.Text, StringComparison.Ordinal);
        Assert.Contains(installation.RealPath, request.Text, StringComparison.Ordinal);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.RevealInFileManager), request.ActionLabel);

        dialogs.Complete(true);
        Assert.Null(await removeTask);
        Assert.Equal([installation.Path], opener.Revealed);
    }

    [Fact]
    public void Agents_page_always_renders_uninstall_button_for_script_agent_and_delete_button_for_custom_agent()
    {
        using var session = AwTestApp.Fresh();
        var customDef = new AgentDefinition
        {
            Id = "my-custom",
            Name = "My Custom Agent",
            Detect = new AgentDetect
            {
                Executables = ["my-custom"],
                InstallHints = [new AgentInstallHint { Kind = "script", Command = "curl -fsSL https://example.com/install.sh | bash" }],
            },
        };
        var installation = new AgentInstallation
        {
            AgentId = "my-custom",
            Path = "/Users/tester/.local/bin/my-custom",
            Version = "1.0.0",
        };
        var catalog = new StaticCatalog(customDef);
        var scanner = new StaticScanner(installation);
        var installer = new NullRemoveInstaller();
        var definitionStore = new InMemoryDefinitionStore(customDef);

        AwAppHost.Reset();
        AwAppHost.PlatformBackend = session.Platform;
        AwAppHost.ConfigureOverrides = services =>
        {
            services.AddSingleton<IAppPaths>(session.Paths);
            services.AddSingleton<ISettingsStore>(session.Settings);
            services.AddSingleton<IAgentCatalog>(catalog);
            services.AddSingleton<IAgentScanner>(scanner);
            services.AddSingleton<IAgentInstaller>(installer);
            services.AddSingleton<IAgentDefinitionStore>(definitionStore);
        };
        try
        {
            var updates = AwAppHost.Get<AgentCliUpdates>();
            using var handle = session.MountNode(new AwAgentsPageView
            {
                Settings = session.Settings,
                Catalog = catalog,
                Scanner = scanner,
                Installer = installer,
                DefinitionStore = definitionStore,
                Updates = updates,
            }, new Size(1024, 720));

            session.PumpFrames(3);
            var root = handle.Root.RootElement;
            Assert.NotNull(FindBySlot(root, "agent-cli-remove"));
            Assert.NotNull(FindBySlot(root, "agent-definition-delete"));
        }
        finally
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            AwAppHost.PlatformBackend = null;
        }
    }

    private static Element? FindBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindBySlot(child, slot) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private sealed class StaticCatalog(params AgentDefinition[] definitions) : IAgentCatalog
    {
        public IReadOnlyList<AgentDefinition> Definitions => definitions;
        public event EventHandler? Changed { add { } remove { } }
        public AgentDefinition? Find(string id) => definitions.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
        public void Reload() { }
    }

    private sealed class StaticScanner(params AgentInstallation[] installations) : IAgentScanner
    {
        public AgentScanResult Current { get; } = new() { Installations = [.. installations] };
        public bool IsScanning => false;
        public event EventHandler? Changed { add { } remove { } }
        public AgentInstallation? Find(string id) => installations.FirstOrDefault(i => string.Equals(i.AgentId, id, StringComparison.OrdinalIgnoreCase));
        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public Task<AgentScanResult> ScanForUpgradeAsync(string agentId, CancellationToken cancellationToken = default) => Task.FromResult(Current);
    }

    private sealed class NullRemoveInstaller : IAgentInstaller
    {
        public bool CanElevateInBackground => false;

        public Task<AgentInstallPlan?> PlanAsync(AgentDefinition definition, CancellationToken cancellationToken = default) =>
            Task.FromResult<AgentInstallPlan?>(null);

        public Task<AgentInstallPlan?> PlanAsync(string agentId, IReadOnlyList<AgentInstallHint> hints, CancellationToken cancellationToken = default) =>
            Task.FromResult<AgentInstallPlan?>(null);

        public Task<AgentInstallPlan?> PlanUpgradeAsync(AgentDefinition definition, AgentInstallation? installation = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<AgentInstallPlan?>(null);

        public Task<AgentUpgradeOffer?> CheckForUpgradeAsync(AgentDefinition definition, AgentInstallation installation, CancellationToken cancellationToken = default) =>
            Task.FromResult<AgentUpgradeOffer?>(null);

        public Task<IReadOnlyList<AgentInstallOption>> ListOptionsAsync(AgentDefinition definition, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentInstallOption>>([]);

        public Task<AgentInstallPlan?> PlanRemoveAsync(AgentDefinition definition, AgentInstallation installation, CancellationToken cancellationToken = default) =>
            Task.FromResult<AgentInstallPlan?>(null);

        public Task<AgentInstallPlan?> PlanVersionAsync(AgentDefinition definition, AgentInstallation installation, string version, CancellationToken cancellationToken = default) =>
            Task.FromResult<AgentInstallPlan?>(null);

        public Task<AgentInstallPlan?> PlanUserInstallAsync(AgentDefinition definition, string? version = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<AgentInstallPlan?>(null);

        public Task<IReadOnlyList<AgentRelease>?> ListReleasesAsync(AgentDefinition definition, AgentInstallation installation, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentRelease>?>(null);

        public Task<AgentInstallResult> InstallAsync(AgentInstallPlan plan, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AgentInstallResult(true, ""));

        public Task<AgentInstallResult> InstallElevatedAsync(AgentInstallPlan plan, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AgentInstallResult(true, ""));

        public AgentCommand BuildTerminalCommand(AgentInstallPlan plan, bool elevated) =>
            new(plan.Shell, plan.ShellArguments, new Dictionary<string, string>());
    }

    private sealed class RecordingFileOpener : IFileOpener
    {
        public List<string> Revealed { get; } = [];
        public void Open(string path) { }
        public void Reveal(string path) => Revealed.Add(path);
        public bool OpenUrl(string url) => true;
    }

    private sealed class InMemoryDefinitionStore(params AgentDefinition[] initial) : IAgentDefinitionStore
    {
        private readonly Dictionary<string, AgentDefinition> _map = initial.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);

        public bool HasUserFile(string agentId) => _map.ContainsKey(agentId);
        public bool IsBuiltIn(string agentId) => false;
        public void Save(AgentDefinition definition) => _map[definition.Id] = definition;
        public bool Delete(string agentId) => _map.Remove(agentId);
        public string ToJson(AgentDefinition definition) => "{}";
        public AgentDefinition? Parse(string json, out string? error)
        {
            error = null;
            return null;
        }
        public AgentDefinition Clone(AgentDefinition definition) => definition;
        public string SuggestId(string name) => name.ToLowerInvariant().Replace(' ', '-');
        public bool IsValidId(string id) => !string.IsNullOrWhiteSpace(id);
    }
}

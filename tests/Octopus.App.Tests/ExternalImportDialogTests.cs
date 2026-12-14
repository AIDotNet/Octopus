using Avalonia.Headless.XUnit;
using Octopus.App.Composition;
using Octopus.App.Import;
using Octopus.App.Onboarding;
using Octopus.App.Settings.General;
using Octopus.Core.Import;
using Octopus.Runtime.Import;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ExternalImportDialogTests
{
    [AvaloniaFact]
    public async Task DialogViewModel_DisablesMissingProjects_AndExecutesSelectedImport()
    {
        var ct = TestContext.Current.CancellationToken;
        var fake = new StubExternalImportService();
        using var vm = new ExternalImportDialogViewModel(fake, pickers: null, ExternalImportSourceKind.Orca);

        await vm.InitializeAsync();

        Assert.True(vm.IsOrcaDetected);
        Assert.False(vm.IsT3CodeDetected);
        Assert.Equal(2, vm.Projects.Count);
        Assert.True(vm.Projects[0].IsEnabled);
        Assert.True(vm.Projects[0].IsSelected);
        Assert.False(vm.Projects[1].IsEnabled);
        Assert.False(vm.Projects[1].IsSelected);
        Assert.Single(vm.Bots);
        Assert.False(vm.IncludeSettings);
        Assert.True(vm.CanImport);

        var result = await vm.ExecuteImportAsync();
        Assert.NotNull(result);
        Assert.Equal(1, result!.ProjectsAdded);
        Assert.Equal(1, result.BotsAdded);
        Assert.NotNull(fake.LastSelection);
        Assert.False(fake.LastSelection!.IncludeSettings);
        Assert.Contains("p-1", fake.LastSelection.SelectedProjectSourceIds!);
        Assert.DoesNotContain("p-missing", fake.LastSelection.SelectedProjectSourceIds!);
        Assert.False(ct.IsCancellationRequested);
    }

    [AvaloniaFact]
    public void GeneralSettings_AndOnboarding_WireExternalImportEntryPoints()
    {
        var general = AppHost.Get<GeneralSettingsViewModel>();
        Assert.True(general.CanImportExternalTools);

        var onboarding = AppHost.Get<OnboardingViewModel>();
        // TestApp isolates IExternalToolPaths inside a clean temp home, so nothing leaks from the host machine.
        Assert.False(onboarding.HasDetectedExternalTools);
    }

    private sealed class StubExternalImportService : IExternalImportService
    {
        public ExternalImportSelection? LastSelection { get; private set; }

        public IReadOnlyList<ExternalImportDetection> DetectAll() =>
        [
            new(ExternalImportSourceKind.Orca, "Orca", true, "/tmp/orca", [new("local-default", "Personal", true, "/tmp/orca/profile-state.db")]),
            new(ExternalImportSourceKind.T3Code, "T3 Code", false, null, []),
        ];

        public ExternalImportDetection Detect(ExternalImportSourceKind kind, string? customRootPath = null) =>
            DetectAll().First(d => d.Kind == kind);

        public Task<ExternalImportScanResult> ScanAsync(
            ExternalImportSourceKind kind,
            string? customRootPath = null,
            string? profileId = null,
            int sessionMaxAgeDays = ExternalImportDefaults.SessionMaxAgeDays,
            CancellationToken cancellationToken = default)
        {
            var scan = new ExternalImportScanResult(
                kind,
                "/tmp/orca",
                "local-default",
                [new("local-default", "Personal", true, "/tmp/orca/profile-state.db")],
                [new("g-1", "Work", "#6366F1")],
                [
                    new("p-1", "Alpha", "/tmp/alpha", "#10B981", "g-1", "Work", false, true,
                        [new("w-1", "p-1", "feat/x", "feat/x", "/tmp/wt/x", true)],
                        [new("Setup", "pnpm install")],
                        [new("s-1", "p-1", "/tmp/wt/x", "claude", "sess-1", "Build feature", null, null, DateTimeOffset.UtcNow)]),
                    new("p-missing", "Ghost", "/tmp/missing", null, null, null, false, false, [], [], []),
                ],
                [new("b-1", "Helper", "helper", "claude", null, "#5b5bd6", false, true, true, true, null, true, true, 2)],
                new ExternalImportSettingsCandidate(TerminalFontFamily: "JetBrains Mono"),
                [],
                sessionMaxAgeDays);
            return Task.FromResult(scan);
        }

        public Task<ExternalImportResult> ExecuteAsync(
            ExternalImportScanResult scan,
            ExternalImportSelection? selection = null,
            CancellationToken cancellationToken = default)
        {
            LastSelection = selection;
            return Task.FromResult(new ExternalImportResult(
                scan.Kind,
                ProjectsAdded: 1,
                ProjectsMerged: 0,
                ProjectsSkipped: 0,
                GroupsAdded: 1,
                WorkspacesAdded: 1,
                WorkspacesSkipped: 0,
                RunConfigurationsAdded: 1,
                RunConfigurationsSkipped: 0,
                SessionsAdded: 1,
                SessionsSkipped: 0,
                BotsAdded: 1,
                BotsSkipped: 0,
                SettingsApplied: selection?.IncludeSettings == true ? 1 : 0,
                Warnings: []));
        }
    }
}

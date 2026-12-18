using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Appearance;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Storage;
using TKCode.Arc.DesignTokens;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>
/// Behavioral characterization for the AgentGui style ownership: these cases assert live computed values,
/// interaction states and dynamic state transitions that the shared and scoped style rules produce. They must
/// pass unchanged before and after the rules move from the monolithic include to their semantic owners, so they
/// pin behavior rather than file layout, selector text or style counts.
/// </summary>
public sealed class AgentGuiStyleScopeBehaviorTests
{
    private static (AgentGuiTabView View, AgentGuiTabViewModel Vm, Window Window, string TempDir) OpenGuiTab(string agentId = "opencode")
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-style-scope-").FullName;
        AppHost.Get<ISettingsStore>().Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
        var project = AppHost.Get<IProjectService>().AddProject(tempDir, "style-scope-test");
        var item = AppHost.Get<IItemOpener>().OpenAgent(agentId);
        Assert.NotNull(item);
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 960, Height = 680, Content = view };
        window.Show();
        return (view, vm, window, tempDir);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            await Task.Delay(15, TestContext.Current.CancellationToken);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), "Condition was not met before timeout.");
    }

    private static Color ColorOf(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    private static Color Token(ArcDesignTokenKind kind)
    {
        var app = Application.Current;
        Assert.NotNull(app);
        Assert.True(app.TryGetResource(ArcDesignTokens.Key(kind), app.ActualThemeVariant, out var value));
        return value is Color color ? color : ColorOf(Assert.IsAssignableFrom<IBrush>(value));
    }

    private static void SeedRichSession(AgentComposerCapabilities composer) =>
        composer.UpdateFromSession(
            new AcpInitializeResult(),
            modes: new AcpSessionModeState
            {
                CurrentModeId = "build",
                AvailableModes =
                [
                    new() { Id = "build", Name = "Build", Description = "Edit files and run commands" },
                    new() { Id = "plan", Name = "Plan", Description = "Read-only planning mode" },
                ],
            },
            models: new AcpSessionModelState
            {
                CurrentModelId = "gpt-5.4",
                AvailableModels =
                [
                    new AcpModelInfo { ModelId = "gpt-5.4", Name = "GPT-5.4" },
                    new AcpModelInfo { ModelId = "o3", Name = "o3" },
                ],
            },
            configOptions:
            [
                new AcpSessionConfigOption
                {
                    Id = "reasoning_effort",
                    Category = "thought_level",
                    Name = "Reasoning Effort",
                    Type = "select",
                    CurrentValue = "medium",
                    Options =
                    [
                        new() { Value = "low", Name = "Low" },
                        new() { Value = "medium", Name = "Medium" },
                        new() { Value = "high", Name = "High" },
                        new() { Value = "xhigh", Name = "Extra High" },
                        new() { Value = "max", Name = "Max" },
                    ],
                },
                new AcpSessionConfigOption
                {
                    Id = "output_format",
                    Name = "Output format",
                    Type = "select",
                    CurrentValue = "markdown",
                    Options =
                    [
                        new() { Value = "markdown", Name = "Markdown" },
                        new() { Value = "plain", Name = "Plain text" },
                    ],
                },
            ],
            commands: []);

    [AvaloniaFact]
    public async Task Composer_input_card_send_button_chips_and_grip_keep_computed_style_valuesAsync()
    {
        AppHost.Get<FakeAcpSessionFactory>().ConfigureNext = _ => { };
        var (view, vm, window, tempDir) = OpenGuiTab();
        try
        {
            vm.EnsureStarted();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            // Frameless multiline input integrated in the card.
            var input = Assert.IsType<TextBox>(view.FindControl<TextBox>("ComposerInput"));
            Assert.Equal(180, input.MaxHeight);
            Assert.Equal(UiDensityMetrics.Compact.AgentGuiComposerMinHeight, input.MinHeight);
            Assert.True(input.AcceptsReturn);
            Assert.Equal(TextWrapping.Wrap, input.TextWrapping);

            // Composer outer card with its focus ring geometry.
            var card = Assert.IsType<Border>(view.FindControl<Border>("ComposerCard"));
            Assert.Equal(new Thickness(1), card.BorderThickness);
            Assert.Equal(UiDensityMetrics.Compact.AgentGuiComposerPadding, card.Padding);
            Assert.True(card.CornerRadius.TopLeft > 0);

            // Circular send CTA sized from the density resource.
            var send = view.FindControl<TKCode.Arc.Button>("SendButton");
            Assert.NotNull(send);
            Assert.Equal(UiDensityMetrics.Compact.AgentGuiComposerSendButtonSize, send.Width);
            Assert.Equal(UiDensityMetrics.Compact.AgentGuiComposerSendButtonSize, send.Height);
            Assert.Equal(new CornerRadius(999), send.CornerRadius);

            // Composer-card-scoped chip geometry: inside the card the chip is denser than the shared base chip,
            // which proves descendant selectors still reach past the card boundary exactly once.
            var chip = view.FindControl<Button>("ModeSelector");
            Assert.NotNull(chip);
            Assert.Equal(UiDensityMetrics.Compact.AgentGuiComposerControlHeight, chip.Height);
            Assert.Equal(new CornerRadius(999), chip.CornerRadius);
            Assert.Equal(new Thickness(1), chip.BorderThickness);
            Assert.Equal(VerticalAlignment.Center, chip.VerticalAlignment);

            // Height grip straddling the card's top edge and its hidden pill.
            var grip = Assert.IsType<Border>(view.FindControl<Border>("ComposerHeightGrip"));
            Assert.Equal(10, grip.Height);
            var pill = grip.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("composerResizeGripPill"));
            Assert.Equal(36, pill.Width);
            Assert.Equal(3, pill.Height);
            Assert.Equal(0, pill.Opacity);

            // Pending handoff banner keeps its capsule geometry even while collapsed invisible.
            var banner = Assert.IsType<Border>(view.FindControl<Border>("PendingHandoffBanner"));
            Assert.Equal(new CornerRadius(6), banner.CornerRadius);
            Assert.Equal(new Thickness(1), banner.BorderThickness);

            // Header scope: the capsule groups in the inline header actions prove that styles attached
            // at the child-view element apply to the actions content, and the parent crumb button inside
            // the header view's own markup inherits through the same boundary.
            var capsules = view.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("headerCapsule")).ToList();
            Assert.NotEmpty(capsules);
            foreach (var capsule in capsules)
            {
                Assert.Equal(26, capsule.Height);
                Assert.Equal(new CornerRadius(999), capsule.CornerRadius);
                Assert.Equal(new Thickness(1), capsule.BorderThickness);
            }
            var crumb = view.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Classes.Contains("parentCrumb"));
            Assert.NotNull(crumb);
            Assert.Equal(22, crumb.Height);
            Assert.Equal(new Thickness(7, 0), crumb.Padding);
        }
        finally
        {
            window.Close();
            await vm.CloseAsync();
            vm.Dispose();
            Dispatcher.UIThread.RunJobs();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [AvaloniaFact]
    public async Task Activity_tray_dynamic_states_keep_computed_style_valuesAsync()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-style-scope-").FullName;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        AppHost.Get<ISettingsStore>().Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
        var project = AppHost.Get<IProjectService>().AddProject(tempDir);
        FakeAcpSession? session = null;
        fakeFactory.ConfigureNext = s => session = s;
        var item = AppHost.Get<IItemOpener>().OpenAgent("opencode");
        Assert.NotNull(item);
        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 960, Height = 640, Content = view };
        window.Show();
        try
        {
            vm.EnsureStarted();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && session is not null);
            var tray = view.FindControl<Border>("ActivityTray");
            Assert.NotNull(tray);

            Assert.NotNull(session);
            session.Emit(new AcpAsyncTaskEvent("bg-1", "MCP", "live updates for artifact", null, null));
            await WaitUntilAsync(() => vm.HasBackgroundActivities);
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            // Running tray: full opacity with the rectangular docked geometry.
            Assert.Equal(1, tray.Opacity);
            Assert.Equal(new Thickness(1), tray.BorderThickness);
            Assert.Equal(new CornerRadius(9), tray.CornerRadius);
            Assert.True(tray.ClipToBounds);

            // Stopped settles the tray into the muted visual state (the opacity change itself is animated,
            // so wait out the transition before comparing the settled value).
            session.Emit(new AcpAsyncTaskEvent("bg-1", null, null, "stopped", null));
            await WaitUntilAsync(() => vm.SingleBackgroundActivity is { IsStopped: true });
            window.UpdateLayout();
            Assert.True(vm.IsActivityTrayMuted);
            Assert.True(Frames.Until(() => Math.Abs(tray.Opacity - 0.78) < 0.001), "muted tray opacity transition did not settle");

            // While it is the single activity, the collapsed header badge carries the stopped state class
            // together with the pill geometry the badge style owns.
            var singleBadge = tray.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Classes.Contains("bgActivityBadge") && b.Classes.Contains("stopped"));
            Assert.NotNull(singleBadge);
            Assert.Equal(new Thickness(5, 1), singleBadge.Padding);
            Assert.Equal(new CornerRadius(4), singleBadge.CornerRadius);
            Assert.Equal(new Thickness(1), singleBadge.BorderThickness);

            // A failure lifts the mute and switches the tray border to the danger tint. Failed activities
            // stay in the tray until dismissed, so the failed row remains observable after expansion.
            var mutedBorder = ColorOf(tray.BorderBrush);
            session.Emit(new AcpAsyncTaskEvent("bg-2", "Monitor", "Stream closed", null, null));
            session.Emit(new AcpAsyncTaskEvent("bg-2", null, null, "failed", "Connection reset"));
            await WaitUntilAsync(() => vm.HasFailedBackgroundActivities);
            window.UpdateLayout();
            Assert.True(vm.IsActivityTrayFailedAlert);
            Assert.True(Frames.Until(() => Math.Abs(tray.Opacity - 1) < 0.001), "failed tray opacity transition did not settle");
            Assert.NotEqual(mutedBorder, ColorOf(tray.BorderBrush));

            // Expanded rows realize through the animated collapse container: the failed row keeps its state
            // class on the row and badge, and the badge keeps its pill geometry.
            vm.IsActivityTrayExpanded = true;
            window.UpdateLayout();
            Assert.True(
                Frames.Until(() => tray.GetVisualDescendants().OfType<Border>()
                    .Any(b => b.Classes.Contains("activityRow") && b.Classes.Contains("failed"))),
                "expanded activity rows were not realized");
            var failedRow = tray.GetVisualDescendants().OfType<Border>()
                .First(b => b.Classes.Contains("activityRow") && b.Classes.Contains("failed"));
            Assert.Equal(new Thickness(0, 0, 0, 1), failedRow.BorderThickness);
            var failedBadge = failedRow.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Classes.Contains("bgActivityBadge"));
            Assert.NotNull(failedBadge);
            Assert.Contains("failed", failedBadge.Classes);
            Assert.Equal(new Thickness(5, 1), failedBadge.Padding);
            Assert.Equal(new CornerRadius(4), failedBadge.CornerRadius);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            await vm.CloseAsync();
            vm.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Engine_picker_capsule_and_popover_content_keep_scoped_style_valuesAsync()
    {
        AppHost.Get<FakeAcpSessionFactory>().ConfigureNext = _ => { };
        var (view, vm, window, tempDir) = OpenGuiTab("codex");
        try
        {
            vm.EnsureStarted();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            SeedRichSession(vm.Composer);
            var picker = Assert.IsType<EnginePickerViewModel>(vm.EnginePicker);
            vm.Composer.IsModelPickerOpen = true;
            await WaitUntilAsync(() => picker.IsOpen);
            window.UpdateLayout();
            Frames.Pump();

            var pickerView = view.GetVisualDescendants().OfType<EnginePickerView>().FirstOrDefault();
            Assert.NotNull(pickerView);
            var popover = pickerView.FindControl<TKCode.Arc.Popover>("EnginePopover");
            Assert.NotNull(popover);
            var content = Assert.IsAssignableFrom<Control>(popover.Content);
            Assert.True(Frames.Until(() => popover.IsOpen && content.IsEffectivelyVisible && content.Bounds.Width > 0));

            // Split model + effort capsule geometry on the trigger.
            var capsule = pickerView.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("splitModelCapsule"));
            Assert.NotNull(capsule);
            Assert.Equal(new CornerRadius(999), capsule.CornerRadius);
            Assert.Equal(UiDensityMetrics.Compact.AgentGuiComposerControlHeight, capsule.Height);

            // Inline effort bars in the capsule cycle button: width, alignment and the on/off contrast.
            var effortBars = pickerView.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("effortBar")).ToList();
            Assert.NotEmpty(effortBars);
            foreach (var bar in effortBars)
            {
                Assert.Equal(2.5, bar.Width);
                Assert.Equal(VerticalAlignment.Bottom, bar.VerticalAlignment);
                Assert.Equal(new CornerRadius(2), bar.CornerRadius);
            }
            var onBars = effortBars.Where(b => b.Classes.Contains("on")).ToList();
            var offBars = effortBars.Where(b => !b.Classes.Contains("on")).ToList();
            Assert.NotEmpty(onBars);
            Assert.NotEmpty(offBars);
            Assert.Equal(Token(ArcDesignTokenKind.Accent), ColorOf(onBars[0].Background));
            Assert.NotEqual(ColorOf(onBars[0].Background), ColorOf(offBars[0].Background));

            // Quick prompts use the same style. Only inspect the choices for this picker option.
            var option = Assert.Single(vm.Composer.CustomConfigOptions);
            Assert.Equal("output_format", option.Id);
            Assert.Equal(2, option.Choices.Count);
            Assert.Equal("markdown", Assert.Single(option.Choices, c => c.IsSelected).Id);
            picker.ToggleCustomOptionsCommand.Execute(null);

            Button[] VisibleChoices() => content.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible && b.Bounds.Width > 0 && b.Bounds.Height > 0
                    && b.DataContext is ComposerChoiceItem choice && option.Choices.Contains(choice))
                .ToArray();

            Assert.True(Frames.Until(() => picker.IsCustomOptionsOpen && VisibleChoices().Length == option.Choices.Count));
            var buttons = VisibleChoices();
            foreach (var choice in option.Choices)
            {
                var button = Assert.Single(buttons, b => ReferenceEquals(b.DataContext, choice));
                Assert.Equal(new Thickness(1), button.BorderThickness);
                Assert.Equal(new CornerRadius(6), button.CornerRadius);
                Assert.NotNull(button.Template);
                var border = choice.IsSelected ? ArcDesignTokenKind.AccentStrong : ArcDesignTokenKind.BorderSubtle;
                Assert.Equal(Token(border), ColorOf(button.BorderBrush));
            }
        }
        finally
        {
            window.Close();
            await vm.CloseAsync();
            vm.Dispose();
            Dispatcher.UIThread.RunJobs();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [AvaloniaFact]
    public async Task Queue_tray_and_workflow_task_rows_keep_computed_style_valuesAsync()
    {
        var gate = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeAcpSession? session = null;
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.ConfigureNext = s =>
        {
            session = s;
            s.PromptHandler = (_, _, _, ct) => gate.Task.WaitAsync(ct);
        };
        var (view, vm, window, tempDir) = OpenGuiTab();
        try
        {
            vm.EnsureStarted();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && session is not null);

            // Real queue path: the first turn holds the session busy, the second prompt lands in the tray.
            vm.InputText = "first prompt holding the turn";
            var first = vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Working);
            vm.InputText = "second queued prompt";
            await vm.SendPromptAsync();
            Assert.True(vm.HasQueuedPrompts);

            // Plan entries arrive through the real ACP pipeline and populate the workflow task list.
            Assert.NotNull(session);
            session.Emit(new AcpPlanEvent(
            [
                new AcpPlanEntry { Content = "Write the regression tests", Status = "in_progress" },
                new AcpPlanEntry { Content = "Review the composer markup", Status = "completed" },
            ]));
            await WaitUntilAsync(() => vm.WorkflowTasks.Count == 2);
            vm.IsActivityTrayExpanded = true;
            vm.IsWorkflowTasksExpanded = true;
            vm.IsQueueExpanded = true;
            window.UpdateLayout();
            Assert.True(
                Frames.Until(() => view.GetVisualDescendants().OfType<Border>().Any(b => b.Classes.Contains("queueTray"))
                    && view.GetVisualDescendants().OfType<Border>().Any(b => b.Classes.Contains("taskRow"))),
                "queue tray and task rows were not realized");

            // Docked queue tray keeps its own container geometry.
            var queueTray = view.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("queueTray"));
            Assert.NotNull(queueTray);
            Assert.Equal(new Thickness(1), queueTray.BorderThickness);
            Assert.Equal(new CornerRadius(9), queueTray.CornerRadius);
            Assert.True(queueTray.ClipToBounds);

            var queueItems = view.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("queueItem")).ToList();
            Assert.NotEmpty(queueItems);
            foreach (var itemRow in queueItems)
            {
                Assert.Equal(new Thickness(6, 4), itemRow.Padding);
                Assert.Equal(new CornerRadius(6), itemRow.CornerRadius);
            }

            // Task rows: shared row geometry plus exact dynamic opacity/index states per task status.
            var rows = view.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("taskRow")).ToList();
            Assert.NotEmpty(rows);
            foreach (var row in rows)
            {
                Assert.Equal(new CornerRadius(7), row.CornerRadius);
                Assert.Equal(new Thickness(1), row.BorderThickness);
                Assert.Equal(new Thickness(8, 6), row.Padding);
            }

            var indices = view.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("taskIndex")).ToList();
            Assert.NotEmpty(indices);
            var activeIndex = indices.FirstOrDefault(t => t.Classes.Contains("active"));
            var doneIndex = indices.FirstOrDefault(t => t.Classes.Contains("done"));
            Assert.NotNull(activeIndex);
            Assert.NotNull(doneIndex);
            Assert.Equal(1, activeIndex.Opacity);
            Assert.Equal(0.5, doneIndex.Opacity);
            Assert.Equal(FontWeight.SemiBold, activeIndex.FontWeight);

            var rails = view.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("taskRail")).ToList();
            Assert.NotEmpty(rails);
            foreach (var rail in rails)
            {
                Assert.Equal(2.5, rail.Width);
                Assert.Equal(14, rail.Height);
                Assert.Equal(new CornerRadius(2), rail.CornerRadius);
            }
            var activeRail = rails.First(b => b.Classes.Contains("active"));
            Assert.Equal(Token(ArcDesignTokenKind.AccentStrong), ColorOf(activeRail.Background));

            // The shared base composer chip reaches nested child views through the tab logical tree:
            // the queue tray's own expand toggle keeps the pill template geometry.
            var queueView = view.GetVisualDescendants().OfType<AgentQueuedPromptsTrayView>().FirstOrDefault();
            Assert.NotNull(queueView);
            var queueChips = queueView.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("composerChip")).ToList();
            Assert.NotEmpty(queueChips);
            foreach (var queueChip in queueChips)
            {
                Assert.Equal(new CornerRadius(999), queueChip.CornerRadius);
                Assert.Equal(new Thickness(1), queueChip.BorderThickness);
            }

            // Tray hairline and ratio badges keep their compact progress geometry.
            var ratios = view.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("taskRatioBadge")).ToList();
            foreach (var ratio in ratios)
            {
                Assert.Equal(new CornerRadius(999), ratio.CornerRadius);
                Assert.Equal(new Thickness(6, 1), ratio.Padding);
            }

            gate.TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
            await first;
        }
        finally
        {
            gate.TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
            factory.ConfigureNext = null;
            window.Close();
            await vm.CloseAsync();
            vm.Dispose();
            Dispatcher.UIThread.RunJobs();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [AvaloniaFact]
    public async Task Empty_view_quickstart_chip_keeps_choice_chip_style_valuesAsync()
    {
        AppHost.Get<FakeAcpSessionFactory>().ConfigureNext = _ => { };
        var (view, vm, window, tempDir) = OpenGuiTab();
        try
        {
            vm.EnsureStarted();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && vm.QuickPrompts.Count > 0);
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var emptyView = view.GetVisualDescendants().OfType<AgentConversationEmptyView>().FirstOrDefault();
            Assert.NotNull(emptyView);
            var chips = emptyView.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("chipChoice")).ToList();
            Assert.NotEmpty(chips);
            foreach (var chip in chips)
            {
                Assert.Equal(new Thickness(1), chip.BorderThickness);
                Assert.Equal(new CornerRadius(6), chip.CornerRadius);
                Assert.Equal(new Thickness(8, 4), chip.Padding);
                Assert.NotNull(chip.Template);
            }
        }
        finally
        {
            window.Close();
            await vm.CloseAsync();
            vm.Dispose();
            Dispatcher.UIThread.RunJobs();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }
}

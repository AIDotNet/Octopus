using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>
/// Opt-in warm allocation measurement for rebuilding a bound <see cref="AgentGuiTabView"/> with real replayed
/// content. Runs only when OCTOPUS_STYLE_SCOPE_OUTPUT points at a JSON result file: headless Avalonia, TestApp.Fresh
/// DI, fake ACP, an isolated temporary project. The budget is the regression gate for the scoped AgentGui style
/// work; it is opt-in because absolute managed byte counts depend on the runtime build, so default CI must not
/// enforce them.
/// </summary>
public sealed class AgentGuiStyleScopeAllocationTests
{
    // Calibrated on the pinned upstream base (6da06c21) with the unscoped monolithic AgentGuiStyles.axaml: measured
    // base post-bind medians are 16,886,448 bytes (short, 1 turn pair) and 35,924,632 bytes (multi, 9 turn pairs)
    // with sample spread below 0.5 percent (evidence/base-allocations.json). The budgets sit at roughly 85 percent of
    // those medians, so the test is decisively red on the unscoped tree while requiring only about half the reduction
    // the pilot probe observed in overlapping regions (30-35 percent). Rebuild measurements cover construction plus
    // attach, layout and render drain.
    private const long ShortPostBindBudgetBytes = 14_350_000;
    private const long MultiPostBindBudgetBytes = 30_500_000;

    private static readonly JsonSerializerOptions ReportJsonOptions = new() { WriteIndented = true };

    private const int WarmupIterations = 2;
    private const int MeasuredIterations = 5;

    [AvaloniaFact]
    public async Task Rebuilding_a_bound_warm_tab_view_stays_within_the_warm_allocation_budgetAsync()
    {
        if (Environment.GetEnvironmentVariable("OCTOPUS_STYLE_SCOPE_OUTPUT") is not { Length: > 0 } output) return;
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        var projects = AppHost.Get<IProjectService>();
        var registry = AppHost.Get<ITabContentRegistry>();
        var root = Directory.CreateTempSubdirectory();
        var window = new Window { Width = 865, Height = 750 };
        var models = new List<AgentGuiTabViewModel>();
        var report = new List<object>();
        var medians = new Dictionary<string, long>();
        try
        {
            window.Show();
            AppHost.Get<ISettingsStore>().Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
            var project = projects.AddProject(root.FullName, "style-scope-probe");
            Frames.Pump();
            foreach (var (workload, turnPairs) in new[] { ("short", 1), ("multi", 9) })
            {
                factory.ConfigureNext = session => session.StartHandler = (s, _) => EmitWorkload(s, turnPairs);
                var item = AppHost.Get<IItemOpener>().OpenAgent("opencode") ?? throw new InvalidOperationException();
                var view = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item));
                var model = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
                models.Add(model);
                window.Content = view;
                model.EnsureStarted();
                await WaitUntilAsync(() => model.State == AgentGuiState.Ready && HasMarker(view));
                AssertRealContent(view);

                var samples = new List<(long Construction, long PostBind)>();
                var iterations = WarmupIterations + MeasuredIterations;
                for (var i = 0; i < iterations; i++)
                {
                    window.Content = null;
                    registry.Detach(item.Id);
                    Dispatcher.UIThread.RunJobs();

                    var beforeConstruction = GC.GetAllocatedBytesForCurrentThread();
                    var rebuilt = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item));
                    var afterConstruction = GC.GetAllocatedBytesForCurrentThread();
                    window.Content = rebuilt;
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    Frames.Pump();
                    var afterRender = GC.GetAllocatedBytesForCurrentThread();

                    Assert.Same(model, rebuilt.DataContext);
                    AssertRealContent(rebuilt);
                    if (i >= WarmupIterations)
                    {
                        samples.Add((afterConstruction - beforeConstruction, afterRender - afterConstruction));
                    }
                }

                var construction = Median(samples.Select(s => s.Construction));
                var postBind = Median(samples.Select(s => s.PostBind));
                medians[workload] = postBind;
                report.Add(new
                {
                    workload,
                    turnPairs,
                    constructionBytesMedian = construction,
                    postBindBytesMedian = postBind,
                    constructionBytesSamples = samples.Select(s => s.Construction).ToArray(),
                    postBindBytesSamples = samples.Select(s => s.PostBind).ToArray(),
                });
                window.Content = null;
                registry.Detach(item.Id);
                Dispatcher.UIThread.RunJobs();
            }

            File.WriteAllText(output, JsonSerializer.Serialize(report, ReportJsonOptions));

            Assert.True(medians["short"] <= ShortPostBindBudgetBytes,
                $"short post-bind median {medians["short"]} bytes exceeds budget {ShortPostBindBudgetBytes}");
            Assert.True(medians["multi"] <= MultiPostBindBudgetBytes,
                $"multi post-bind median {medians["multi"]} bytes exceeds budget {MultiPostBindBudgetBytes}");
        }
        finally
        {
            factory.ConfigureNext = null;
            window.Close();
            foreach (var model in models)
            {
                await model.CloseAsync();
                model.Dispose();
            }
            Dispatcher.UIThread.RunJobs();
            try { root.Delete(true); } catch (IOException) { }
        }
    }

    private static void AssertRealContent(AgentGuiTabView view)
    {
        var input = view.FindControl<TextBox>("ComposerInput");
        Assert.NotNull(input);
        Assert.True(input.Bounds.Height > 0);
        Assert.Equal(180, input.MaxHeight);
        Assert.True(HasMarker(view));
    }

    private static bool HasMarker(AgentGuiTabView view) => view.GetVisualDescendants().OfType<BoundMarkdown>()
        .Any(m => m.Block?.StaticText?.Contains("STYLE-SCOPE-MARK", StringComparison.Ordinal) == true);

    private static void EmitWorkload(FakeAcpSession session, int turnPairs)
    {
        for (var i = 0; i < turnPairs; i++)
        {
            session.Emit(new AcpUserMessageEvent($"Review the composer style scoping for turn {i} and summarize the result.", $"u-{i}") { IsReplay = true });
            session.Emit(new AcpTextDeltaEvent("reasoning", $"Checking the scoped style ownership for turn {i}.", null) { IsReplay = true });
            session.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
            {
                ToolCallId = $"tc-{i}",
                Kind = "read",
                Title = $"Read composer styles turn {i}",
                Status = "completed",
            })
            { IsReplay = true });
            session.Emit(new AcpTextDeltaEvent("assistant", BuildReply(i), $"a-{i}") { IsReplay = true });
        }
    }

    private static string BuildReply(int turn)
    {
        var body = string.Join("\n\n", Enumerable.Range(1, 4).Select(paragraph =>
            $"Paragraph {paragraph} of turn {turn}: the scoped rules keep the composer card, activity tray and " +
            "picker geometry identical while cutting redundant selector evaluation across the timeline."));
        return $"## Turn {turn} summary\n\n{body}\n\n```\ndotnet test --filter style-scope\n```\n\n" +
            (turn == 0 ? "Final note: STYLE-SCOPE-MARK." : $"Continuing with STYLE-SCOPE-MARK verification of turn {turn}.");
    }

    private static long Median(IEnumerable<long> values)
    {
        var ordered = values.Order().ToArray();
        return ordered.Length == 0 ? 0 : ordered[ordered.Length / 2];
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 8000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (predicate()) return;
            await Task.Delay(15, TestContext.Current.CancellationToken);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.True(predicate(), "Condition was not met before timeout.");
    }
}

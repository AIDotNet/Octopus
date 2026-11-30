using System.Text;
using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.Core.Usage;
using Octopus.FileSystem;
using Octopus.Platform;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Runtime.Modules;
using Octopus.Plugins.Security;
using Xunit;

namespace Octopus.Plugins.Jaunt.Tests;

/// <summary>
/// Verifies Issue #104: 7/14/30/90-day range selector (with 92-day retention), multi-series agent/project
/// chart breakdown, period-over-period comparison summary, and budget utilization visualization.
/// </summary>
public sealed class AgentUsageMultiSeriesChartTests
{
    private const string Id = "octopus.agent-usage";

    private static string PackageSource([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "Octopus.App", "BuiltinPlugins", Id));

    [Fact]
    public async Task HistoryView_SupportsMultiSeriesBreakdown_Range90Days_PeriodOverPeriod_AndBudgetUtilization()
    {
        var home = Directory.CreateTempSubdirectory("octopus-usage-104-home-").FullName;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var todayIso = now.ToString("O");
            var prevPeriodIso = now.AddDays(-10).ToString("O");
            var old80DaysIso = now.AddDays(-80).ToString("O");

            // Claude in /repo/alpha: today ($0.60) + 10 days ago ($0.30) + 80 days ago ($0.15)
            // claude-sonnet-9 price: input $3/M, output $15/M => 100k input + 20k output = $0.30 + $0.30 = $0.60
            var claudeLog = Path.Combine(home, ".claude", "projects", "alpha", "sess-1.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(claudeLog)!);
            File.WriteAllLines(claudeLog, [
                $$$$"""{"type":"assistant","timestamp":"{{{{todayIso}}}}","requestId":"c-now","cwd":"/repo/alpha","message":{"model":"claude-sonnet-9","usage":{"input_tokens":100000,"output_tokens":20000,"cache_creation_input_tokens":0,"cache_read_input_tokens":0}}}""",
                $$$$"""{"type":"assistant","timestamp":"{{{{prevPeriodIso}}}}","requestId":"c-prev","cwd":"/repo/alpha","message":{"model":"claude-sonnet-9","usage":{"input_tokens":50000,"output_tokens":10000,"cache_creation_input_tokens":0,"cache_read_input_tokens":0}}}""",
                $$$$"""{"type":"assistant","timestamp":"{{{{old80DaysIso}}}}","requestId":"c-80","cwd":"/repo/alpha","message":{"model":"claude-sonnet-9","usage":{"input_tokens":25000,"output_tokens":5000,"cache_creation_input_tokens":0,"cache_read_input_tokens":0}}}""",
            ]);

            // Grok in /repo/beta: today ($0.40) + 10 days ago ($0.20)
            var grokUsage = Path.Combine(home, ".grok", "sessions", "%2Frepo%2Fbeta", "sess-g1", "usage.json");
            Directory.CreateDirectory(Path.GetDirectoryName(grokUsage)!);
            File.WriteAllText(grokUsage, $$"""
                {
                  "sessionId": "sess-g1",
                  "updatedAt": "{{todayIso}}",
                  "turns": [
                    {
                      "turnNumber": 1,
                      "endedAt": "{{todayIso}}",
                      "primaryModelId": "grok-4.7-build",
                      "modelUsage": {
                        "grok-4.7-build": { "inputTokens": 10000, "outputTokens": 1000, "cachedReadTokens": 0, "cacheCreationTokens": 0, "totalTokens": 11000, "modelCalls": 1, "costUsdTicks": 4000000000 }
                      }
                    },
                    {
                      "turnNumber": 2,
                      "endedAt": "{{prevPeriodIso}}",
                      "primaryModelId": "grok-4.7-build",
                      "modelUsage": {
                        "grok-4.7-build": { "inputTokens": 5000, "outputTokens": 500, "cachedReadTokens": 0, "cacheCreationTokens": 0, "totalTokens": 5500, "modelCalls": 1, "costUsdTicks": 2000000000 }
                      }
                    }
                  ]
                }
                """);

            const string priceJson = """
                {
                  "anthropic": { "models": { "claude-sonnet-9": { "cost": { "input": 3, "output": 15 } } } },
                  "xai": { "models": { "grok-4-7": { "cost": { "input": 2, "output": 6 } } } }
                }
                """;

            var guard = new UsageBudgetGuard(new UsageBudgetSettings
            {
                Enabled = true,
                DailyLimitUsd = 2.00,
                WeeklyLimitUsd = 10.00,
                MonthlyLimitUsd = 40.00,
                PerAgentDailyLimits = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["claude"] = 0.70 },
                PerProjectDailyLimits = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["/repo/alpha"] = 0.50 },
            });

            await using var harness = new Harness
            {
                BudgetGuard = guard,
                PriceCatalog = _ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(priceJson))),
                Options = new PluginManagerOptions
                {
                    RestartDelays = [TimeSpan.FromMilliseconds(50)],
                    MaxCrashes = 3,
                    Budgets = TurnBudgets.Default,
                },
            };
            harness.Settings.Update(s => s.Appearance.Language = "en");
            CopyDirectory(PackageSource(), Path.Combine(harness.BuiltinRoot, Id));
            var pluginCatalog = new PluginCatalog(harness.Paths, harness.State, PluginHostInfo.Current(new SemanticVersion(1, 0, 0)),
                new PluginCatalogOptions { BuiltinRoots = [harness.BuiltinRoot] });
            var agentCatalog = new AgentCatalog(harness);
            harness.ExtraModules.Add(new FakeAgents());
            harness.ExtraModules.Add(new ProjectsModule(new StubProjects([
                new PluginProjectInfo("p-alpha", "Alpha", "/repo/alpha", null),
                new PluginProjectInfo("p-beta", "Beta", "/repo/beta", null),
            ])));
            harness.ExtraModules.Add(new FsModule(
                new FileAccessService(), new PluginAccessPolicy(), new NoTrashService(), harness.Paths, harness,
                new StubProjects([]), agentCatalog, pluginCatalog, home: new UserHome(home)));

            var manager = await harness.StartAsync();
            await manager.FireAsync("onAgentInstalled:claude");
            await Harness.WaitUntil(() => manager.Find(Id)?.State is PluginHostState.Running or PluginHostState.Failed);
            var plugin = manager.Find(Id)!;
            Assert.True(plugin.State == PluginHostState.Running, plugin.LastError);

            await plugin.InvokeAsync("view.open", ["view", "octopus.agent-usage.history", new JsonObject { ["instanceId"] = "tab:h", ["visible"] = true }],
                TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);

            // Wait for scan to finish and render both agents in the table.
            JsonNode? tree7 = null;
            await Harness.WaitUntil(() =>
            {
                var rendered = plugin.InvokeAsync("view.render", ["tab:h"], TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                var parsed = JsonNode.Parse(rendered);
                var table = Find(parsed, "Table");
                if (table?["p"]?["rows"]?.AsArray().Count >= 2)
                {
                    tree7 = parsed;
                    return true;
                }
                return false;
            }, 10_000);

            // Switch range to 7 days so today ($1.00 = $0.60+$0.40) compares against previous 7 days (0) and let's check 14 days vs previous 14 days!
            // Default is 14 days: current 14d includes today ($1.00) + 10 days ago ($0.50) = $1.50; previous 14d = $0.00.
            // Switch to 7 days: current 7d = $1.00 (claude $0.60, grok $0.40); previous 7d (days -13..-7, including -10d) = $0.50!
            var rangeSegmented = FindSegmentedWithOption(tree7!, "90")!;
            Assert.Contains(rangeSegmented["p"]!["options"]!.AsArray(), o => o?["value"]?.GetValue<string>() == "90");

            await plugin.InvokeAsync("view.event", ["tab:h", rangeSegmented["p"]!["onChange"]!["$h"]!.GetValue<string>(), new JsonArray("7")],
                TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);

            var treeAfter7 = JsonNode.Parse(await plugin.InvokeAsync("view.render", ["tab:h"], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken))!;

            // 1. Multi-series BarChart broken down by agent (claude + grok).
            var barChart = Find(treeAfter7, "BarChart")!;
            var series = barChart["p"]!["series"]!.AsArray();
            Assert.Equal(2, series.Count);
            var seriesNames = series.Select(s => s!["name"]!.GetValue<string>()).ToList();
            Assert.Contains("claude", seriesNames);
            Assert.Contains("grok", seriesNames);
            Assert.Equal("stacked", barChart["p"]!["mode"]!.GetValue<string>());
            Assert.True(barChart["p"]!["showLegend"]!.GetValue<bool>());

            // 2. Period-over-period (环比) comparison: current 7d = $1.00 vs previous 7d = $0.50 => +100%
            var text7 = RenderText(treeAfter7.ToJsonString());
            Assert.Contains("Period-over-period (vs previous 7 days)", text7);
            Assert.Contains("+100%", text7);
            Assert.Contains("$1.00 vs $0.50", text7);

            // 3. Budget utilization progress visualization: daily $1.00 / $2.00 (50%), claude $0.60 / $0.70 (86%), Alpha $0.60 / $0.50 (120%).
            Assert.Contains("Budget utilization", text7);
            Assert.Contains("$1.00 / $2.00 (50%)", text7);
            Assert.Contains("$0.60 / $0.70 (86%)", text7);
            Assert.Contains("$0.60 / $0.50 (120%)", text7);
            var progressNodes = FindAll(treeAfter7, "Progress");
            Assert.True(progressNodes.Count >= 5, $"Expected >=5 Progress bars for configured budgets, got {progressNodes.Count}");
            Assert.Contains(progressNodes, p => p["p"]?["level"]?.GetValue<string>() == "danger");
            Assert.Contains(progressNodes, p => p["p"]?["level"]?.GetValue<string>() == "warning");

            // 4. Switch chart mode to grouped and line.
            var chartModeSeg = FindSegmentedWithOption(treeAfter7, "grouped")!;
            await plugin.InvokeAsync("view.event", ["tab:h", chartModeSeg["p"]!["onChange"]!["$h"]!.GetValue<string>(), new JsonArray("grouped")],
                TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
            var treeGrouped = JsonNode.Parse(await plugin.InvokeAsync("view.render", ["tab:h"], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken))!;
            Assert.Equal("grouped", Find(treeGrouped, "BarChart")!["p"]!["mode"]!.GetValue<string>());

            await plugin.InvokeAsync("view.event", ["tab:h", chartModeSeg["p"]!["onChange"]!["$h"]!.GetValue<string>(), new JsonArray("line")],
                TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
            var treeLine = JsonNode.Parse(await plugin.InvokeAsync("view.render", ["tab:h"], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken))!;
            var lineChart = Find(treeLine, "LineChart")!;
            Assert.Equal(2, lineChart["p"]!["series"]!.AsArray().Count);

            // 5. Switch grouping to "By project" -> multi-series chart breaks down by project (Alpha, Beta).
            var groupSeg = FindSegmentedWithOption(treeLine, "project")!;
            await plugin.InvokeAsync("view.event", ["tab:h", groupSeg["p"]!["onChange"]!["$h"]!.GetValue<string>(), new JsonArray("project")],
                TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
            var treeProject = JsonNode.Parse(await plugin.InvokeAsync("view.render", ["tab:h"], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken))!;
            var projectSeriesNames = Find(treeProject, "LineChart")!["p"]!["series"]!.AsArray().Select(s => s!["name"]!.GetValue<string>()).ToList();
            Assert.Contains("Alpha", projectSeriesNames);
            Assert.Contains("Beta", projectSeriesNames);

            // 6. Switch range to 90 days -> includes 80-days-ago entry ($0.15) and shows 92-day retention note cleanly.
            var rangeSeg90 = FindSegmentedWithOption(treeProject, "90")!;
            await plugin.InvokeAsync("view.event", ["tab:h", rangeSeg90["p"]!["onChange"]!["$h"]!.GetValue<string>(), new JsonArray("90")],
                TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
            var tree90 = JsonNode.Parse(await plugin.InvokeAsync("view.render", ["tab:h"], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken))!;
            var text90 = RenderText(tree90.ToJsonString());
            Assert.Equal(90, Find(tree90, "LineChart")!["p"]!["categories"]!.AsArray().Count);
            Assert.Contains("90-day cost (API est.)", text90);
            Assert.Contains("$1.65", text90); // $0.60 + $0.30 + $0.15 + $0.40 + $0.20 = $1.65
            Assert.Contains("92 days", text90);

            await plugin.InvokeAsync("view.close", ["tab:h"], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
        }
        finally
        {
            try { Directory.Delete(home, true); } catch (IOException) { }
        }
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    private static JsonNode? Find(JsonNode? node, string type)
    {
        if (node is not JsonObject obj) return null;
        if (obj["t"]?.GetValue<string>() == type) return obj;
        foreach (var child in obj["c"]?.AsArray() ?? [])
        {
            if (Find(child, type) is { } found) return found;
        }
        return null;
    }

    private static List<JsonObject> FindAll(JsonNode? node, string type)
    {
        var results = new List<JsonObject>();
        Walk(node);
        return results;

        void Walk(JsonNode? cur)
        {
            if (cur is not JsonObject obj) return;
            if (obj["t"]?.GetValue<string>() == type) results.Add(obj);
            foreach (var child in obj["c"]?.AsArray() ?? []) Walk(child);
        }
    }

    private static JsonObject? FindSegmentedWithOption(JsonNode? node, string optionValue)
    {
        foreach (var seg in FindAll(node, "Segmented"))
        {
            var opts = seg["p"]?["options"]?.AsArray();
            if (opts is not null && opts.Any(o => o?["value"]?.GetValue<string>() == optionValue))
            {
                return seg;
            }
        }
        return null;
    }

    private static string RenderText(string json)
    {
        var sb = new StringBuilder();
        Walk(JsonNode.Parse(json));
        return sb.ToString();

        void Walk(JsonNode? n)
        {
            if (n is not JsonObject obj) return;
            var p = obj["p"];
            if (p is not null)
            {
                foreach (var prop in new[] { "value", "label", "detail", "title", "description", "text" })
                {
                    if (p[prop] is JsonValue v && v.TryGetValue<string>(out var s)) sb.AppendLine(s);
                }
            }
            foreach (var child in obj["c"]?.AsArray() ?? []) Walk(child);
        }
    }

    private sealed class StubProjects(IReadOnlyList<PluginProjectInfo> all) : IPluginProjectContext
    {
        public PluginProjectInfo? Current => null;
        public IReadOnlyList<PluginProjectInfo> All { get; } = all;
        public event EventHandler? CurrentChanged { add { } remove { } }
    }

    private sealed class FakeAgents : IPluginApiModule
    {
        public void Register(PluginApiRouter router)
        {
            router.Request("agents.list", (_, _) =>
            {
                var list = new JsonArray
                {
                    (JsonNode)new JsonObject { ["id"] = "claude", ["name"] = "Claude Code", ["installed"] = true },
                    (JsonNode)new JsonObject { ["id"] = "grok", ["name"] = "Grok CLI", ["installed"] = true },
                };
                return Task.FromResult(PluginReply.Of(list));
            });
            router.Request("agents.runProbe", (_, _) => Task.FromResult(PluginReply.Of(new JsonObject { ["ok"] = false, ["error"] = "NotDeclared" })));
            router.Sync("agents.accounts", _ => "[]");
            router.Request("agents.discoverAccounts", (_, _) => Task.FromResult(PluginReply.Of(new JsonArray())));
            router.Sync("agents.lastSignal", _ => "null");
            router.Sync("workspace.activeItem", _ => "null");
            router.Sync("app.state", _ => """{ "focused": true, "visible": true, "idleSeconds": 0 }""");
            router.Sync("fs.scopes", _ => "[]");
            router.Notify("indicators.create", _ => { });
            router.Notify("indicators.update", _ => { });
            router.Notify("indicators.remove", _ => { });
        }

        public void Subscribed(PluginHost plugin, PluginSubscription subscription) { }
        public void Reset(PluginHost plugin) { }
    }
}

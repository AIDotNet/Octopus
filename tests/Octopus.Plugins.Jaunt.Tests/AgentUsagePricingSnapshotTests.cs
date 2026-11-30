using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.FileSystem;
using Octopus.Platform;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Runtime.Modules;
using Octopus.Plugins.Security;
using Octopus.Plugins.Usage;
using Octopus.Storage;
using Xunit;

namespace Octopus.Plugins.Jaunt.Tests;

/// <summary>
/// Verifies Issue #140: usage history preserves price version snapshots across models.dev updates,
/// surfaces current-price delta and explicit re-estimation, and exports bills with disclaimers,
/// estimation timestamps, price source/version, and deterministic re-export amounts.
/// </summary>
public sealed class AgentUsagePricingSnapshotTests
{
    private const string Id = "octopus.agent-usage";

    private static string PackageSource([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "Octopus.App", "BuiltinPlugins", Id));

    [Fact]
    public async Task ScanAndExport_WithPriceA_ThenSwitchToPriceB_PreservesSnapshotA_ShowsDeltaAndReestimate_AndReexportReproducesExactAmounts()
    {
        var home = Directory.CreateTempSubdirectory("octopus-usage-snap-home-").FullName;
        try
        {
            var today = DateTimeOffset.UtcNow;
            var iso = today.ToString("O");

            // 1. Antigravity CLI: includes USER_INPUT with secret prompt text that must never be persisted.
            var agyLog = Path.Combine(home, ".gemini", "antigravity-cli", "brain", "conv-1", ".system_generated", "logs", "transcript.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(agyLog)!);
            File.WriteAllLines(agyLog, [
                $$"""{"step_index":1,"type":"USER_INPUT","created_at":"{{iso}}","content":"SECRET_CONVERSATION_PROMPT_TEXT"}""",
                $$"""{"step_index":2,"type":"PLANNER_RESPONSE","created_at":"{{iso}}","model":"gemini-4-neon-xhigh","status":"DONE","input_tokens":100000,"output_tokens":10000,"cache_read_tokens":200000}""",
            ]);

            // 2. Copilot CLI: non-cached input = 150000 - 100000 - 10000 = 40000, output = 5000, cacheRead = 100000, cacheWrite = 10000.
            var copilotLog = Path.Combine(home, ".copilot", "session-state", "sess-1", "events.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(copilotLog)!);
            File.WriteAllLines(copilotLog, [
                $$"""{"type":"session.usage_record","timestamp":"{{iso}}","id":"e1","data":{"usage":{"model":"gpt-6-luna","inputTokens":150000,"outputTokens":5000,"cacheReadTokens":100000,"cacheWriteTokens":10000,"serviceRequestId":"req-1"} } }""",
            ]);

            // 3. Grok CLI: direct costUsdTicks ($0.50), unaffected by API price changes.
            var grokUsage = Path.Combine(home, ".grok", "sessions", "%2Ftmp%2Fdemo", "sess-g1", "usage.json");
            Directory.CreateDirectory(Path.GetDirectoryName(grokUsage)!);
            File.WriteAllText(grokUsage, $$"""
                {
                  "sessionId": "sess-g1",
                  "updatedAt": "{{iso}}",
                  "turns": [
                    {
                      "turnNumber": 1,
                      "endedAt": "{{iso}}",
                      "primaryModelId": "grok-4.7-build",
                      "modelUsage": {
                        "grok-4.7-build": { "inputTokens": 20000, "outputTokens": 1000, "cachedReadTokens": 5000, "cacheCreationTokens": 0, "totalTokens": 21000, "modelCalls": 2, "costUsdTicks": 5000000000 }
                      }
                    }
                  ]
                }
                """);

            // Price A:
            //   agy|gemini-4-neon-xhigh: (100000*3 + 10000*15 + 200000*0.15)/1e6 = $0.48
            //   copilot|gpt-6-luna:      (40000*2 + 5000*10 + 100000*0.2 + 10000*2.5)/1e6 = $0.175
            //   grok|grok-4.7-build:     directCost = $0.50
            //   Total A = $1.155 ($1.16)
            const string priceA = """
                {
                  "google": { "models": { "gemini-4-neon": { "cost": { "input": 3, "output": 15, "cache_read": 0.15 } } } },
                  "openai": { "models": { "gpt-6-luna": { "cost": { "input": 2, "output": 10, "cache_read": 0.2, "cache_write": 2.5 } } } },
                  "xai": { "models": { "grok-4-7": { "cost": { "input": 2, "output": 6, "cache_read": 0.5 } } } }
                }
                """;
            // Price B (doubled API prices):
            //   agy|gemini-4-neon-xhigh: $0.96 (+$0.48)
            //   copilot|gpt-6-luna:      $0.35 (+$0.175)
            //   grok|grok-4.7-build:     directCost = $0.50 (+$0.00)
            //   Total B = $1.81 (+$0.655)
            const string priceB = """
                {
                  "google": { "models": { "gemini-4-neon": { "cost": { "input": 6, "output": 30, "cache_read": 0.3 } } } },
                  "openai": { "models": { "gpt-6-luna": { "cost": { "input": 4, "output": 20, "cache_read": 0.4, "cache_write": 5.0 } } } },
                  "xai": { "models": { "grok-4-7": { "cost": { "input": 10, "output": 30, "cache_read": 2.0 } } } }
                }
                """;
            var currentPriceJson = priceA;

            var dialogs = new FakeDialogModule();
            await using var harness = new Harness
            {
                PriceCatalog = _ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(currentPriceJson))),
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
            harness.ExtraModules.Add(new FakeAgents(includeFsScopes: false));
            harness.ExtraModules.Add(dialogs);
            harness.ExtraModules.Add(new FsModule(
                new FileAccessService(), new PluginAccessPolicy(), new NoTrashService(), harness.Paths, harness,
                new EmptyProjectContext(), agentCatalog, pluginCatalog, home: new UserHome(home)));

            var manager = await harness.StartAsync();
            await manager.FireAsync("onAgentInstalled:agy");
            await Harness.WaitUntil(() => manager.Find(Id)?.State is PluginHostState.Running or PluginHostState.Failed);
            var plugin = manager.Find(Id)!;
            Assert.True(plugin.State == PluginHostState.Running, plugin.LastError + "\n" + string.Join("\n", plugin.Log.Select(l => l.Text)));

            var context = new JsonObject { ["instanceId"] = "tab:history", ["visible"] = true };
            await plugin.InvokeAsync("view.open", ["view", "octopus.agent-usage.history", context], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);

            JsonNode? table = null;
            await Harness.WaitUntil(() =>
            {
                Assert.True(plugin.State == PluginHostState.Running, plugin.LastError + "\n" + string.Join("\n", plugin.Log.Select(l => l.Text)));
                var rendered = plugin.InvokeAsync("view.render", ["tab:history"], TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                table = Find(JsonNode.Parse(rendered), "Table");
                return table is not null && table["p"]!["rows"]!.AsArray().Count >= 3;
            }, 10_000);

            var rowsA = RowsById(table!);
            Assert.Equal(0.48, rowsA["agy|gemini-4-neon-xhigh"][2]!.GetValue<double>());
            Assert.Equal(0.18, rowsA["copilot|gpt-6-luna"][2]!.GetValue<double>());
            Assert.Equal(0.5, rowsA["grok|grok-4.7-build"][2]!.GetValue<double>());

            var renderedA = RenderText(await plugin.InvokeAsync("view.render", ["tab:history"], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken));
            Assert.Contains("API-equivalent", renderedA);
            Assert.Contains("not actual vendor billing", renderedA);
            Assert.Contains("models.dev", renderedA);

            // Verify persisted snapshot contains no conversation text.
            var filesDir = harness.Paths.FilesDirectoryOf(Id);
            var snapFile = Path.Combine(filesDir, "usage-snapshot.json");
            await Harness.WaitUntil(() => File.Exists(snapFile), 5_000);
            var snapText = await File.ReadAllTextAsync(snapFile, TestContext.Current.CancellationToken);
            Assert.DoesNotContain("SECRET_CONVERSATION_PROMPT_TEXT", snapText);
            Assert.Contains("models.dev", snapText);

            // Export with Price A as HTML and CSV.
            var billAHtmlPath = Path.Combine(filesDir, "bill-a.html");
            var billACsvPath = Path.Combine(filesDir, "bill-a.csv");
            await ExportBillAsync(plugin, "tab:history", dialogs, billAHtmlPath, "html");
            await ExportBillAsync(plugin, "tab:history", dialogs, billACsvPath, "csv");

            var billAHtml = await File.ReadAllTextAsync(billAHtmlPath, TestContext.Current.CancellationToken);
            var billACsv = await File.ReadAllTextAsync(billACsvPath, TestContext.Current.CancellationToken);
            Assert.Contains("$0.4800", billAHtml);
            Assert.Contains("$0.1750", billAHtml);
            Assert.Contains("$0.5000", billAHtml);
            Assert.Contains("$1.16", billAHtml);
            Assert.Contains("API price estimate, not actual vendor billing", billAHtml);
            Assert.Contains("Subscription plans are not billed per token", billAHtml);
            Assert.Contains("Estimated", billAHtml);
            Assert.Contains("models.dev", billAHtml);

            Assert.Contains("0.480000", billACsv);
            Assert.Contains("0.175000", billACsv);
            Assert.Contains("0.500000", billACsv);
            Assert.Contains("price_source,price_synced_at,estimated_at,estimate_note", billACsv);
            Assert.Contains("API price estimate, not actual vendor billing", billACsv);

            // Switch to Price B and trigger Rescan.
            currentPriceJson = priceB;
            var treeBeforeB = JsonNode.Parse(await plugin.InvokeAsync("view.render", ["tab:history"], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken))!;
            var rescanBtn = FindButtonByIcon(treeBeforeB, "lucide:refresh-cw")!;
            await plugin.InvokeAsync("view.event", ["tab:history", rescanBtn["p"]!["onClick"]!["$h"]!.GetValue<string>(), new JsonArray()], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);

            // Wait until re-estimate button appears (Price B delta visible).
            JsonNode? treeB = null;
            await Harness.WaitUntil(() =>
            {
                treeB = JsonNode.Parse(plugin.InvokeAsync("view.render", ["tab:history"], TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
                return FindButtonByIcon(treeB, "lucide:calculator") is not null;
            }, 10_000);

            var rowsB = RowsById(Find(treeB, "Table")!);
            // Price A snapshot amounts MUST remain preserved!
            Assert.Equal(0.48, rowsB["agy|gemini-4-neon-xhigh"][2]!.GetValue<double>());
            Assert.Equal(0.18, rowsB["copilot|gpt-6-luna"][2]!.GetValue<double>());
            Assert.Equal(0.5, rowsB["grok|grok-4.7-build"][2]!.GetValue<double>());
            // Price B current-price & delta columns visible at indices 8 and 9.
            Assert.Equal(0.96, rowsB["agy|gemini-4-neon-xhigh"][8]!.GetValue<double>());
            Assert.Equal("+$0.4800", rowsB["agy|gemini-4-neon-xhigh"][9]!.GetValue<string>());
            Assert.Equal(0.35, rowsB["copilot|gpt-6-luna"][8]!.GetValue<double>());
            Assert.Equal("+$0.1750", rowsB["copilot|gpt-6-luna"][9]!.GetValue<string>());
            Assert.Equal(0.5, rowsB["grok|grok-4.7-build"][8]!.GetValue<double>());
            Assert.Equal("$0.00", rowsB["grok|grok-4.7-build"][9]!.GetValue<string>());

            var textB = RenderText(treeB!.ToJsonString());
            Assert.Contains("Re-estimate at current prices", textB);
            Assert.Contains("+$0.6550", textB);

            // Re-open HistoryView and re-export current (still Price A snapshot) -> exact same amounts!
            await plugin.InvokeAsync("view.close", ["tab:history"], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
            await plugin.InvokeAsync("view.open", ["view", "octopus.agent-usage.history", new JsonObject { ["instanceId"] = "tab:history", ["visible"] = true }], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
            var reopenedCsvPath = Path.Combine(filesDir, "bill-a-reopened.csv");
            await ExportBillAsync(plugin, "tab:history", dialogs, reopenedCsvPath, "csv");
            var reopenedCsv = await File.ReadAllTextAsync(reopenedCsvPath, TestContext.Current.CancellationToken);
            Assert.Equal(billACsv, reopenedCsv);

            // Click "Re-estimate at current prices" -> snapshot updates to Price B.
            var calcBtn = FindButtonByIcon(JsonNode.Parse(await plugin.InvokeAsync("view.render", ["tab:history"], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken)), "lucide:calculator")!;
            await plugin.InvokeAsync("view.event", ["tab:history", calcBtn["p"]!["onClick"]!["$h"]!.GetValue<string>(), new JsonArray()], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
            await Harness.WaitUntil(() =>
            {
                var r = JsonNode.Parse(plugin.InvokeAsync("view.render", ["tab:history"], TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
                return FindButtonByIcon(r, "lucide:calculator") is null
                    && RowsById(Find(r, "Table")!)["agy|gemini-4-neon-xhigh"][2]!.GetValue<double>() == 0.96;
            }, 10_000);

            var treeAfterReestimate = JsonNode.Parse(await plugin.InvokeAsync("view.render", ["tab:history"], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken))!;
            var rowsReestimated = RowsById(Find(treeAfterReestimate, "Table")!);
            Assert.Equal(0.96, rowsReestimated["agy|gemini-4-neon-xhigh"][2]!.GetValue<double>());
            Assert.Equal(0.35, rowsReestimated["copilot|gpt-6-luna"][2]!.GetValue<double>());
            Assert.Equal(0.5, rowsReestimated["grok|grok-4.7-build"][2]!.GetValue<double>());

            // Even AFTER re-estimating to Price B, selecting the saved Price A snapshot in Export reproduces exact Price A amounts!
            var savedSnapCsvPath = Path.Combine(filesDir, "bill-a-saved-snap.csv");
            await ExportBillAsync(plugin, "tab:history", dialogs, savedSnapCsvPath, "csv", pickFirstSavedSnapshot: true);
            var savedSnapCsv = await File.ReadAllTextAsync(savedSnapCsvPath, TestContext.Current.CancellationToken);
            Assert.Equal(billACsv, savedSnapCsv);

            // Exporting current (now Price B) produces Price B amounts.
            var billBCsvPath = Path.Combine(filesDir, "bill-b.csv");
            await ExportBillAsync(plugin, "tab:history", dialogs, billBCsvPath, "csv");
            var billBCsv = await File.ReadAllTextAsync(billBCsvPath, TestContext.Current.CancellationToken);
            Assert.Contains("0.960000", billBCsv);
            Assert.Contains("0.350000", billBCsv);
            Assert.Contains("0.500000", billBCsv);

            await plugin.InvokeAsync("view.close", ["tab:history"], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
        }
        finally
        {
            try { Directory.Delete(home, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task RestartingPlugin_WithNewCatalogPrices_PreservesPersistedSnapshotA_AndShowsDelta()
    {
        var home = Directory.CreateTempSubdirectory("octopus-usage-restart-home-").FullName;
        var sharedRoot = Directory.CreateTempSubdirectory("octopus-usage-shared-root-").FullName;
        try
        {
            var iso = DateTimeOffset.UtcNow.ToString("O");
            var agyLog = Path.Combine(home, ".gemini", "antigravity-cli", "brain", "conv-1", ".system_generated", "logs", "transcript.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(agyLog)!);
            File.WriteAllLines(agyLog, [
                $$"""{"step_index":2,"type":"PLANNER_RESPONSE","created_at":"{{iso}}","model":"gemini-4-neon-xhigh","status":"DONE","input_tokens":100000,"output_tokens":10000,"cache_read_tokens":200000}""",
            ]);

            const string priceA = """{ "google": { "models": { "gemini-4-neon": { "cost": { "input": 3, "output": 15, "cache_read": 0.15 } } } } }""";
            const string priceB = """{ "google": { "models": { "gemini-4-neon": { "cost": { "input": 6, "output": 30, "cache_read": 0.3 } } } } }""";

            var appPaths = new FixedAppPaths(sharedRoot);
            CopyDirectory(PackageSource(), Path.Combine(appPaths.BuiltinRoot, Id));

            // Session 1: scan & export with Price A.
            var dialogs1 = new FakeDialogModule();
            string billACsv;
            await using (var h1 = CreateHarness(appPaths, home, _ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(priceA))), dialogs1, () => DateTimeOffset.UtcNow))
            {
                var m1 = await h1.StartAsync();
                await m1.FireAsync("onAgentInstalled:agy");
                await Harness.WaitUntil(() => m1.Find(Id)?.State is PluginHostState.Running or PluginHostState.Failed);
                var p1 = m1.Find(Id)!;
                await p1.InvokeAsync("view.open", ["view", "octopus.agent-usage.history", new JsonObject { ["instanceId"] = "tab:1", ["visible"] = true }], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
                await Harness.WaitUntil(() =>
                {
                    if (p1.State != PluginHostState.Running)
                        Assert.Fail($"State={p1.State}, Error={p1.LastError}\nLog:\n{string.Join("\n", p1.Log.Select(l => l.Text))}");
                    try
                    {
                        var r = JsonNode.Parse(p1.InvokeAsync("view.render", ["tab:1"], TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
                        return Find(r, "Table")?["p"]?["rows"]?.AsArray().Count >= 1;
                    }
                    catch (PluginInvokeException)
                    {
                        Assert.Fail($"Invoke failed! State={p1.State}, Error={p1.LastError}\nLog:\n{string.Join("\n", p1.Log.Select(l => l.Text))}");
                        return false;
                    }
                }, 10_000);
                var billAPath = Path.Combine(appPaths.FilesDir(Id), "session1-a.csv");
                await ExportBillAsync(p1, "tab:1", dialogs1, billAPath, "csv");
                billACsv = await File.ReadAllTextAsync(billAPath, TestContext.Current.CancellationToken);
                Assert.Contains("0.480000", billACsv);
            }

            // Session 2: restart plugin 2 days later so ModelPriceCatalog syncs Price B.
            var dialogs2 = new FakeDialogModule();
            await using (var h2 = CreateHarness(appPaths, home, _ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(priceB))), dialogs2, () => DateTimeOffset.UtcNow.AddDays(2)))
            {
                var m2 = await h2.StartAsync();
                await m2.FireAsync("onAgentInstalled:agy");
                await Harness.WaitUntil(() => m2.Find(Id)?.State is PluginHostState.Running or PluginHostState.Failed);
                var p2 = m2.Find(Id)!;
                await p2.InvokeAsync("view.open", ["view", "octopus.agent-usage.history", new JsonObject { ["instanceId"] = "tab:2", ["visible"] = true }], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);

                JsonNode? tree2 = null;
                await Harness.WaitUntil(() =>
                {
                    tree2 = JsonNode.Parse(p2.InvokeAsync("view.render", ["tab:2"], TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
                    return FindButtonByIcon(tree2, "lucide:calculator") is not null;
                }, 10_000);

                var rows2 = RowsById(Find(tree2, "Table")!);
                Assert.Equal(0.48, rows2["agy|gemini-4-neon-xhigh"][2]!.GetValue<double>());
                Assert.Equal(0.96, rows2["agy|gemini-4-neon-xhigh"][8]!.GetValue<double>());
                Assert.Equal("+$0.4800", rows2["agy|gemini-4-neon-xhigh"][9]!.GetValue<string>());

                // Re-exporting from persisted Snapshot A produces the exact same CSV amounts and price_synced_at.
                var reexportPath = Path.Combine(appPaths.FilesDir(Id), "session2-reexport-a.csv");
                await ExportBillAsync(p2, "tab:2", dialogs2, reexportPath, "csv");
                var reexportCsv = await File.ReadAllTextAsync(reexportPath, TestContext.Current.CancellationToken);
                Assert.Equal(billACsv, reexportCsv);
            }
        }
        finally
        {
            try { Directory.Delete(home, true); } catch (IOException) { }
            try { Directory.Delete(sharedRoot, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task TieredPricing_And_UnpricedToPricedTransition_AreExactAcrossDeltaAndReestimate()
    {
        var home = Directory.CreateTempSubdirectory("octopus-usage-tier-home-").FullName;
        try
        {
            var iso = DateTimeOffset.UtcNow.ToString("O");
            var copilotLog = Path.Combine(home, ".copilot", "session-state", "sess-tier", "events.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(copilotLog)!);
            File.WriteAllLines(copilotLog, [
                // Reply 1: prompt = 10,000 <= 272K (base tier), output = 1,000
                $$"""{"type":"session.usage_record","timestamp":"{{iso}}","id":"t1","data":{"usage":{"model":"gpt-6.1-sol","inputTokens":10000,"outputTokens":1000,"cacheReadTokens":0,"cacheWriteTokens":0,"serviceRequestId":"r1"} } }""",
                // Reply 2: prompt = 300,000 > 272K (context tier), output = 2,000
                $$"""{"type":"session.usage_record","timestamp":"{{iso}}","id":"t2","data":{"usage":{"model":"gpt-6.1-sol","inputTokens":300000,"outputTokens":2000,"cacheReadTokens":0,"cacheWriteTokens":0,"serviceRequestId":"r2"} } }""",
                // Reply 3: unpriced in Price A, priced in Price B (100,000 input, 10,000 output)
                $$"""{"type":"session.usage_record","timestamp":"{{iso}}","id":"t3","data":{"usage":{"model":"custom-alpha","inputTokens":100000,"outputTokens":10000,"cacheReadTokens":0,"cacheWriteTokens":0,"serviceRequestId":"r3"} } }""",
            ]);

            // Price A: gpt-6.1-sol base=(2,10), tier>272k=(4,15); custom-alpha missing.
            //   gpt-6.1-sol A = (10000*2 + 1000*10)/1e6 + (300000*4 + 2000*15)/1e6 = 0.03 + 1.23 = $1.26
            //   custom-alpha A = unpriced (cost=0)
            const string priceA = """
                {
                  "openai": { "models": {
                    "gpt-6.1-sol": { "cost": { "input": 2, "output": 10, "cache_read": 0.1, "cache_write": 2.5,
                      "tiers": [{ "input": 4, "output": 15, "cache_read": 0.2, "cache_write": 5, "tier": { "type": "context", "size": 272000 } }] } }
                  } }
                }
                """;
            // Price B: gpt-6.1-sol base=(3,10), tier>272k=(8,20); custom-alpha=(5,20).
            //   gpt-6.1-sol B = (10000*3 + 1000*10)/1e6 + (300000*8 + 2000*20)/1e6 = 0.04 + 2.44 = $2.48 (+$1.22)
            //   custom-alpha B = (100000*5 + 10000*20)/1e6 = $0.70 (+$0.70)
            const string priceB = """
                {
                  "openai": { "models": {
                    "gpt-6.1-sol": { "cost": { "input": 3, "output": 10, "cache_read": 0.1, "cache_write": 2.5,
                      "tiers": [{ "input": 8, "output": 20, "cache_read": 0.2, "cache_write": 5, "tier": { "type": "context", "size": 272000 } }] } },
                    "custom-alpha": { "cost": { "input": 5, "output": 20, "cache_read": 0.5, "cache_write": 6 } }
                  } }
                }
                """;
            var priceJson = priceA;

            await using var harness = new Harness
            {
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
            harness.ExtraModules.Add(new FakeAgents(includeFsScopes: false));
            harness.ExtraModules.Add(new FsModule(
                new FileAccessService(), new PluginAccessPolicy(), new NoTrashService(), harness.Paths, harness,
                new EmptyProjectContext(), agentCatalog, pluginCatalog, home: new UserHome(home)));

            var manager = await harness.StartAsync();
            await manager.FireAsync("onAgentInstalled:copilot");
            await Harness.WaitUntil(() => manager.Find(Id)?.State is PluginHostState.Running or PluginHostState.Failed);
            var plugin = manager.Find(Id)!;

            await plugin.InvokeAsync("view.open", ["view", "octopus.agent-usage.history", new JsonObject { ["instanceId"] = "tab:tier", ["visible"] = true }], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
            await Harness.WaitUntil(() =>
            {
                var r = JsonNode.Parse(plugin.InvokeAsync("view.render", ["tab:tier"], TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
                return Find(r, "Table")?["p"]?["rows"]?.AsArray().Count >= 2;
            }, 10_000);

            var rowsA = RowsById(Find(JsonNode.Parse(await plugin.InvokeAsync("view.render", ["tab:tier"], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken)), "Table")!);
            Assert.Equal(1.26, rowsA["copilot|gpt-6.1-sol"][2]!.GetValue<double>());
            Assert.Equal("—", rowsA["copilot|custom-alpha"][2]!.GetValue<string>());

            // Switch to Price B and Rescan.
            priceJson = priceB;
            var rescanBtn = FindButtonByIcon(JsonNode.Parse(await plugin.InvokeAsync("view.render", ["tab:tier"], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken)), "lucide:refresh-cw")!;
            await plugin.InvokeAsync("view.event", ["tab:tier", rescanBtn["p"]!["onClick"]!["$h"]!.GetValue<string>(), new JsonArray()], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);

            JsonNode? treeB = null;
            await Harness.WaitUntil(() =>
            {
                treeB = JsonNode.Parse(plugin.InvokeAsync("view.render", ["tab:tier"], TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
                return FindButtonByIcon(treeB, "lucide:calculator") is not null;
            }, 10_000);

            var rowsB = RowsById(Find(treeB, "Table")!);
            Assert.Equal(1.26, rowsB["copilot|gpt-6.1-sol"][2]!.GetValue<double>());
            Assert.Equal(2.48, rowsB["copilot|gpt-6.1-sol"][8]!.GetValue<double>());
            Assert.Equal("+$1.22", rowsB["copilot|gpt-6.1-sol"][9]!.GetValue<string>());
            Assert.Equal("—", rowsB["copilot|custom-alpha"][2]!.GetValue<string>());
            Assert.Equal(0.7, rowsB["copilot|custom-alpha"][8]!.GetValue<double>());
            Assert.Equal("+$0.7000", rowsB["copilot|custom-alpha"][9]!.GetValue<string>());

            // Re-estimate at current prices -> updates both models and clears unpriced state.
            var calcBtn = FindButtonByIcon(treeB, "lucide:calculator")!;
            await plugin.InvokeAsync("view.event", ["tab:tier", calcBtn["p"]!["onClick"]!["$h"]!.GetValue<string>(), new JsonArray()], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);

            await Harness.WaitUntil(() =>
            {
                var r = JsonNode.Parse(plugin.InvokeAsync("view.render", ["tab:tier"], TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
                return FindButtonByIcon(r, "lucide:calculator") is null
                    && RowsById(Find(r, "Table")!)["copilot|gpt-6.1-sol"][2]!.GetValue<double>() == 2.48;
            }, 10_000);

            var rowsAfter = RowsById(Find(JsonNode.Parse(await plugin.InvokeAsync("view.render", ["tab:tier"], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken)), "Table")!);
            Assert.Equal(2.48, rowsAfter["copilot|gpt-6.1-sol"][2]!.GetValue<double>());
            Assert.Equal(0.7, rowsAfter["copilot|custom-alpha"][2]!.GetValue<double>());

            await plugin.InvokeAsync("view.close", ["tab:tier"], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
        }
        finally
        {
            try { Directory.Delete(home, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task ChineseLocale_RendersAndExports_RequiredDisclaimers_AndReestimateButton()
    {
        var home = Directory.CreateTempSubdirectory("octopus-usage-zh-home-").FullName;
        try
        {
            var iso = DateTimeOffset.UtcNow.ToString("O");
            var agyLog = Path.Combine(home, ".gemini", "antigravity-cli", "brain", "conv-1", ".system_generated", "logs", "transcript.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(agyLog)!);
            File.WriteAllLines(agyLog, [
                $$"""{"step_index":2,"type":"PLANNER_RESPONSE","created_at":"{{iso}}","model":"gemini-4-neon-xhigh","status":"DONE","input_tokens":100000,"output_tokens":10000,"cache_read_tokens":200000}""",
            ]);

            const string priceA = """{ "google": { "models": { "gemini-4-neon": { "cost": { "input": 3, "output": 15, "cache_read": 0.15 } } } } }""";
            const string priceB = """{ "google": { "models": { "gemini-4-neon": { "cost": { "input": 6, "output": 30, "cache_read": 0.3 } } } } }""";
            var priceJson = priceA;
            var dialogs = new FakeDialogModule();

            await using var harness = new Harness
            {
                PriceCatalog = _ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(priceJson))),
                Options = new PluginManagerOptions
                {
                    RestartDelays = [TimeSpan.FromMilliseconds(50)],
                    MaxCrashes = 3,
                    Budgets = TurnBudgets.Default,
                },
            };
            harness.Settings.Update(s => s.Appearance.Language = "zh-CN");
            CopyDirectory(PackageSource(), Path.Combine(harness.BuiltinRoot, Id));
            var pluginCatalog = new PluginCatalog(harness.Paths, harness.State, PluginHostInfo.Current(new SemanticVersion(1, 0, 0)),
                new PluginCatalogOptions { BuiltinRoots = [harness.BuiltinRoot] });
            var agentCatalog = new AgentCatalog(harness);
            harness.ExtraModules.Add(new FakeAgents(includeFsScopes: false));
            harness.ExtraModules.Add(dialogs);
            harness.ExtraModules.Add(new FsModule(
                new FileAccessService(), new PluginAccessPolicy(), new NoTrashService(), harness.Paths, harness,
                new EmptyProjectContext(), agentCatalog, pluginCatalog, home: new UserHome(home)));

            var manager = await harness.StartAsync();
            await manager.FireAsync("onAgentInstalled:agy");
            await Harness.WaitUntil(() => manager.Find(Id)?.State is PluginHostState.Running or PluginHostState.Failed);
            var plugin = manager.Find(Id)!;

            await plugin.InvokeAsync("view.open", ["view", "octopus.agent-usage.history", new JsonObject { ["instanceId"] = "tab:zh", ["visible"] = true }], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
            await Harness.WaitUntil(() =>
            {
                var r = JsonNode.Parse(plugin.InvokeAsync("view.render", ["tab:zh"], TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
                return Find(r, "Table")?["p"]?["rows"]?.AsArray().Count >= 1;
            }, 10_000);

            var billZhHtmlPath = Path.Combine(harness.Paths.FilesDirectoryOf(Id), "bill-zh.html");
            await ExportBillAsync(plugin, "tab:zh", dialogs, billZhHtmlPath, "html");
            var billZhHtml = await File.ReadAllTextAsync(billZhHtmlPath, TestContext.Current.CancellationToken);
            Assert.Contains("API 价格估算，非供应商实付金额", billZhHtml);
            Assert.Contains("订阅套餐不按 token 计费，以上金额为 API 等效估算", billZhHtml);
            Assert.Contains("估算时间", billZhHtml);
            Assert.Contains("价格版本", billZhHtml);

            priceJson = priceB;
            var rescanBtn = FindButtonByIcon(JsonNode.Parse(await plugin.InvokeAsync("view.render", ["tab:zh"], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken)), "lucide:refresh-cw")!;
            await plugin.InvokeAsync("view.event", ["tab:zh", rescanBtn["p"]!["onClick"]!["$h"]!.GetValue<string>(), new JsonArray()], TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);

            JsonNode? treeZhB = null;
            await Harness.WaitUntil(() =>
            {
                treeZhB = JsonNode.Parse(plugin.InvokeAsync("view.render", ["tab:zh"], TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
                return FindButtonByIcon(treeZhB, "lucide:calculator") is not null;
            }, 10_000);
            var textZhB = RenderText(treeZhB!.ToJsonString());
            Assert.Contains("按当前价格重新估算", textZhB);
            Assert.Contains("API 价格估算，非供应商实付金额", textZhB);
        }
        finally
        {
            try { Directory.Delete(home, true); } catch (IOException) { }
        }
    }

    private static async Task ExportBillAsync(
        PluginHost plugin,
        string historyInstanceId,
        FakeDialogModule dialogs,
        string savePath,
        string format,
        bool pickFirstSavedSnapshot = false)
    {
        var historyTree = JsonNode.Parse(await plugin.InvokeAsync("view.render", [historyInstanceId], TimeSpan.FromSeconds(5)))!;
        var exportBtn = FindButtonByIcon(historyTree, "lucide:receipt-text")!;
        dialogs.SavePaths.Enqueue(savePath);
        dialogs.ResetLastDialog();

        // Opening the dialog blocks the view.event call until the dialog closes, so launch it without awaiting first.
        var openTask = plugin.InvokeAsync("view.event", [historyInstanceId, exportBtn["p"]!["onClick"]!["$h"]!.GetValue<string>(), new JsonArray()], TimeSpan.FromSeconds(10));
        await Harness.WaitUntil(() => dialogs.CurrentDialog is not null, 5_000);
        var dialogId = dialogs.CurrentDialog!.InstanceId;

        if (pickFirstSavedSnapshot)
        {
            var dlgTree = JsonNode.Parse(await plugin.InvokeAsync("view.render", [dialogId], TimeSpan.FromSeconds(5)))!;
            var select = Find(dlgTree, "Select")!;
            var options = select["p"]!["options"]!.AsArray();
            Assert.True(options.Count >= 2, "Expected at least one saved export snapshot.");
            var savedId = options[1]!["value"]!.GetValue<string>();
            await plugin.InvokeAsync("view.event", [dialogId, select["p"]!["onChange"]!["$h"]!.GetValue<string>(), new JsonArray(savedId)], TimeSpan.FromSeconds(5));
        }

        if (format != "html")
        {
            var dlgTree = JsonNode.Parse(await plugin.InvokeAsync("view.render", [dialogId], TimeSpan.FromSeconds(5)))!;
            var seg = Find(dlgTree, "Segmented")!;
            await plugin.InvokeAsync("view.event", [dialogId, seg["p"]!["onChange"]!["$h"]!.GetValue<string>(), new JsonArray(format)], TimeSpan.FromSeconds(5));
        }

        var readyTree = JsonNode.Parse(await plugin.InvokeAsync("view.render", [dialogId], TimeSpan.FromSeconds(5)))!;
        var downloadBtn = FindButtonByIcon(readyTree, "lucide:download")!;
        await plugin.InvokeAsync("view.event", [dialogId, downloadBtn["p"]!["onClick"]!["$h"]!.GetValue<string>(), new JsonArray()], TimeSpan.FromSeconds(5));

        await openTask;
        await Harness.WaitUntil(() => File.Exists(savePath), 5_000);
    }

    private static RestartableHarness CreateHarness(
        FixedAppPaths appPaths,
        string home,
        Func<CancellationToken, Task<Stream>> priceCatalog,
        FakeDialogModule dialogs,
        Func<DateTimeOffset> clock) =>
        new(appPaths, home, priceCatalog, dialogs, clock);

    private static Dictionary<string, JsonArray> RowsById(JsonNode table) =>
        table["p"]!["rows"]!.AsArray().ToDictionary(
            r => r!["id"]!.GetValue<string>(),
            r => r!["cells"]!.AsArray());

    private static string RenderText(string json) =>
        JsonNode.Parse(json)!.ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });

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

    private static JsonNode? FindButtonByIcon(JsonNode? node, string icon)
    {
        if (node is not JsonObject obj) return null;
        if (obj["t"]?.GetValue<string>() == "Button" && obj["p"]?["icon"]?.GetValue<string>() == icon) return obj;
        foreach (var child in obj["c"]?.AsArray() ?? [])
        {
            if (FindButtonByIcon(child, icon) is { } found) return found;
        }
        return null;
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private sealed class FixedAppPaths(string root) : IAppPaths
    {
        public string DataDirectory => Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");
        public string BuiltinRoot => Path.Combine(root, "builtin");
        public string FilesDir(string id) => new PluginPaths(this).FilesDirectoryOf(id);
    }

    private sealed class RestartableHarness : IAsyncDisposable
    {
        private readonly FixedAppPaths _appPaths;
        private readonly PluginPaths _paths;
        private readonly ModelPriceCatalog _prices;
        private readonly UsageRegistry _usage;
        private readonly PluginConfigStore _config;
        private readonly MemoryState _state = new();
        private readonly InMemorySettingsStore _settings = new();
        private readonly CapturingModule _captured = new();
        private readonly string _home;
        private readonly FakeDialogModule _dialogs;
        private PluginManager? _manager;

        public RestartableHarness(
            FixedAppPaths appPaths,
            string home,
            Func<CancellationToken, Task<Stream>> priceCatalog,
            FakeDialogModule dialogs,
            Func<DateTimeOffset> clock)
        {
            _appPaths = appPaths;
            _home = home;
            _dialogs = dialogs;
            _paths = new PluginPaths(appPaths);
            _prices = new ModelPriceCatalog(_paths, priceCatalog, clock);
            _usage = new UsageRegistry(_paths);
            _config = new PluginConfigStore(_paths);
            _settings.Update(s => s.Appearance.Language = "en");
        }

        public async Task<PluginManager> StartAsync()
        {
            SemanticVersion.TryParse("1.0.0", out var version);
            var host = PluginHostInfo.Current(version);
            var catalog = new PluginCatalog(_paths, _state, host, new PluginCatalogOptions { BuiltinRoots = [_appPaths.BuiltinRoot] });
            var agentCatalog = new AgentCatalog(_appPaths);
            IPluginApiModule[] modules =
            [
                new EnvModule(host, _settings),
                new StorageModule(),
                new ConfigModule(_config),
                new UsageModule(_usage),
                new ModelPricesModule(_prices),
                _captured,
                new FakeAgents(includeFsScopes: false),
                _dialogs,
                new FsModule(new FileAccessService(), new PluginAccessPolicy(), new NoTrashService(), _paths, _appPaths, new EmptyProjectContext(), agentCatalog, catalog, home: new UserHome(_home)),
            ];
            var options = new PluginManagerOptions
            {
                RestartDelays = [TimeSpan.FromMilliseconds(50)],
                MaxCrashes = 3,
                Budgets = TurnBudgets.Default,
            };
            _manager = new PluginManager(catalog, _state, new JauntPluginRuntimeFactory(), modules, _paths, options);
            await _manager.StartAsync();
            return _manager;
        }

        public async ValueTask DisposeAsync()
        {
            if (_manager is not null) await _manager.DisposeAsync();
            _prices.Dispose();
        }
    }

    private sealed class FakeDialogModule : IPluginApiModule
    {
        public sealed record OpenDialog(string InstanceId, TaskCompletionSource<JsonNode?> Tcs);
        public OpenDialog? CurrentDialog { get; private set; }
        public ConcurrentQueue<string> SavePaths { get; } = new();

        public void ResetLastDialog() => CurrentDialog = null;

        public void Register(PluginApiRouter router)
        {
            router.Request("ui.dialog.open", (call, _) =>
            {
                var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
                CurrentDialog = new OpenDialog(call.RequiredString("instanceId"), tcs);
                return tcs.Task.ContinueWith(t => PluginReply.Of(t.Result));
            });
            router.Notify("ui.dialog.close", call =>
            {
                var id = call.RequiredString("instanceId");
                if (CurrentDialog?.InstanceId == id) CurrentDialog.Tcs.TrySetResult(null);
            });
            router.Request("ui.pickSaveLocation", (_, _) =>
            {
                if (!SavePaths.TryDequeue(out var path)) return Task.FromResult(PluginReply.Of((JsonNode?)null));
                return Task.FromResult(PluginReply.Of(path));
            });
        }
    }

    private sealed class EmptyProjectContext : IPluginProjectContext
    {
        public PluginProjectInfo? Current => null;
        public IReadOnlyList<PluginProjectInfo> All { get; } = [];
        public event EventHandler? CurrentChanged { add { } remove { } }
    }

    private sealed class FakeAgents(bool includeFsScopes = true) : IPluginApiModule
    {
        public void Register(PluginApiRouter router)
        {
            router.Request("agents.list", (_, _) =>
            {
                var list = new JsonArray();
                foreach (var (id, name) in new[]
                {
                    ("claude", "Claude Code"), ("codex", "Codex CLI"), ("agy", "Antigravity CLI"),
                    ("copilot", "GitHub Copilot CLI"), ("grok", "Grok CLI"), ("cursor", "Cursor"), ("opencode", "OpenCode"),
                    ("devin", "Devin CLI"),
                })
                {
                    list.Add((JsonNode)new JsonObject { ["id"] = id, ["name"] = name, ["installed"] = true });
                }
                return Task.FromResult(PluginReply.Of(list));
            });
            router.Request("agents.runProbe", (_, _) => Task.FromResult(PluginReply.Of(new JsonObject { ["ok"] = false, ["error"] = "NotDeclared" })));
            router.Sync("agents.accounts", _ => "[]");
            router.Request("agents.discoverAccounts", (_, _) => Task.FromResult(PluginReply.Of(new JsonArray())));
            router.Sync("agents.lastSignal", _ => "null");
            router.Sync("workspace.activeItem", _ => "null");
            router.Sync("app.state", _ => """{ "focused": true, "visible": true, "idleSeconds": 0 }""");
            if (includeFsScopes) router.Sync("fs.scopes", _ => "[]");
            router.Notify("indicators.create", _ => { });
            router.Notify("indicators.update", _ => { });
            router.Notify("indicators.remove", _ => { });
        }
    }
}

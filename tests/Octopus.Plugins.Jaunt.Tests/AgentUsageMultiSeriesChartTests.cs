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

using System.Text.Json.Nodes;
using Xunit;

namespace Octopus.Plugins.Jaunt.Tests;

/// <summary>An open popover whose plugin keeps its state in plain variables shows a change without being opened again.</summary>
public sealed class PopoverRefreshTests
{
    private const string Main =
        """
        import { indicators, statusBar, commands, ui } from 'octopus';
        let preset = 'frosty', saved = 'no', external = 0;
        export function activate() {
          const make = api => {
            const item = api.create('acme.pop.item');
            item.popover = { render: () => ui.column({}, [
              ui.text(`${preset}/${saved}/${external}`),
              ui.segmented({ key: 'preset', value: preset, options: [{ value: 'frosty', label: 'A' }, { value: 'gale', label: 'B' }],
                onChange: async v => { preset = v; await Promise.resolve(); await Promise.resolve(); saved = 'yes'; } }),
              ui.input({ key: 'note', value: '', onChange: () => {} }),
            ]) };
            return item;
          };
          const items = [make(indicators), make(statusBar)];
          commands.register('acme.pop.external', () => { external++; items.forEach(i => i.update({ text: String(external) })); });
        }
        """;

    [Theory]
    [InlineData("indicator")]
    [InlineData("statusBar")]
    public async Task Popover_is_sent_again_after_its_own_event_and_after_item_update_but_not_when_nothing_changed(string kind)
    {
        await using var harness = new Harness();
        harness.Plugin("acme.pop", Main);
        var manager = await harness.StartAsync();
        var plugin = await manager.EnsureActiveAsync("acme.pop", waitForActivation: true, TestContext.Current.CancellationToken);
        Assert.NotNull(plugin);

        var opened = JsonNode.Parse(await Invoke($"{kind}.click:acme.pop.item"))!;
        var instance = opened["instanceId"]!.GetValue<string>();
        var controls = opened["tree"]!["c"]!.AsArray();
        Assert.Equal("frosty/no/0", controls[0]!["p"]!["value"]!.GetValue<string>());

        // An input handler that changes nothing must not send a tree: it would put the old text back while typing.
        await Invoke("view.event", instance, HandlerOf(controls[2]!), new JsonArray("typed"));
        await Invoke("view.render", instance);
        Assert.Empty(Updates());

        await Invoke("view.event", instance, HandlerOf(controls[1]!), new JsonArray("gale"));
        await Harness.WaitUntil(() => Updates().Contains("gale/yes/0"), 5_000, () => string.Join(", ", Updates()));

        await Invoke("command:acme.pop.external");
        await Harness.WaitUntil(() => Updates().Contains("gale/yes/1"), 5_000, () => string.Join(", ", Updates()));

        await Invoke("view.close", instance);
        var count = Updates().Count;
        await Invoke("command:acme.pop.external");
        await Invoke("view.render", instance);
        Assert.Equal(count, Updates().Count);

        Task<string> Invoke(string method, params JsonNode?[] args) =>
            plugin.InvokeAsync(method, new JsonArray(args), TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);

        List<string> Updates() =>
            [.. harness.Captured.Notifications.Where(n => n.Method == "view.update").Select(n => n.Args!["tree"]!["c"]![0]!["p"]!["value"]!.GetValue<string>())];
    }

    private static string HandlerOf(JsonNode node) => node["p"]!["onChange"]!["$h"]!.GetValue<string>();
}

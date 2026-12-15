using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Plugins.Rendering;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using Xunit;

namespace Octopus.App.Tests;

public sealed class PluginUiReconciliationTests
{
    private sealed class NullSink : IUiEventSink
    {
        public void Fire(string handlerId, JsonArray args) { }
        public void ExecuteCommand(string commandId, JsonArray args) { }
        public Task<string?> PickPathAsync(bool folder, string? title) => Task.FromResult<string?>(null);
    }

    [AvaloniaFact]
    public void Incremental_flex_replace_keeps_surviving_children_attached_across_insert_remove_and_reorder()
    {
        var renderer = new UiRenderer(new NullSink());
        static JsonObject Row(params string[] keys) => new()
        {
            ["t"] = "Column",
            ["c"] = new JsonArray([.. keys.Select(k => new JsonObject
            {
                ["t"] = "Text",
                ["k"] = k,
                ["p"] = new JsonObject { ["text"] = k },
            })]),
        };

        var root = renderer.Render(Row("a", "b", "c"), null);
        var window = new Window { Width = 320, Height = 200, Content = root };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var grid = Assert.IsType<Grid>(Assert.IsType<Border>(root).Child);
            var controlA = grid.Children[0];
            var controlB = grid.Children[1];
            var controlC = grid.Children[2];

            var detachA = 0;
            var detachB = 0;
            var detachC = 0;
            controlA.DetachedFromVisualTree += (_, _) => detachA++;
            controlB.DetachedFromVisualTree += (_, _) => detachB++;
            controlC.DetachedFromVisualTree += (_, _) => detachC++;

            // Insert "d" at the end: a, b, c must stay attached (zero detaches).
            root = renderer.Render(Row("a", "b", "c", "d"), root);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(4, grid.Children.Count);
            Assert.Same(controlA, grid.Children[0]);
            Assert.Same(controlB, grid.Children[1]);
            Assert.Same(controlC, grid.Children[2]);
            Assert.Equal(0, detachA);
            Assert.Equal(0, detachB);
            Assert.Equal(0, detachC);

            // Remove "b" from the middle: a and c must stay attached without detaching.
            root = renderer.Render(Row("a", "c", "d"), root);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(3, grid.Children.Count);
            Assert.Same(controlA, grid.Children[0]);
            Assert.Same(controlC, grid.Children[1]);
            Assert.Equal(0, detachA);
            Assert.Equal(1, detachB);
            Assert.Equal(0, detachC);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void List_component_inside_section_renders_visible_rows_with_template()
    {
        var renderer = new UiRenderer(new NullSink());
        var tree = new JsonObject
        {
            ["t"] = "Scroll",
            ["p"] = new JsonObject { ["direction"] = "vertical" },
            ["c"] = new JsonArray
            {
                new JsonObject
                {
                    ["t"] = "Column",
                    ["c"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["t"] = "Section",
                            ["p"] = new JsonObject { ["title"] = "Saved Connections (2)", ["expanded"] = true },
                            ["c"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["t"] = "List",
                                    ["p"] = new JsonObject
                                    {
                                        ["items"] = new JsonArray
                                        {
                                            new JsonObject { ["id"] = "pg", ["title"] = "Main Postgres", ["subtitle"] = "127.0.0.1:5432" },
                                            new JsonObject { ["id"] = "rd", ["title"] = "Cache Redis", ["subtitle"] = "127.0.0.1:6379" },
                                        },
                                    },
                                },
                            },
                        },
                    },
                },
            },
        };

        var root = renderer.Render(tree, null);
        var window = new Window { Width = 360, Height = 420, Content = root };
        window.Show();
        try
        {
            Frames.Pump();
            var list = root.GetVisualDescendants().OfType<ListBox>().Single();
            Assert.Contains("plugin-list", list.Classes);
            Assert.NotNull(list.Template);
            Assert.True(list.Bounds.Height > 0, $"Expected positive ListBox height, got {list.Bounds.Height}");
            var items = list.GetVisualDescendants().OfType<ListBoxItem>().ToList();
            Assert.Equal(2, items.Count);
            Assert.All(items, item => Assert.True(item.Bounds.Height > 0, $"Expected visible ListBoxItem height, got {item.Bounds.Height}"));
            var titles = list.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.Contains("Main Postgres", titles);
            Assert.Contains("Cache Redis", titles);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Table_component_auto_sizes_wide_multi_column_tables_without_starving_sibling_columns()
    {
        var renderer = new UiRenderer(new NullSink());
        var bigJson = "{\"items\":[" + string.Join(",", Enumerable.Range(0, 40).Select(i => $"{{\"id\":{i},\"name\":\"value_{i}\"}}")) + "]}";
        var tree = new JsonObject
        {
            ["t"] = "Table",
            ["p"] = new JsonObject
            {
                ["columns"] = new JsonArray
                {
                    new JsonObject { ["id"] = "c0", ["title"] = "id" },
                    new JsonObject { ["id"] = "c1", ["title"] = "name" },
                    new JsonObject { ["id"] = "c2", ["title"] = "status" },
                    new JsonObject { ["id"] = "c3", ["title"] = "created_at" },
                    new JsonObject { ["id"] = "c4", ["title"] = "payload_json" },
                    new JsonObject { ["id"] = "c5", ["title"] = "updated_at" },
                },
                ["rows"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["id"] = 0,
                        ["cells"] = new JsonArray { 1, "alice", "active", "2026-12-14 10:00:00", bigJson, "2026-12-14 11:00:00" },
                    },
                },
            },
        };

        var table = Assert.IsType<Table>(renderer.Render(tree, null));
        Assert.Equal(6, table.Columns.Count);
        var minWidthKey = TableTokens.Key(TableTokenKind.MinTableWidth);
        Assert.True(table.Resources.TryGetValue(minWidthKey, out var rawMinWidth));
        Assert.True(Assert.IsType<double>(rawMinWidth) > 560);
        foreach (var col in table.Columns)
        {
            Assert.True(col.Width.IsAbsolute, $"Expected pixel width for column '{col.Key}', got {col.Width}");
            Assert.InRange(col.Width.Value, 96, 260);
        }
    }
}

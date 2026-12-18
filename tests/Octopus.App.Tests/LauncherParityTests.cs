using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Agents;
using Octopus.App.AgentLauncher;
using Octopus.App.Localization;
using Octopus.Core.Agents;
using Xunit;

namespace Octopus.App.Tests;

public sealed class LauncherParityTests
{
    [Fact]
    public void LaunchPanel_switching_agents_updates_models_and_efforts_from_catalog()
    {
        using var session = AwTestApp.Fresh();
        var catalog = new AgentCatalog(session.Paths);

        var panel = new AwAgentLaunchPanel
        {
            SelectedAgentId = "claude",
            SelectedAgentName = "Claude Code",
            AgentCatalog = catalog,
            SettingsStore = session.Settings,
        };

        using var handle = session.MountNode(panel, new Size(460, 620));

        var claudeTexts = CollectTexts(handle.Root.RootElement);
        var claudeModelIds = CollectModelIds(handle.Root.RootElement);
        Assert.DoesNotContain(claudeTexts, static t => string.Equals(t, "Claude Sonnet 4.5", StringComparison.Ordinal));
        Assert.DoesNotContain(claudeTexts, static t => string.Equals(t, "GPT-5", StringComparison.Ordinal));
        Assert.DoesNotContain(claudeTexts, static t => string.Equals(t, "Gemini 2.5 Pro", StringComparison.Ordinal));

        var claudeModels = catalog.Find("claude")?.Capabilities.Model?.Options;
        Assert.NotNull(claudeModels);
        Assert.NotEmpty(claudeModels!);
        Assert.Contains(claudeModelIds, id => string.Equals(id, claudeModels[0].Id, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(claudeTexts, t => string.Equals(t, panel.CurrentModels[0].Label, StringComparison.Ordinal));

        // Switch agent to Codex CLI — models must dynamically change to Codex models, not stay stuck on Claude.
        panel.SelectedAgentId = "codex";
        panel.SelectedAgentName = "Codex CLI";
        session.PumpFrames(2);

        var codexTexts = CollectTexts(handle.Root.RootElement);
        var codexModelIds = CollectModelIds(handle.Root.RootElement);
        var codexModels = catalog.Find("codex")?.Capabilities.Model?.Options;
        Assert.NotNull(codexModels);
        Assert.NotEmpty(codexModels!);
        Assert.Contains(codexModelIds, id => string.Equals(id, codexModels[0].Id, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(codexTexts, t => string.Equals(t, panel.CurrentModels[0].Label, StringComparison.Ordinal));
        Assert.DoesNotContain(codexModelIds, id => string.Equals(id, claudeModels[0].Id, StringComparison.OrdinalIgnoreCase));

        // Switch agent to Antigravity CLI — models must update again to Antigravity catalog models.
        panel.SelectedAgentId = "agy";
        panel.SelectedAgentName = "Antigravity CLI";
        session.PumpFrames(2);

        var agyTexts = CollectTexts(handle.Root.RootElement);
        var agyModelIds = CollectModelIds(handle.Root.RootElement);
        var agyModels = catalog.Find("agy")?.Capabilities.Model?.Options;
        Assert.NotNull(agyModels);
        Assert.NotEmpty(agyModels!);
        Assert.Contains(agyModelIds, id => string.Equals(id, agyModels[0].Id, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(agyTexts, t => string.Equals(t, panel.CurrentModels[0].Label, StringComparison.Ordinal));
        Assert.DoesNotContain(agyModelIds, id => string.Equals(id, codexModels[0].Id, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void LaunchPanel_emits_launch_spec_for_selected_agent()
    {
        using var session = AwTestApp.Fresh();
        var catalog = new AgentCatalog(session.Paths);

        AwAgentLaunchSpec? emitted = null;
        var panel = new AwAgentLaunchPanel
        {
            SelectedAgentId = "codex",
            SelectedAgentName = "Codex CLI",
            AgentCatalog = catalog,
            SettingsStore = session.Settings,
            OnLaunchSpecRequested = spec => emitted = spec,
        };

        using var handle = session.MountNode(panel, new Size(460, 640));

        // Pick an explicit Codex catalog model row before launching.
        var modelRow = FindFirstNonEmptyModelRow(handle.Root.RootElement);
        Assert.NotNull(modelRow);
        var expectedModelId = modelRow!.GetAttribute("data-model-id");
        Assert.False(string.IsNullOrWhiteSpace(expectedModelId));
        ClickElement(handle, modelRow);

        var launchBtn = FindLaunchGuiButton(handle.Root.RootElement);
        Assert.NotNull(launchBtn);
        ClickElement(handle, launchBtn!);

        Assert.NotNull(emitted);
        Assert.Equal("codex", emitted!.AgentId);
        Assert.Equal(AgentSurface.Gui, emitted.Surface);
        Assert.Equal(expectedModelId, emitted.ModelId);
    }

    private static Element? FindFirstNonEmptyModelRow(Element root)
    {
        if (string.Equals(root.GetAttribute("data-slot"), "launcher-model-row", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(root.GetAttribute("data-model-id")))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindFirstNonEmptyModelRow(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static void ClickElement(AwMountedNodeHandle handle, Element element)
    {
        var rect = element.GetBoundingRect();
        Assert.True(rect.Width > 0 && rect.Height > 0, $"Expected clickable element to have positive bounds, got {rect.Width}x{rect.Height}.");
        var center = new Point((float)(rect.X + (rect.Width * 0.5)), (float)(rect.Y + (rect.Height * 0.5)));
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            center,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 1,
            center,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20));
        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in up);
        handle.Session.PumpFrames(2);
    }

    private static Element? FindLaunchGuiButton(Element root)
    {
        if (FindByAttr(root, "data-action", "launch-gui") is { } direct)
        {
            return direct;
        }

        var footer = FindByAttr(root, "data-slot", "launcher-footer");
        if (footer is null)
        {
            return null;
        }

        var expectedLabel = AppLangResources.Get(AppLangResourceKind.LaunchGui);
        return FindElementContainingText(footer, expectedLabel);
    }

    private static Element? FindElementContainingText(Element root, string text)
    {
        if (string.Equals(root.TextContent?.Trim(), text, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindElementContainingText(child, text) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static List<string> CollectTexts(Element root)
    {
        var list = new List<string>();
        WalkTexts(root, list);
        return list;
    }

    private static void WalkTexts(Element el, List<string> texts)
    {
        if (el.IsTextNode && !string.IsNullOrWhiteSpace(el.TextContent))
        {
            texts.Add(el.TextContent.Trim());
        }

        foreach (var child in el.Children)
        {
            WalkTexts(child, texts);
        }
    }

    private static List<string> CollectModelIds(Element root)
    {
        var list = new List<string>();
        WalkModelIds(root, list);
        return list;
    }

    private static void WalkModelIds(Element el, List<string> modelIds)
    {
        if (string.Equals(el.GetAttribute("data-slot"), "launcher-model-row", StringComparison.Ordinal)
            && el.GetAttribute("data-model-id") is { Length: > 0 } modelId)
        {
            modelIds.Add(modelId);
        }

        foreach (var child in el.Children)
        {
            WalkModelIds(child, modelIds);
        }
    }

    private static Element? FindByAttr(Element root, string name, string value)
    {
        if (string.Equals(root.GetAttribute(name), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttr(child, name, value) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}

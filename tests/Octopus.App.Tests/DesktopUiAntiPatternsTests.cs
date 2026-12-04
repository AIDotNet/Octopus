using System.Text.RegularExpressions;
using System.Xml.Linq;
using Octopus.App.AgentGui;
using Octopus.App.Sidebar;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using TKCode.Arc.Icons.Lucide;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Regression tests guarding Desktop UI hygiene across Batches 1–4:
/// no text/emoji pseudo-icons, no inline StreamGeometry or raw StatusMark bindings,
/// no hardcoded hex colors outside themed dictionaries, and no PluginText bypasses
/// in core cross-device / sidebar / explorer ViewModels.
/// </summary>
public sealed partial class DesktopUiAntiPatternsTests
{
    private static readonly string[] ForbiddenPseudoIcons =
        [">", "›", "▸", "▾", "↳", "→", "←", "↑", "↓", "⚡", "☁", "🖥", "🗑", "■", "⇄"];

    [GeneratedRegex(@"#[0-9A-Fa-f]{6}(?:[0-9A-Fa-f]{2})?\b")]
    private static partial Regex HexColorRegex();

    private static string FindDesktopSourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Octopus.App");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate src/Octopus.App from AppContext.BaseDirectory.");
    }

    [Fact]
    public void All_desktop_axaml_has_no_pseudo_icon_glyphs_StreamGeometry_StatusMark_or_hardcoded_hex_colors()
    {
        var root = FindDesktopSourceRoot();
        var files = Directory.GetFiles(root, "*.axaml", SearchOption.AllDirectories);
        Assert.NotEmpty(files);

        var inlineGeometries = new List<string>();
        var rawStatusMarks = new List<string>();
        var pseudoIcons = new List<string>();
        var hardcodedHexes = new List<string>();

        foreach (var file in files)
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            var text = File.ReadAllText(file);

            if (text.Contains("<StreamGeometry", StringComparison.Ordinal))
            {
                inlineGeometries.Add(rel);
            }
            if (text.Contains("StatusMark", StringComparison.Ordinal))
            {
                rawStatusMarks.Add(rel);
            }

            var doc = XDocument.Parse(text);
            foreach (var elem in doc.Descendants())
            {
                if (elem.Name.LocalName == "Path"
                    && rel != "Workspace/StarOnGitHubButton.axaml" // official GitHub octicon brand mark
                    && elem.Attribute("Data")?.Value is { Length: > 0 } pathData
                    && !pathData.StartsWith('{'))
                {
                    inlineGeometries.Add($"{rel}:Path");
                }

                foreach (var attr in elem.Attributes())
                {
                    var name = attr.Name.LocalName;
                    var value = attr.Value;

                    if (name is "Text" or "Content" && !value.StartsWith('{'))
                    {
                        if (ForbiddenPseudoIcons.Any(p => value.Contains(p, StringComparison.Ordinal)))
                        {
                            pseudoIcons.Add($"{rel}:{elem.Name.LocalName}[{name}=\"{value}\"]");
                        }
                    }

                    // Theme definitions live exclusively in Common/AppStyles.axaml; BoxShadow strings are exempt.
                    if (rel == "Common/AppStyles.axaml") continue;
                    if (name == "BoxShadow") continue;
                    if (elem.Name.LocalName == "Setter"
                        && string.Equals(elem.Attribute("Property")?.Value, "BoxShadow", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (HexColorRegex().IsMatch(value))
                    {
                        hardcodedHexes.Add($"{rel}:{elem.Name.LocalName}[{name}=\"{value}\"]");
                    }
                }
            }
        }

        Assert.Empty(inlineGeometries);
        Assert.Empty(rawStatusMarks);
        Assert.Empty(pseudoIcons);
        Assert.Empty(hardcodedHexes);
    }

    [Fact]
    public void AppStyles_theme_dictionaries_provide_distinct_light_and_dark_cloud_contrast()
    {
        var path = Path.Combine(FindDesktopSourceRoot(), "Common", "AppStyles.axaml");
        var doc = XDocument.Load(path);

        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var themeDicts = doc.Descendants()
            .Where(e => e.Name.LocalName == "ResourceDictionary" && e.Attribute(x + "Key") is not null)
            .ToDictionary(e => e.Attribute(x + "Key")!.Value, StringComparer.Ordinal);

        Assert.True(themeDicts.ContainsKey("Default"), "Missing Default (Light) theme dictionary in AppStyles.axaml");
        Assert.True(themeDicts.ContainsKey("Dark"), "Missing Dark theme dictionary in AppStyles.axaml");

        static string? ColorOf(XElement dict, XNamespace xNs, string key) =>
            dict.Elements()
                .FirstOrDefault(e => e.Attribute(xNs + "Key")?.Value == key)
                ?.Attribute("Color")?.Value;

        var lightCloud = ColorOf(themeDicts["Default"], x, "OctopusCloudForeground");
        var darkCloud = ColorOf(themeDicts["Dark"], x, "OctopusCloudForeground");
        Assert.False(string.IsNullOrWhiteSpace(lightCloud));
        Assert.False(string.IsNullOrWhiteSpace(darkCloud));
        Assert.NotEqual(lightCloud, darkCloud);

        var lightWarnBg = ColorOf(themeDicts["Default"], x, "OctopusWarningTintBackground");
        var darkWarnBg = ColorOf(themeDicts["Dark"], x, "OctopusWarningTintBackground");
        Assert.False(string.IsNullOrWhiteSpace(lightWarnBg));
        Assert.False(string.IsNullOrWhiteSpace(darkWarnBg));
        Assert.NotEqual(lightWarnBg, darkWarnBg);
    }

    [Fact]
    public void Core_cross_device_and_sidebar_viewmodels_do_not_bypass_xlf_with_PluginText()
    {
        var root = FindDesktopSourceRoot();
        string[] guardedFiles =
        [
            "Sidebar/ItemRowViewModel.cs",
            "Sidebar/WorkspaceGroupViewModel.cs",
            "Sidebar/DeviceSwitcherViewModel.cs",
            "Sidebar/DeviceEntryViewModel.cs",
            "Sidebar/ProjectPanelViewModel.cs",
            "Explorer/ExplorerPanelViewModel.cs",
            "AgentGui/RemoteAgentGuiTabViewModel.cs",
        ];

        var violations = new List<string>();
        foreach (var rel in guardedFiles)
        {
            var content = File.ReadAllText(Path.Combine(root, rel));
            if (content.Contains("PluginText.Get", StringComparison.Ordinal))
            {
                violations.Add(rel);
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void Desktop_viewmodels_expose_vector_icons_instead_of_pseudo_icon_text()
    {
        // CollabRibbonNodeViewModel provides vector LucideIconKind for child/peer/parent markers.
        var childNode = new CollabRibbonNodeViewModel("c1", "child", "codex", "Worker", "working", null, false, () => { });
        var peerNode = new CollabRibbonNodeViewModel("p1", "peer", "claude", "Peer", "idle", null, false, () => { });
        var parentNode = new CollabRibbonNodeViewModel("r1", "parent", "agy", "Lead", "idle", null, false, () => { });
        Assert.Equal(LucideIconKind.CornerDownRight, childNode.PrefixIconKind);
        Assert.Equal(LucideIconKind.ArrowLeftRight, peerNode.PrefixIconKind);
        Assert.Equal(LucideIconKind.ArrowUp, parentNode.PrefixIconKind);

        // ItemRowViewModel signals tunnel model via bool flag rather than embedding an emoji in text.
        var tunnelItem = new ProjectItem
        {
            Id = "item-tunnel",
            Kind = ProjectItemKind.Agent,
            AgentId = "codex",
            Title = "Tunnel task",
            Launch = new AgentLaunchOptions { BackendRef = AgentBackendRefs.Tunnel("prov-1") },
        };
        var row = new ItemRowViewModel(
            tunnelItem,
            modelName: "MyProvider · gpt-5",
            isActive: false,
            activate: _ => { },
            rename: (_, _) => { },
            restart: _ => Task.CompletedTask,
            moveToNewGroup: _ => { },
            close: _ => Task.CompletedTask);

        Assert.True(row.IsTunnelModel);
        Assert.DoesNotContain('⚡', row.ModelName ?? "");
        Assert.DoesNotContain('→', row.FetchBackWorkspaceLabel);
        Assert.DoesNotContain('→', row.RemoveWorkspaceLabel);
    }
}

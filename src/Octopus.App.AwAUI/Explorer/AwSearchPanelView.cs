using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using Octopus.App.AwAUI.Common.Icons;
using Octopus.App.Localization;
using ArcInput = AwA.Arc.Input;
using Component = AwAUI.UI.Component;

namespace Octopus.App.AwAUI.Explorer;

/// <summary>
/// Global workspace text search panel with crisp regex / case / whole-word toggle pills,
/// include glob filter, and file-grouped match results with line number badges and match highlights.
/// </summary>
public sealed class AwSearchPanelView : Component
{
    public string Query { get; set; } = string.Empty;

    public string IncludeGlob { get; set; } = string.Empty;

    public bool CaseSensitive { get; set; }

    public bool WholeWord { get; set; }

    public bool UseRegex { get; set; }

    public IReadOnlyList<AwSearchResultGroup> Results { get; set; } = [];

    public Action<string>? OnQueryChanged { get; set; }

    public Action<string>? OnIncludeGlobChanged { get; set; }

    public Action<bool>? OnCaseSensitiveChanged { get; set; }

    public Action<bool>? OnWholeWordChanged { get; set; }

    public Action<bool>? OnUseRegexChanged { get; set; }

    public Action<string>? OnSearchSubmitted { get; set; }

    public Action<AwSearchResultMatch>? OnMatchClicked { get; set; }

    protected override void OnMount()
    {
        AwExplorerStyles.EnsureRegistered();
    }

    protected override Node Build()
    {
        AwExplorerStyles.EnsureRegistered();
        var resultNodes = new NodeList();
        var totalMatches = 0;

        foreach (var group in Results)
        {
            totalMatches += group.Matches.Count;
            var groupDiv = new Div
            {
                Key = group.FilePath,
                Attributes = { ["data-slot"] = "search-file-group" },
                Style = "display: flex; flex-direction: column; gap: 2px; margin-bottom: 6px;",
                Children =
                {
                    new Div
                    {
                        Style = "display: flex; flex-direction: row; align-items: center; gap: 6px; padding: 3px 4px; min-width: 0;",
                        Children =
                        {
                            new FileIconView { IconKey = FileIcons.KeyFor(group.RelativePath, isDirectory: false), Size = 14 },
                            new Span
                            {
                                Class = "octopus-tree-name",
                                Style = "font-size: 11.5px; font-weight: 600; color: var(--arc-foreground);",
                                Attributes = { ["title"] = group.RelativePath },
                                Children = { new Text(group.RelativePath) },
                            },
                            new Badge
                            {
                                Variant = BadgeVariant.Secondary,
                                Children = new NodeList { new Text(group.Matches.Count.ToString(CultureInfo.InvariantCulture)) },
                            },
                        },
                    },
                },
            };

            foreach (var match in group.Matches)
            {
                var captured = match;
                groupDiv.Children.Add(new Div
                {
                    Key = $"{match.FilePath}:{match.LineNumber}:{match.Column}",
                    Class = "octopus-file-tree-row",
                    Attributes = { ["data-slot"] = "search-match-row" },
                    Style = "padding: 2px 6px 2px 18px; gap: 6px;",
                    OnClick = _ => OnMatchClicked?.Invoke(captured),
                    Children =
                    {
                        new Span
                        {
                            Class = "octopus-search-line-badge",
                            Attributes = { ["data-slot"] = "search-line-badge" },
                            Children = { new Text(match.LineNumber.ToString(CultureInfo.InvariantCulture)) },
                        },
                        BuildHighlightedLine(match, Query),
                    },
                });
            }

            resultNodes.Add(groupDiv);
        }

        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

        return new Div
        {
            Attributes =
            {
                ["data-slot"] = "search-panel-view",
                ["data-match-count"] = totalMatches.ToString(CultureInfo.InvariantCulture),
            },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; padding: 8px; gap: 6px; min-height: 0;",
            Children =
            {
                new SearchField
                {
                    Size = ControlSize.Small,
                    Value = Query,
                    Placeholder = AppLangResources.Get(AppLangResourceKind.ExplorerSearchContentPlaceholder),
                    ValueChanged = v => OnQueryChanged?.Invoke(v),
                    OnSubmit = v => OnSearchSubmitted?.Invoke(v),
                    Rest = new AttributeDictionary { ["data-slot"] = "search-query-input" },
                },
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 4px; flex-shrink: 0;",
                    Children =
                    {
                        new Div
                        {
                            Class = CaseSensitive ? "octopus-search-toggle active" : "octopus-search-toggle",
                            Attributes =
                            {
                                ["data-slot"] = "search-case-toggle",
                                ["title"] = isZh ? "区分大小写" : "Match Case",
                            },
                            OnClick = _ => OnCaseSensitiveChanged?.Invoke(!CaseSensitive),
                            Children = [new Text("Aa")],
                        },
                        new Div
                        {
                            Class = WholeWord ? "octopus-search-toggle active" : "octopus-search-toggle",
                            Attributes =
                            {
                                ["data-slot"] = "search-word-toggle",
                                ["title"] = isZh ? "全词匹配" : "Match Whole Word",
                            },
                            OnClick = _ => OnWholeWordChanged?.Invoke(!WholeWord),
                            Children = [new Text("ab")],
                        },
                        new Div
                        {
                            Class = UseRegex ? "octopus-search-toggle active" : "octopus-search-toggle",
                            Attributes =
                            {
                                ["data-slot"] = "search-regex-toggle",
                                ["title"] = isZh ? "使用正则表达式" : "Use Regular Expression",
                            },
                            OnClick = _ => OnUseRegexChanged?.Invoke(!UseRegex),
                            Children = [new Text(".*")],
                        },
                        new ArcInput
                        {
                            Size = ControlSize.Small,
                            Value = IncludeGlob,
                            Placeholder = isZh ? "包含文件 (如 *.cs)" : "files to include (e.g. *.cs)",
                            ValueChanged = v => OnIncludeGlobChanged?.Invoke(v),
                            Class = "flex-1",
                        },
                    },
                },
                new ScrollArea
                {
                    Orientation = ScrollOrientation.Vertical,
                    ShowFadeMask = false,
                    Class = "flex-1 min-h-0",
                    Children = new NodeList
                    {
                        resultNodes.Count == 0
                            ? new EmptyState
                            {
                                Icon = ArcIcons.Search,
                                Description = string.IsNullOrWhiteSpace(Query)
                                    ? AppLangResources.Get(AppLangResourceKind.ExplorerSearchContentPlaceholder)
                                    : AppLangResources.Get(AppLangResourceKind.ExplorerNoMatches),
                            }
                            : new Div
                            {
                                Style = "display: flex; flex-direction: column;",
                                Children = resultNodes,
                            },
                    },
                },
            },
        };
    }

    private static Node BuildHighlightedLine(AwSearchResultMatch match, string query)
    {
        var raw = match.LineText ?? string.Empty;
        var leadingTrim = 0;
        while (leadingTrim < raw.Length && char.IsWhiteSpace(raw[leadingTrim]))
        {
            leadingTrim++;
        }

        var trimmed = raw[leadingTrim..].TrimEnd();
        var start = match.MatchLength > 0 ? match.MatchStart - leadingTrim : -1;
        var length = match.MatchLength;

        if ((start < 0 || start + length > trimmed.Length) && !string.IsNullOrEmpty(query))
        {
            start = trimmed.IndexOf(query, StringComparison.OrdinalIgnoreCase);
            length = start >= 0 ? query.Length : 0;
        }

        if (start >= 0 && length > 0 && start + length <= trimmed.Length)
        {
            var before = trimmed[..start];
            var hit = trimmed[start..(start + length)];
            var after = trimmed[(start + length)..];
            return new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; flex: 1; min-width: 0; overflow: hidden; font-family: var(--arc-font-mono); font-size: 11.5px; white-space: nowrap;",
                Children =
                [
                    new Text(before),
                    new Span
                    {
                        Class = "octopus-search-highlight",
                        Attributes = { ["data-slot"] = "search-match-highlight" },
                        Children = { new Text(hit) },
                    },
                    new Text(after),
                ],
            };
        }

        return new Span
        {
            Class = "octopus-tree-name",
            Style = "font-family: var(--arc-font-mono); font-size: 11.5px;",
            Children = { new Text(trimmed) },
        };
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwSearchPanelView)other;
        Query = o.Query;
        IncludeGlob = o.IncludeGlob;
        CaseSensitive = o.CaseSensitive;
        WholeWord = o.WholeWord;
        UseRegex = o.UseRegex;
        Results = o.Results;
        OnQueryChanged = o.OnQueryChanged;
        OnIncludeGlobChanged = o.OnIncludeGlobChanged;
        OnCaseSensitiveChanged = o.OnCaseSensitiveChanged;
        OnWholeWordChanged = o.OnWholeWordChanged;
        OnUseRegexChanged = o.OnUseRegexChanged;
        OnSearchSubmitted = o.OnSearchSubmitted;
        OnMatchClicked = o.OnMatchClicked;
    }
}

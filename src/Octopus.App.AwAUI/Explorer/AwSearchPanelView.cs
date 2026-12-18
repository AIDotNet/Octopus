using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using Octopus.App.AwAUI.Common.Icons;
using ArcButton = AwA.Arc.Button;
using ArcInput = AwA.Arc.Input;
using Component = AwAUI.UI.Component;

namespace Octopus.App.AwAUI.Explorer;

/// <summary>
/// Global workspace text search panel with case/whole-word/regex toggles, include glob filter, and
/// file-grouped match results that navigate directly to line &amp; column.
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

    protected override Node Build()
    {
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
                        Style = "display: flex; flex-direction: row; align-items: center; gap: 6px; padding: 3px 4px;",
                        Children =
                        {
                            new FileIconView { IconKey = FileIcons.KeyFor(group.RelativePath, isDirectory: false), Size = 14 },
                            new Span
                            {
                                Style = "font-size: var(--arc-type-xs); font-weight: 600; flex: 1;",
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
                    Class = "octopus-row",
                    Attributes = { ["data-slot"] = "search-match-row" },
                    Style = "padding: 2px 6px 2px 22px; gap: 6px;",
                    OnClick = _ => OnMatchClicked?.Invoke(captured),
                    Children =
                    {
                        new Span
                        {
                            Style = "font-family: var(--arc-font-mono); font-size: 11px; color: var(--arc-text-muted); min-width: 28px;",
                            Children = { new Text(match.LineNumber.ToString(CultureInfo.InvariantCulture)) },
                        },
                        new Span
                        {
                            Style = "font-family: var(--arc-font-mono); font-size: var(--arc-type-xs); flex: 1;",
                            Children = { new Text(match.LineText.Trim()) },
                        },
                    },
                });
            }

            resultNodes.Add(groupDiv);
        }

        return new Div
        {
            Attributes =
            {
                ["data-slot"] = "search-panel-view",
                ["data-match-count"] = totalMatches.ToString(CultureInfo.InvariantCulture),
            },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; padding: 8px; gap: 6px;",
            Children =
            {
                new SearchField
                {
                    Size = ControlSize.Small,
                    Value = Query,
                    Placeholder = "Search across files...",
                    ValueChanged = v => OnQueryChanged?.Invoke(v),
                    OnSubmit = v => OnSearchSubmitted?.Invoke(v),
                    Rest = new AttributeDictionary { ["data-slot"] = "search-query-input" },
                },
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 4px;",
                    Children =
                    {
                        new ArcButton
                        {
                            Variant = CaseSensitive ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            OnClick = _ => OnCaseSensitiveChanged?.Invoke(!CaseSensitive),
                            Rest = new AttributeDictionary { ["data-slot"] = "search-case-toggle" },
                            Children = new NodeList { new Text("Aa") },
                        },
                        new ArcButton
                        {
                            Variant = WholeWord ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            OnClick = _ => OnWholeWordChanged?.Invoke(!WholeWord),
                            Rest = new AttributeDictionary { ["data-slot"] = "search-word-toggle" },
                            Children = new NodeList { new Text("ab") },
                        },
                        new ArcButton
                        {
                            Variant = UseRegex ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            OnClick = _ => OnUseRegexChanged?.Invoke(!UseRegex),
                            Rest = new AttributeDictionary { ["data-slot"] = "search-regex-toggle" },
                            Children = new NodeList { new Text(".*") },
                        },
                        new ArcInput
                        {
                            Size = ControlSize.Small,
                            Value = IncludeGlob,
                            Placeholder = "files to include (e.g. *.cs)",
                            ValueChanged = v => OnIncludeGlobChanged?.Invoke(v),
                            Class = "flex-1",
                        },
                    },
                },
                new ScrollArea
                {
                    Orientation = ScrollOrientation.Vertical,
                    ShowFadeMask = false,
                    Class = "flex-1",
                    Children = new NodeList
                    {
                        resultNodes.Count == 0
                            ? new EmptyState
                            {
                                Icon = ArcIcons.Search,
                                Description = string.IsNullOrWhiteSpace(Query) ? "Enter text to search the workspace." : "No results found.",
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

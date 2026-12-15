using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Octopus.App.Common;
using Octopus.App.Localization;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Explorer.Solution;

public partial class SolutionTabView : UserControl
{
    private SolutionPanelViewModel? _model;

    public SolutionTabView()
    {
        InitializeComponent();
        Tree.ChildrenSelector = static node => (node as SolutionNodeViewModel)?.Children;
        Tree.HeaderSelector = static node => (node as SolutionNodeViewModel)?.Name;
        Tree.ItemExpanded += OnItemExpanded;
        Tree.ItemCollapsed += OnItemCollapsed;
        Tree.ItemInvoked += OnItemInvoked;
        Tree.AddHandler(PointerPressedEvent, OnTreePointerPressed, RoutingStrategies.Tunnel);
        Tree.AddHandler(ContextRequestedEvent, OnTreeContextRequested, RoutingStrategies.Tunnel);
        NuGetSearchInput.AddHandler(KeyDownEvent, OnNuGetSearchKeyDown, RoutingStrategies.Tunnel);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _model?.ExpandRootRequested -= OnExpandRootRequested;

        _model = DataContext as SolutionPanelViewModel;
        if (_model is null) return;

        _model.ExpandRootRequested += OnExpandRootRequested;

        MenuFactory.Attach(Tree,
        [
            new(AppLangResources.Get(AppLangResourceKind.ExplorerOpen), _model.OpenContextCommand, Glyph: ArcIcons.FileText),
            new(AppLangResources.Get(AppLangResourceKind.SolutionEditProjectFile), _model.EditProjectFileCommand, Glyph: Lucide.Geometry(LucideIconKind.FilePen)),
            new(AppLangResources.Get(AppLangResourceKind.SolutionBuild), _model.BuildCommand, SeparatorBefore: true, Glyph: Lucide.Geometry(LucideIconKind.Wrench)),
            new(AppLangResources.Get(AppLangResourceKind.SolutionRebuild), _model.RebuildCommand, Glyph: Lucide.Geometry(LucideIconKind.RotateCcw)),
            new(AppLangResources.Get(AppLangResourceKind.SolutionClean), _model.CleanCommand, Glyph: Lucide.Geometry(LucideIconKind.Trash2)),
            new(AppLangResources.Get(AppLangResourceKind.SolutionRestore), _model.RestoreCommand, Glyph: Lucide.Geometry(LucideIconKind.Download)),
            new(AppLangResources.Get(AppLangResourceKind.SolutionPublish), _model.PublishCommand, Glyph: Lucide.Geometry(LucideIconKind.Rocket)),
            new(AppLangResources.Get(AppLangResourceKind.SolutionDebug), _model.DebugProjectCommand, SeparatorBefore: true, Glyph: Lucide.Geometry(LucideIconKind.Bug)),
            new(AppLangResources.Get(AppLangResourceKind.SolutionManageNuGet), _model.OpenNuGetManagerCommand, SeparatorBefore: true, Glyph: Lucide.Geometry(LucideIconKind.Package)),
        ]);

        if (_model.Roots.Count > 0)
        {
            ExpandRoot(_model.Roots[0]);
        }
    }

    private void OnExpandRootRequested(object? sender, SolutionNodeViewModel root) => ExpandRoot(root);

    private void ExpandRoot(SolutionNodeViewModel root) => Tree.Expand(root);

    private void OnItemExpanded(object? sender, TreeViewItemEventArgs e)
    {
        if (e.Item is not SolutionNodeViewModel node) return;
        node.IsExpanded = true;
        _ = _model?.EnsureLoadedAsync(node);
    }

    private void OnItemCollapsed(object? sender, TreeViewItemEventArgs e)
    {
        if (e.Item is SolutionNodeViewModel node)
        {
            node.IsExpanded = false;
        }
    }

    private void OnItemInvoked(object? sender, TreeViewItemEventArgs e)
    {
        if (e.Item is SolutionNodeViewModel node)
        {
            _model?.RequestOpen(node);
        }
    }

    private void OnNuGetSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None) return;
        if (_model?.SearchNuGetCommand.CanExecute(null) == true)
        {
            _model.SearchNuGetCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnTreePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_model is null) return;
        var props = e.GetCurrentPoint(Tree).Properties;
        var isContextClick = props.IsRightButtonPressed
            || (OperatingSystem.IsMacOS() && props.IsLeftButtonPressed && e.KeyModifiers.HasFlag(KeyModifiers.Control));
        if (!isContextClick) return;
        SetContextTarget(NodeAt(e.Source) ?? NodeAtPoint(e.GetPosition(Tree)));
    }

    private void OnTreeContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (_model is null) return;
        if (e.TryGetPosition(Tree, out var pos))
        {
            SetContextTarget(NodeAt(e.Source) ?? NodeAtPoint(pos));
        }
        else
        {
            _model.ContextNode = _model.SelectedNode;
        }
    }

    private void SetContextTarget(SolutionNodeViewModel? node)
    {
        if (_model is null) return;
        _model.ContextNode = node;
        if (node is not null)
        {
            _model.SelectedNode = node;
        }
    }

    private SolutionNodeViewModel? NodeAtPoint(Point point) =>
        Tree.InputHitTest(point) is { } hit ? NodeAt(hit) : null;

    private static SolutionNodeViewModel? NodeAt(object? source)
    {
        for (var visual = source as Visual; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual.DataContext is SolutionNodeViewModel node) return node;
            if (visual is Control control)
            {
                foreach (var child in control.GetVisualChildren())
                {
                    if (child is ContentPresenter { Content: SolutionNodeViewModel presented }) return presented;
                }
            }
        }

        for (var element = source as StyledElement; element is not null; element = element.Parent)
        {
            if (element.DataContext is SolutionNodeViewModel node) return node;
        }

        return null;
    }
}

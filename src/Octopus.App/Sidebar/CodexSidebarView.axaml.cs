using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Plugins;
using Octopus.Plugins.Runtime;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Sidebar;

public partial class CodexSidebarView : UserControl
{
    private CodexSidebarViewModel? _vm;

    public CodexSidebarView()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _vm?.CloseProjectPopoverRequested -= OnClosePopoverRequested;
        _vm = DataContext as CodexSidebarViewModel;
        _vm?.CloseProjectPopoverRequested += OnClosePopoverRequested;
    }

    private void OnClosePopoverRequested(object? sender, EventArgs e) => ProjectActionPopover.Close();

    private void OnProjectMoreClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: CodexProjectNodeViewModel node } anchor && _vm is not null)
        {
            _vm.PrepareProjectPopover(node);
            ProjectActionPopover.ShowAt(anchor);
        }
    }

    private void OnSessionRowDataContextChanged(object? sender, EventArgs e)
    {
        if (sender is not Control control || control.DataContext is not CodexSessionItemViewModel row)
        {
            return;
        }
        var detached = AppHost.Services.GetService(typeof(Windows.IDetachedWindowService)) as Windows.IDetachedWindowService;
        var entries = new List<MenuFactory.Entry>
        {
            new(AppLangResources.Get(AppLangResourceKind.BotChatOpen), row.ActivateCommand)
            {
                Icon = new LucideIcon
                {
                    Kind = LucideIconKind.ArrowUpRight,
                    Size = 14,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                },
            },
        };
        if (detached is not null)
        {
            var isOut = detached.IsDetached(Windows.DetachedWindowKeys.ForItem(row.ItemId));
            entries.Add(new(
                AppLangResources.Get(isOut ? AppLangResourceKind.FocusDetachedWindow : AppLangResourceKind.OpenInNewWindow),
                new CommunityToolkit.Mvvm.Input.RelayCommand(() => detached.OpenProjectItem(row.ItemId)))
            {
                Icon = new LucideIcon
                {
                    Kind = LucideIconKind.ExternalLink,
                    Size = 14,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                },
            });
        }
        if (row.CanRename)
        {
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.Rename), row.BeginRenameCommand, Glyph: ArcIcons.Pencil));
        }
        if (row.CanClose)
        {
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.CloseItem), row.CloseCommand, IsDestructive: true, Glyph: ArcIcons.X));
        }
        MenuFactory.Attach(control, entries);
    }

    private void OnSessionRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: CodexSessionItemViewModel { CanRename: true } row })
        {
            e.Handled = true;
            row.BeginRenameCommand.Execute(null);
        }
    }

    private void OnSessionRenameInputDataContextChanged(object? sender, EventArgs e)
    {
        if (sender is TextBox box)
        {
            InlineRenameHelper.AttachAutoFocusOnVisible(box, dc => (dc as CodexSessionItemViewModel)?.Title);
        }
    }

    private void OnSessionRenameKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is TextBox { DataContext: CodexSessionItemViewModel row } box)
        {
            InlineRenameHelper.HandleKeyDown(box, e, () => row.IsRenaming, row.CommitRename, row.CancelRename);
        }
    }

    private void OnSessionRenameLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: CodexSessionItemViewModel row } box)
        {
            InlineRenameHelper.HandleLostFocus(box, () => row.IsRenaming, row.CommitRename);
        }
    }

    private void OnPluginSectionAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is not ContentControl { Tag: string sectionId } holder || Design.IsDesignMode) return;
        if (holder.Content is PluginSidebarSurfaceHost existing)
        {
            existing.SetSurfaceVisible(true);
            return;
        }
        var workbench = AppHost.Get<PluginWorkbench>();
        var sidebar = AppHost.Get<PluginSidebarService>();
        var projects = AppHost.Get<IPluginProjectContext>();
        var host = new PluginSidebarSurfaceHost("sidebarSection", sectionId, workbench, sidebar, projects);
        holder.Content = host;
        host.SetSurfaceVisible(true);
    }

    private void OnPluginSectionDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is ContentControl { Content: PluginSidebarSurfaceHost host } holder)
        {
            host.SetSurfaceVisible(false);
            host.Dispose();
            holder.Content = null;
        }
    }
}

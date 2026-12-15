using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Composition;
using Octopus.App.Files;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.App.Terminals;
using Octopus.Core.Projects;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using TKCode.Arc;

namespace Octopus.App.Bots.Remote;

public partial class SharedBotWorkspaceView : UserControl
{
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
    private static readonly Type? DockTabType = Type.GetType("TKCode.Arc.DockTab, TKCode.Arc.Dock");
    private static readonly PropertyInfo? DockTabPaneProperty = DockTabType?.GetProperty("Pane");

    private SharedBotsViewModel? _model;
    private DockLayout _layout = null!;
    private MenuSurface? _tabContextMenu;
    private readonly Dictionary<string, DockPane> _panes = new(StringComparer.Ordinal);
    private readonly Dictionary<SharedBotFileDocument, FileTabView> _fileViews = [];
    private readonly Dictionary<string, TerminalTabView> _terminalViews = new(StringComparer.Ordinal);
    private readonly RemoteBotConversationView _conversation = new();
    private (string Host, string Bot)? _owner;
    private bool _syncing;
    private bool _refreshQueued;

    public SharedBotWorkspaceView()
    {
        InitializeComponent();
        ResetLayout();
        DataContextChanged += (_, _) => BindModel();
        AttachedToVisualTree += (_, _) => BindModel();
        DetachedFromVisualTree += (_, _) => UnbindModel();
        AddHandler(PointerPressedEvent, OnTabPointerPressedTunnel, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(ContextRequestedEvent, OnTabContextRequestedTunnel, RoutingStrategies.Tunnel);
    }

    private void OnTabPointerPressedTunnel(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount != 2
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
            || _model is not { CanOperate: true }
            || e.Source is not Visual source
            || FindChatForTab(source) is not { } hit)
        {
            return;
        }
        e.Handled = true;
        hit.Chat.RenameCommand.Execute(null);
    }

    private void OnTabContextRequestedTunnel(object? sender, ContextRequestedEventArgs e)
    {
        if (e.Handled
            || _model is not { CanOperate: true }
            || e.Source is not Visual source
            || FindChatForTab(source) is not { } hit)
        {
            return;
        }
        e.Handled = true;
        _tabContextMenu ??= new MenuSurface { Variant = MenuSurfaceVariant.Context, ClosesOnViewportChange = true };
        _tabContextMenu.Close(returnFocus: false);
        _tabContextMenu.Items.Clear();

        var renameRow = new MenuEntry
        {
            Header = AppLangResources.Get(AppLangResourceKind.Rename),
            Icon = ArcIcons.Pencil,
            Command = hit.Chat.RenameCommand,
        };
        _tabContextMenu.Items.Add(renameRow);

        var closeRow = new MenuEntry
        {
            Header = AppLangResources.Get(AppLangResourceKind.CloseItem),
            Icon = ArcIcons.X,
            IsEnabled = hit.Pane.CanClose && !_layout.IsLocked,
            HasSeparatorBefore = true,
        };
        closeRow.Click += (_, _) => _layout.Close(hit.Pane);
        _tabContextMenu.Items.Add(closeRow);

        if (e.TryGetPosition(hit.Tab, out var point))
        {
            _tabContextMenu.OpenAt(hit.Tab, point, MenuOpenFocus.Surface);
        }
        else
        {
            _tabContextMenu.Open(hit.Tab, MenuOpenFocus.First);
        }
    }

    private (Control Tab, DockPane Pane, SharedBotChatRowViewModel Chat)? FindChatForTab(Visual source)
    {
        if (_model is null) return null;
        for (var v = source; v is not null && !ReferenceEquals(v, this); v = v.GetVisualParent())
        {
            if (v is Avalonia.Controls.Button) return null;
            if (v is Control control
                && (DockTabType is not null ? control.GetType() == DockTabType : control.GetType().Name == "DockTab"))
            {
                if (DockTabPaneProperty?.GetValue(control) is DockPane pane
                    && pane.Id.StartsWith("chat:", StringComparison.Ordinal))
                {
                    var chatId = pane.Id["chat:".Length..];
                    var chat = _model.Chats.FirstOrDefault(c => string.Equals(c.Id, chatId, StringComparison.Ordinal));
                    if (chat is not null)
                    {
                        return (control, pane, chat);
                    }
                }
                return null;
            }
        }
        return null;
    }

    private void BindModel()
    {
        UnbindModel();
        _model = DataContext as SharedBotsViewModel;
        _model?.PropertyChanged += OnModelChanged;
        _model?.Chats.CollectionChanged += OnDocumentsChanged;
        _model?.OpenFiles.CollectionChanged += OnDocumentsChanged;
        _model?.CloseDocumentRequested += CloseActiveDocument;
        _model?.SelectDocumentRequested += SelectDocument;
        _model?.CycleDocumentRequested += CycleDocument;
        _model?.FocusDocumentRequested += FocusDocument;
        _conversation.DataContext = _model?.Conversation;
        RefreshLayout();
    }

    private void UnbindModel()
    {
        _model?.PropertyChanged -= OnModelChanged;
        _model?.Chats.CollectionChanged -= OnDocumentsChanged;
        _model?.OpenFiles.CollectionChanged -= OnDocumentsChanged;
        _model?.CloseDocumentRequested -= CloseActiveDocument;
        _model?.SelectDocumentRequested -= SelectDocument;
        _model?.CycleDocumentRequested -= CycleDocument;
        _model?.FocusDocumentRequested -= FocusDocument;
        _model = null;
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SharedBotsViewModel.SelectedBot) or nameof(SharedBotsViewModel.SelectedChat)
            or nameof(SharedBotsViewModel.SelectedFile) or nameof(SharedBotsViewModel.CanOperate))
        {
            QueueRefresh();
        }
    }

    private void OnDocumentsChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueRefresh();

    private void CloseActiveDocument()
    {
        if (_layout.ActivePane is { } pane) _layout.Close(pane);
    }

    private void SelectDocument(int number)
    {
        if (_layout.ActivePane?.Group?.Panes is { } panes && number >= 1 && number <= panes.Count) _layout.Activate(panes[number - 1]);
    }

    private void CycleDocument(int delta)
    {
        if (_layout.ActivePane is not { Group: { } group } active || group.Panes.Count < 2) return;
        var index = group.Panes.IndexOf(active);
        _layout.Activate(group.Panes[(index + delta + group.Panes.Count) % group.Panes.Count]);
    }

    private void FocusDocument()
    {
        if (_layout.ActivePane is { } pane) _layout.Activate(pane);
    }

    private void QueueRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.UIThread.Post(() => { _refreshQueued = false; RefreshLayout(); });
    }

    private void ResetLayout()
    {
        if (_layout is not null)
        {
            _layout.ActivePaneChanged -= OnActivePaneChanged;
            _layout.PaneClosing -= OnPaneClosing;
            foreach (var pane in _panes.Values) pane.Content = null;
        }
        if (_conversation.Parent is DockPane conversationParent) conversationParent.Content = null;
        DisposeTerminalViews();
        _panes.Clear();
        _layout = new DockLayout
        {
            FloatingMode = DockFloatingMode.Disabled,
            Workspace = new DockWorkspace { Root = new DockDocumentArea() },
        };
        _layout.ActivePaneChanged += OnActivePaneChanged;
        _layout.PaneClosing += OnPaneClosing;
        DockHost.Content = _layout;
    }

    private void RefreshLayout()
    {
        if (_model is not { } model || _syncing) return;
        _syncing = true;
        try
        {
            var owner = model.SelectedBot is { } bot ? ((string Host, string Bot)?)(bot.HostId, bot.Id) : null;
            if (_owner != owner)
            {
                _owner = owner;
                ResetLayout();
            }
            HashSet<string> desired = [with(StringComparer.Ordinal)];
            foreach (var chat in model.Chats.Where(c => owner is not null && (c.Message.IsOpen || ReferenceEquals(c, model.SelectedChat))))
            {
                var key = "chat:" + chat.Id;
                desired.Add(key);
                var isTerminal = chat.Message.Surface == ItemSurfaces.Terminal;
                var pane = GetPane(key, chat.Title, isTerminal ? ArcIcons.Terminal : ArcIcons.Sparkles);
                pane.CanClose = model.CanOperate;
                if (isTerminal && owner is { } currentOwner)
                {
                    pane.Content = GetOrCreateTerminalView(currentOwner.Host, currentOwner.Bot, chat);
                }
            }
            foreach (var file in model.OpenFiles.Where(f => owner is { } current && f.HostId == current.Host && f.BotId == current.Bot))
            {
                var key = "file:" + file.RemotePath;
                desired.Add(key);
                var pane = GetPane(key, file.Title, ArcIcons.FileText);
                if (!ReferenceEquals(pane.DataContext, file))
                {
                    pane.DataContext = file;
                    pane.Bind(DockPane.IsModifiedProperty, CompiledBinding.Create((FileTabViewModel model) => model.HasUnsavedChanges, source: file.Model));
                }
                if (!_fileViews.TryGetValue(file, out var view))
                {
                    view = new FileTabView { DataContext = file.Model };
                    _fileViews[file] = view;
                }
                pane.Content = view;
            }
            foreach (var key in _panes.Keys.Where(k => !desired.Contains(k)).ToList())
            {
                var pane = _panes[key];
                pane.Content = null;
                // Re-enable closing before programmatic removal so transient IsBusy (CanClose = false)
                // cannot make DockLayout.Close silently fail and leave an orphaned tab holding _conversation.
                pane.CanClose = true;
                _layout.Close(pane);
                _panes.Remove(key);
                if (key.StartsWith("chat:", StringComparison.Ordinal))
                {
                    DisposeTerminalView(key["chat:".Length..]);
                }
            }
            foreach (var file in _fileViews.Keys.Where(f => !model.OpenFiles.Contains(f)).ToList()) _fileViews.Remove(file);
            var selectedKey = model.SelectedFile is { } selectedFile ? "file:" + selectedFile.RemotePath
                : model.SelectedChat is { } selectedChat ? "chat:" + selectedChat.Id : null;
            if (selectedKey is not null
                && _panes.TryGetValue(selectedKey, out var selected)
                && !ReferenceEquals(_layout.ActivePane, selected))
            {
                _layout.Activate(selected);
            }
            SetConversationContent();
        }
        finally { _syncing = false; }
        OnActivePaneChanged(this, EventArgs.Empty);
    }

    private DockPane GetPane(string key, string title, Geometry icon)
    {
        if (_panes.TryGetValue(key, out var existing))
        {
            existing.Title = title;
            return existing;
        }
        // One host-owned conversation projection is selected at a time. Keep the original document tabs,
        // while preventing a split from mounting the same projection into two visible panes.
        var pane = new DockPane { Id = key, Title = title, Icon = icon, CanFloat = false, CanMove = false };
        _panes.Add(key, pane);
        _layout.Open(pane);
        return pane;
    }

    private void SetConversationContent()
    {
        var active = _layout.ActivePane;
        var activeChat = active is not null && active.Id.StartsWith("chat:", StringComparison.Ordinal)
            ? _model?.Chats.FirstOrDefault(c => "chat:" + c.Id == active.Id)
            : null;
        var hasTrackedActiveGuiChat = active is not null
            && activeChat is not null
            && activeChat.Message.Surface != ItemSurfaces.Terminal
            && _panes.TryGetValue(active.Id, out var tracked)
            && ReferenceEquals(tracked, active);
        foreach (var pane in _panes.Values.Where(p => p.Id.StartsWith("chat:", StringComparison.Ordinal)))
        {
            var chatId = pane.Id["chat:".Length..];
            if (_terminalViews.ContainsKey(chatId)) continue;
            if (!hasTrackedActiveGuiChat || !ReferenceEquals(pane, active)) pane.Content = null;
        }
        if (_conversation.Parent is DockPane parent && (!hasTrackedActiveGuiChat || !ReferenceEquals(parent, active)))
        {
            parent.Content = null;
        }
        if (hasTrackedActiveGuiChat && active is not null && !ReferenceEquals(active.Content, _conversation))
        {
            active.Content = _conversation;
        }
    }

    private TerminalTabView GetOrCreateTerminalView(string hostId, string botId, SharedBotChatRowViewModel chat)
    {
        if (_terminalViews.TryGetValue(chat.Id, out var existing)) return existing;
        var remote = AppHost.Get<RemoteProjects>();
        var settings = AppHost.Get<ISettingsStore>();
        var launcher = AppHost.Get<Octopus.App.Services.IItemLaunchService>();
        var syntheticProject = new Project
        {
            Id = "bot:" + botId,
            Name = _model?.SelectedBot?.Name ?? "Bot",
            Path = _model?.SelectedBot?.Message.HomePath ?? "",
            RemoteHost = hostId,
        };
        var syntheticItem = new ProjectItem
        {
            Id = chat.Id,
            Kind = ProjectItemKind.Agent,
            AgentId = chat.Message.AgentId,
            Title = chat.Title,
            Surface = Octopus.Core.Agents.AgentSurface.Terminal,
        };
        var view = new TerminalTabView
        {
            DataContext = new TerminalTabViewModel(
                syntheticProject,
                syntheticItem,
                launcher,
                remote.TerminalFactory(hostId, syntheticItem),
                settings,
                remoteRuntime: remote.Runtime,
                teamSync: AppHost.TryGetExisting<TeamSyncService>(),
                remoteHostId: hostId)
            {
                IsMirror = true,
            },
        };
        _terminalViews[chat.Id] = view;
        return view;
    }

    private void DisposeTerminalView(string chatId)
    {
        if (_terminalViews.Remove(chatId, out var view))
        {
            _ = DisposeTerminalViewCoreAsync(view);
        }
    }

    private void DisposeTerminalViews()
    {
        if (_terminalViews.Count == 0) return;
        var views = _terminalViews.Values.ToArray();
        _terminalViews.Clear();
        foreach (var view in views)
        {
            _ = DisposeTerminalViewCoreAsync(view);
        }
    }

    private static async Task DisposeTerminalViewCoreAsync(TerminalTabView view)
    {
        try
        {
            await view.CloseAsync();
        }
        catch (Exception)
        {
            // Closing a disconnected remote terminal view must still release its DataContext and visual tree.
        }
        finally
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                ReleaseTerminalDataContext(view);
            }
            else
            {
                await Dispatcher.UIThread.InvokeAsync(() => ReleaseTerminalDataContext(view));
            }
        }
    }

    private static void ReleaseTerminalDataContext(TerminalTabView view)
    {
        var dataContext = view.DataContext;
        view.DataContext = null;
        (dataContext as IDisposable)?.Dispose();
    }

    private void OnActivePaneChanged(object? sender, EventArgs e)
    {
        if (_syncing || _model is not { } model || _layout.ActivePane is not { } active) return;
        _syncing = true;
        try
        {
            if (active.Id.StartsWith("file:", StringComparison.Ordinal))
            {
                model.SelectedFile = model.OpenFiles.FirstOrDefault(f => _owner is { } owner && f.HostId == owner.Host && f.BotId == owner.Bot && "file:" + f.RemotePath == active.Id);
            }
            else if (model.Chats.FirstOrDefault(c => "chat:" + c.Id == active.Id) is { } chat)
            {
                model.SelectedFile = null;
                if (!ReferenceEquals(model.SelectedChat, chat)) model.SelectedChat = chat;
            }
            SetConversationContent();
        }
        finally { _syncing = false; }
    }

    private async void OnPaneClosing(object? sender, DockPaneClosingEventArgs e)
    {
        if (_syncing || _model is not { } model || e.Pane is not { } pane) return;
        e.Cancel = true;
        if (pane.Id.StartsWith("file:", StringComparison.Ordinal))
        {
            var file = model.OpenFiles.FirstOrDefault(f => _owner is { } owner && f.HostId == owner.Host && f.BotId == owner.Bot && "file:" + f.RemotePath == pane.Id);
            if (file is not null) await model.ClosePanelFileAsync(file);
        }
        else if (model.Chats.FirstOrDefault(c => "chat:" + c.Id == pane.Id) is { } chat)
        {
            await chat.CloseChatCommand.ExecuteAsync(null);
        }
        QueueRefresh();
    }
}

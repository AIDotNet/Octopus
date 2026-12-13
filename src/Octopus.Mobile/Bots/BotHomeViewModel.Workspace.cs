using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Workspace;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.Mobile.Bots;

/// <summary>
/// 5-Tab Liquid Glass Bot Workspace state for <see cref="BotHomeViewModel"/>:
/// Tab 0 Chat · Tab 1 Sessions · Tab 2 Capabilities (Connectors &amp; Skills) ·
/// Tab 3 Tasks (WorkItems, Automations &amp; Conversational Templates) ·
/// Tab 4 Space (Files | Media + System Files drill-down).
/// </summary>
public sealed partial class BotHomeViewModel
{
    public const int WorkspaceTabChat = 0;
    public const int WorkspaceTabSessions = 1;
    public const int WorkspaceTabCapabilities = 2;
    public const int WorkspaceTabTasks = 3;
    public const int WorkspaceTabSpace = 4;

    private static readonly HashSet<string> ManagedSystemFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "AGENTS.md", "CLAUDE.md", "SOUL.md", "MEMORY.md", "bot.json", ".mcp.json",
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".m4a", ".ogg", ".flac", ".aac", ".opus",
    };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".svg", ".heic",
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".webm", ".mkv", ".avi", ".m4v",
    };

    private static readonly IBrush FolderTintBrush = SolidColorBrush.Parse("#3B9EFF");
    private static readonly IBrush AudioTintBrush = SolidColorBrush.Parse("#F43F5E");
    private static readonly IBrush ImageTintBrush = SolidColorBrush.Parse("#38BDF8");
    private static readonly IBrush VideoTintBrush = SolidColorBrush.Parse("#A855F7");
    private static readonly IBrush DocTintBrush = SolidColorBrush.Parse("#94A3B8");

    private readonly Stack<string> _systemFolderStack = new();
    private string? _loadedSpaceBotId;
    private string? _loadedSkillsBotId;
    private bool _spaceLoading;
    private bool _skillsLoading;
    private bool _systemFilesLoading;

    /// <summary>Raised when a Task Template or Skill action wants to prefill &amp; focus the embedded chat composer.</summary>
    public event Action<string>? PrefillChatPromptRequested;

    public IReadOnlyList<string> CapabilitiesSubTabLabels { get; } =
    [
        MobileLangResources.Get(MobileLangResourceKind.BotWorkspaceCapabilitiesConnectors),
        MobileLangResources.Get(MobileLangResourceKind.BotWorkspaceCapabilitiesSkills),
    ];

    public IReadOnlyList<string> SpaceSubTabLabels { get; } =
    [
        MobileLangResources.Get(MobileLangResourceKind.BotSpaceSegmentFiles),
        MobileLangResources.Get(MobileLangResourceKind.BotSpaceSegmentMedia),
    ];

    public ObservableCollection<BotTaskTemplateItemViewModel> TaskTemplates { get; } = [];
    public ObservableCollection<BotSkillItemViewModel> SkillItems { get; } = [];
    public ObservableCollection<BotSpaceItemViewModel> SpaceDocumentItems { get; } = [];
    public ObservableCollection<BotSpaceItemViewModel> SpaceMediaItems { get; } = [];
    public ObservableCollection<BotSpaceItemViewModel> SystemFileItems { get; } = [];
    public ObservableCollection<BotSessionSwitcherRowViewModel> SessionSwitcherItems { get; } = [];

    [ObservableProperty] public partial bool IsSessionSwitcherOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsChatWorkspaceTab),
        nameof(IsSessionsWorkspaceTab),
        nameof(IsCapabilitiesWorkspaceTab),
        nameof(IsTasksWorkspaceTab),
        nameof(IsSpaceWorkspaceTab),
        nameof(ShowSystemFilesTopBar),
        nameof(ShowStandardFloatingTopBar),
        nameof(ShowChatQuickActions),
        nameof(ShowSessionsPlusAction),
        nameof(ShowCapabilitiesPlusAction),
        nameof(ShowTasksMoreAction),
        nameof(ShowSpaceMoreAction))]
    public partial int SelectedWorkspaceTab { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnectorsSubTab), nameof(IsSkillsSubTab))]
    public partial int CapabilitiesSubTab { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSpaceFilesSubTab), nameof(IsSpaceMediaSubTab))]
    public partial int SpaceSubTab { get; set; }

    [ObservableProperty] public partial bool IsSpaceOverflowOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSystemFilesTopBar), nameof(ShowStandardFloatingTopBar))]
    public partial bool IsSystemFilesOpen { get; set; }

    [ObservableProperty] public partial string SystemFilesTitle { get; private set; } = MobileLangResources.Get(MobileLangResourceKind.BotSpaceSystemFiles);
    [ObservableProperty] public partial string SystemFilesCurrentPath { get; private set; } = "";
    [ObservableProperty] public partial bool SystemFilesSortDescending { get; set; }
    [ObservableProperty] public partial bool IsSpaceBusy { get; private set; }
    [ObservableProperty] public partial bool IsSkillsBusy { get; private set; }
    [ObservableProperty] public partial bool IsSystemFilesBusy { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowBottomWorkspaceDock))]
    public partial bool IsKeyboardVisible { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsViewingSubChat), nameof(ActiveChatTitle))]
    public partial RemoteBotChat? ActiveChat { get; private set; }

    public bool IsChatWorkspaceTab => SelectedWorkspaceTab == WorkspaceTabChat;
    public bool IsSessionsWorkspaceTab => SelectedWorkspaceTab == WorkspaceTabSessions;
    public bool IsCapabilitiesWorkspaceTab => SelectedWorkspaceTab == WorkspaceTabCapabilities;
    public bool IsTasksWorkspaceTab => SelectedWorkspaceTab == WorkspaceTabTasks;
    public bool IsSpaceWorkspaceTab => SelectedWorkspaceTab == WorkspaceTabSpace;

    public bool IsConnectorsSubTab => CapabilitiesSubTab == 0;
    public bool IsSkillsSubTab => CapabilitiesSubTab == 1;
    public bool IsSpaceFilesSubTab => SpaceSubTab == 0;
    public bool IsSpaceMediaSubTab => SpaceSubTab == 1;

    public bool ShowSystemFilesTopBar => IsSpaceWorkspaceTab && IsSystemFilesOpen;
    public bool ShowStandardFloatingTopBar => !ShowSystemFilesTopBar;
    public bool ShowChatQuickActions => IsChatWorkspaceTab && HasActiveBot;
    public bool ShowSessionsPlusAction => IsSessionsWorkspaceTab && HasActiveBot;
    public bool ShowCapabilitiesPlusAction => IsCapabilitiesWorkspaceTab && HasActiveBot;
    public bool ShowTasksMoreAction => IsTasksWorkspaceTab && HasActiveBot;
    public bool ShowSpaceMoreAction => IsSpaceWorkspaceTab && HasActiveBot && !IsSystemFilesOpen;

    public bool ShowBottomWorkspaceDock => HasActiveBot && !IsKeyboardVisible;

    public bool IsViewingSubChat => ActiveChat is { IsHome: false };
    public string ActiveChatTitle => ActiveChat?.Title ?? ActiveBotName;

    public bool HasSkillItems => SkillItems.Count > 0;
    public bool HasNoSkillItems => !IsSkillsBusy && SkillItems.Count == 0;
    public bool HasSpaceDocuments => SpaceDocumentItems.Count > 0;
    public bool HasNoSpaceDocuments => !IsSpaceBusy && SpaceDocumentItems.Count == 0;
    public bool HasSpaceMedia => SpaceMediaItems.Count > 0;
    public bool HasNoSpaceMedia => !IsSpaceBusy && SpaceMediaItems.Count == 0;
    public bool HasSystemFileItems => SystemFileItems.Count > 0;
    public bool HasNoSystemFileItems => !IsSystemFilesBusy && SystemFileItems.Count == 0;

    public bool HasActiveBotPendingTasks => (ActiveBot?.Items.Any(i => i.IsNeedsYou) ?? false);
    public bool HasActiveBotWaitingChat => (ActiveBot?.Chats.Any(c => c.IsOpen && c.Activity == SessionActivity.Waiting) ?? false);
    public int ActiveBotPendingTasksCount => ActiveBot?.Items.Count(i => i.IsNeedsYou) ?? 0;

    /// <summary>Apple Liquid Glass dot badge for the Sessions tab when any chat awaits input (null hides, "" draws a dot).</summary>
    public string? SessionsDockBadge => HasActiveBotWaitingChat ? "" : null;

    /// <summary>Apple Liquid Glass count pill badge for the Tasks tab when WorkItems need user decision.</summary>
    public string? TasksDockBadge => ActiveBotPendingTasksCount switch
    {
        <= 0 => null,
        > 9 => "9+",
        var count => count.ToString(),
    };

    // ---- Tab selection & workspace commands ----

    [RelayCommand] private void SelectWorkspaceChatTab() => SelectedWorkspaceTab = WorkspaceTabChat;
    [RelayCommand] private void SelectWorkspaceSessionsTab() => SelectedWorkspaceTab = WorkspaceTabSessions;
    [RelayCommand] private void SelectWorkspaceCapabilitiesTab() => SelectedWorkspaceTab = WorkspaceTabCapabilities;
    [RelayCommand] private void SelectWorkspaceTasksTab() => SelectedWorkspaceTab = WorkspaceTabTasks;
    [RelayCommand] private void SelectWorkspaceSpaceTab() => SelectedWorkspaceTab = WorkspaceTabSpace;

    [RelayCommand]
    private void OpenSessionSwitcher()
    {
        IsSpaceOverflowOpen = false;
        RebuildSessionSwitcherItems();
        IsSessionSwitcherOpen = true;
    }

    [RelayCommand]
    private void OpenNewSubChat()
    {
        IsSpaceOverflowOpen = false;
        IsSessionSwitcherOpen = false;
        ActiveBotDetail?.OpenNewChatCommand.Execute(null);
    }

    private void RebuildSessionSwitcherItems()
    {
        SessionSwitcherItems.Clear();
        if (ActiveBot is null) return;
        var activeId = ActiveChat?.Id ?? ActiveBot.HomeChatId;
        var ordered = ActiveBot.Chats
            .OrderByDescending(c => c.IsHome)
            .ThenByDescending(c => c.IsOpen)
            .ThenByDescending(c => c.LastActivityAt)
            .ToList();
        foreach (var chat in ordered)
        {
            var isCurrent = !string.IsNullOrEmpty(activeId)
                && string.Equals(chat.Id, activeId, StringComparison.Ordinal);
            SessionSwitcherItems.Add(new BotSessionSwitcherRowViewModel(chat, isCurrent, SelectChatFromSwitcher));
        }
    }

    private void SelectChatFromSwitcher(RemoteBotChat chat)
    {
        IsSessionSwitcherOpen = false;
        OpenBotChatInline(chat);
    }

    [RelayCommand]
    private void OpenQuickShareCard()
    {
        IsSpaceOverflowOpen = false;
        ActiveBotDetail?.OpenShareCardCommand.Execute(null);
    }

    [RelayCommand]
    private void OpenAddCapabilityConnector()
    {
        IsSpaceOverflowOpen = false;
        CapabilitiesSubTab = 0;
        ActiveBotDetail?.OpenAddConnectorCommand.Execute(null);
    }

    [RelayCommand]
    private void OpenTasksAutomationsSettings()
    {
        IsSpaceOverflowOpen = false;
        if (ActiveBot is not null)
        {
            _navigator.ShowBot(ActiveBot, BotDetailTab.Home);
        }
    }

    [RelayCommand]
    private void ToggleSpaceOverflow() => IsSpaceOverflowOpen = !IsSpaceOverflowOpen;

    [RelayCommand]
    private void CloseSpaceOverflow() => IsSpaceOverflowOpen = false;

    [RelayCommand]
    private void OpenSystemFiles()
    {
        IsSpaceOverflowOpen = false;
        if (ActiveBot is null) return;
        _systemFolderStack.Clear();
        IsSystemFilesOpen = true;
        SystemFilesTitle = MobileLangResources.Get(MobileLangResourceKind.BotSpaceSystemFiles);
        _ = LoadSystemFolderAsync(ActiveBot, ActiveBot.HomePath);
    }

    [RelayCommand]
    private void NavigateSystemFilesBack()
    {
        if (!IsSystemFilesOpen) return;
        if (ActiveBot is null || _systemFolderStack.Count == 0)
        {
            IsSystemFilesOpen = false;
            SystemFilesTitle = MobileLangResources.Get(MobileLangResourceKind.BotSpaceSystemFiles);
            return;
        }
        var parent = _systemFolderStack.Pop();
        SystemFilesTitle = _systemFolderStack.Count == 0
            ? MobileLangResources.Get(MobileLangResourceKind.BotSpaceSystemFiles)
            : ExtractFolderName(parent);
        _ = LoadSystemFolderAsync(ActiveBot, parent);
    }

    [RelayCommand]
    private void ToggleSystemFilesSort()
    {
        SystemFilesSortDescending = !SystemFilesSortDescending;
        ResortSystemFileItems();
    }

    [RelayCommand]
    private void OpenFullFilesManager()
    {
        IsSpaceOverflowOpen = false;
        if (ActiveBot is null) return;
        var target = IsSystemFilesOpen && !string.IsNullOrWhiteSpace(SystemFilesCurrentPath)
            ? SystemFilesCurrentPath
            : ActiveBot.HomePath;
        _navigator.ShowFiles(ActiveBot.BackingProject, target);
    }

    [RelayCommand]
    private void ReturnToHomeChat()
    {
        if (ActiveBot is null) return;
        var home = ActiveBot.Chats.FirstOrDefault(c => c.IsHome)
            ?? ActiveBot.Chats.FirstOrDefault(c => string.Equals(c.Id, ActiveBot.HomeChatId, StringComparison.Ordinal));
        if (home is not null)
        {
            OpenBotChatInline(home);
        }
    }

    [RelayCommand]
    private void TeachNewSkillInChat()
    {
        JumpToChatWithPrompt(MobileLangResources.Get(MobileLangResourceKind.BotWorkspaceTeachSkillPrompt));
    }

    [RelayCommand]
    private void BrowseSkillsFolder()
    {
        if (ActiveBot is null) return;
        var path = CombineBotSubPath(ActiveBot.HomePath, "skills");
        _navigator.ShowFiles(ActiveBot.BackingProject, path);
    }

    [RelayCommand]
    private void RefreshWorkspaceSpace()
    {
        if (ActiveBot is null) return;
        _loadedSpaceBotId = null;
        if (IsSystemFilesOpen)
        {
            _ = LoadSystemFolderAsync(ActiveBot, string.IsNullOrWhiteSpace(SystemFilesCurrentPath) ? ActiveBot.HomePath : SystemFilesCurrentPath);
        }
        else
        {
            _ = LoadSpaceFilesAsync(ActiveBot);
        }
    }

    internal void OpenBotChatInline(RemoteBotChat chat)
    {
        if (_disposed || ActiveBot is null || !ReferenceEquals(chat.Bot, ActiveBot)) return;
        ActiveChat = chat;
        var session = chat.ToRemoteSession();
        if (!ReferenceEquals(ActiveHomeSession, session))
        {
            ActiveHomeSession = session;
        }
        SelectedWorkspaceTab = WorkspaceTabChat;
    }

    internal void JumpToChatWithPrompt(string prompt)
    {
        IsSpaceOverflowOpen = false;
        SelectedWorkspaceTab = WorkspaceTabChat;
        PrefillChatPromptRequested?.Invoke(prompt);
    }

    partial void OnSelectedWorkspaceTabChanged(int value)
    {
        IsSpaceOverflowOpen = false;
        if (value != WorkspaceTabSpace && IsSystemFilesOpen)
        {
            IsSystemFilesOpen = false;
            _systemFolderStack.Clear();
        }
        if (ActiveBot is not { } bot) return;
        if (value == WorkspaceTabCapabilities && CapabilitiesSubTab == 1 && !string.Equals(_loadedSkillsBotId, bot.Id, StringComparison.Ordinal))
        {
            _ = LoadSkillsAsync(bot);
        }
        else if (value == WorkspaceTabSpace && !string.Equals(_loadedSpaceBotId, bot.Id, StringComparison.Ordinal))
        {
            _ = LoadSpaceFilesAsync(bot);
        }
    }

    partial void OnCapabilitiesSubTabChanged(int value)
    {
        if (value == 1 && ActiveBot is { } bot && !string.Equals(_loadedSkillsBotId, bot.Id, StringComparison.Ordinal))
        {
            _ = LoadSkillsAsync(bot);
        }
    }

    partial void OnSpaceSubTabChanged(int value)
    {
        IsSpaceOverflowOpen = false;
        if (ActiveBot is { } bot && !string.Equals(_loadedSpaceBotId, bot.Id, StringComparison.Ordinal))
        {
            _ = LoadSpaceFilesAsync(bot);
        }
    }

    private void OnActiveBotWorkspaceChanged(RemoteBot? bot)
    {
        EnsureTaskTemplatesInitialized();
        IsSpaceOverflowOpen = false;
        IsSystemFilesOpen = false;
        _systemFolderStack.Clear();
        _loadedSpaceBotId = null;
        _loadedSkillsBotId = null;
        ActiveChat = bot?.Chats.FirstOrDefault(c => c.IsHome) ?? bot?.Chats.FirstOrDefault();
        SpaceDocumentItems.Clear();
        SpaceMediaItems.Clear();
        SystemFileItems.Clear();
        SkillItems.Clear();
        NotifyWorkspaceListCounts();
        OnPropertyChanged(nameof(ShowBottomWorkspaceDock));
        OnPropertyChanged(nameof(ShowChatQuickActions));
        OnPropertyChanged(nameof(ShowSessionsPlusAction));
        OnPropertyChanged(nameof(ShowCapabilitiesPlusAction));
        OnPropertyChanged(nameof(ShowTasksMoreAction));
        OnPropertyChanged(nameof(ShowSpaceMoreAction));
        OnPropertyChanged(nameof(HasActiveBotPendingTasks));
        OnPropertyChanged(nameof(HasActiveBotWaitingChat));
        OnPropertyChanged(nameof(ActiveBotPendingTasksCount));
        OnPropertyChanged(nameof(SessionsDockBadge));
        OnPropertyChanged(nameof(TasksDockBadge));

        if (bot is not null)
        {
            if (SelectedWorkspaceTab == WorkspaceTabSpace) _ = LoadSpaceFilesAsync(bot);
            if (SelectedWorkspaceTab == WorkspaceTabCapabilities && CapabilitiesSubTab == 1) _ = LoadSkillsAsync(bot);
        }
    }

    private void EnsureTaskTemplatesInitialized()
    {
        if (TaskTemplates.Count > 0) return;
        TaskTemplates.Add(new BotTaskTemplateItemViewModel(
            LucideIconKind.Sparkles,
            MobileLangResources.Get(MobileLangResourceKind.BotTasksTemplateBriefTitle),
            MobileLangResources.Get(MobileLangResourceKind.BotTasksTemplateBriefPrompt),
            JumpToChatWithPrompt));
        TaskTemplates.Add(new BotTaskTemplateItemViewModel(
            LucideIconKind.Code,
            MobileLangResources.Get(MobileLangResourceKind.BotTasksTemplateRepoTitle),
            MobileLangResources.Get(MobileLangResourceKind.BotTasksTemplateRepoPrompt),
            JumpToChatWithPrompt));
        TaskTemplates.Add(new BotTaskTemplateItemViewModel(
            LucideIconKind.Clock,
            MobileLangResources.Get(MobileLangResourceKind.BotTasksTemplateReminderTitle),
            MobileLangResources.Get(MobileLangResourceKind.BotTasksTemplateReminderPrompt),
            JumpToChatWithPrompt));
        TaskTemplates.Add(new BotTaskTemplateItemViewModel(
            LucideIconKind.FileText,
            MobileLangResources.Get(MobileLangResourceKind.BotTasksTemplateResearchTitle),
            MobileLangResources.Get(MobileLangResourceKind.BotTasksTemplateResearchPrompt),
            JumpToChatWithPrompt));
        TaskTemplates.Add(new BotTaskTemplateItemViewModel(
            LucideIconKind.Brain,
            MobileLangResources.Get(MobileLangResourceKind.BotTasksTemplateMemoryTitle),
            MobileLangResources.Get(MobileLangResourceKind.BotTasksTemplateMemoryPrompt),
            JumpToChatWithPrompt));
        TaskTemplates.Add(new BotTaskTemplateItemViewModel(
            LucideIconKind.CircleDot,
            MobileLangResources.Get(MobileLangResourceKind.BotTasksTemplateCustomTitle),
            MobileLangResources.Get(MobileLangResourceKind.BotTasksTemplateCustomPrompt),
            JumpToChatWithPrompt));
    }

    private async Task LoadSkillsAsync(RemoteBot bot)
    {
        if (_skillsLoading || !bot.Host.IsOnline || !_workspace.SupportsFiles(bot.Host)) return;
        _skillsLoading = true;
        IsSkillsBusy = true;
        NotifyWorkspaceListCounts();
        try
        {
            var skillsRoot = CombineBotSubPath(bot.HomePath, "skills");
            var entries = await TryListFilesAsync(bot, skillsRoot);
            if (_disposed || !ReferenceEquals(ActiveBot, bot)) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_disposed || !ReferenceEquals(ActiveBot, bot)) return;
                SkillItems.Clear();
                foreach (var entry in entries.Where(e => !e.IsHidden))
                {
                    var subtitle = entry.IsDirectory
                        ? MobileLangResources.Get(MobileLangResourceKind.FilesTypeFolder)
                        : MobileLangResources.Get(MobileLangResourceKind.FilesTypeMarkdown);
                    SkillItems.Add(new BotSkillItemViewModel(
                        entry.Name,
                        entry.Path,
                        entry.IsDirectory,
                        subtitle,
                        OpenSkillItem));
                }
                _loadedSkillsBotId = bot.Id;
                NotifyWorkspaceListCounts();
            });
        }
        finally
        {
            _skillsLoading = false;
            IsSkillsBusy = false;
            NotifyWorkspaceListCounts();
        }
    }

    private async Task LoadSpaceFilesAsync(RemoteBot bot)
    {
        if (_spaceLoading || !bot.Host.IsOnline || !_workspace.SupportsFiles(bot.Host)) return;
        _spaceLoading = true;
        IsSpaceBusy = true;
        NotifyWorkspaceListCounts();
        try
        {
            var collected = new List<RemoteFileEntry>();
            var rootEntries = await TryListFilesAsync(bot, bot.HomePath);
            collected.AddRange(rootEntries.Where(e => !e.IsDirectory && !e.IsHidden && !ManagedSystemFileNames.Contains(e.Name)));

            // Scan common deliverable/media folders (docs, assets, workspace, outputs, media) one level deep.
            foreach (var dir in rootEntries.Where(e => e.IsDirectory && !e.IsHidden
                && e.Name is "docs" or "assets" or "workspace" or "outputs" or "media" or "files"))
            {
                var children = await TryListFilesAsync(bot, dir.Path);
                collected.AddRange(children.Where(c => !c.IsDirectory && !c.IsHidden));
            }

            if (_disposed || !ReferenceEquals(ActiveBot, bot)) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_disposed || !ReferenceEquals(ActiveBot, bot)) return;
                SpaceDocumentItems.Clear();
                SpaceMediaItems.Clear();

                foreach (var file in collected.DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                {
                    var vm = BuildSpaceItem(file, OpenSpaceItem);
                    if (vm.IsAudio || vm.IsImage || vm.IsVideo)
                    {
                        SpaceMediaItems.Add(vm);
                    }
                    else
                    {
                        SpaceDocumentItems.Add(vm);
                    }
                }
                _loadedSpaceBotId = bot.Id;
                NotifyWorkspaceListCounts();
            });
        }
        finally
        {
            _spaceLoading = false;
            IsSpaceBusy = false;
            NotifyWorkspaceListCounts();
        }
    }

    private async Task LoadSystemFolderAsync(RemoteBot bot, string folderPath)
    {
        if (_systemFilesLoading || !bot.Host.IsOnline || !_workspace.SupportsFiles(bot.Host)) return;
        _systemFilesLoading = true;
        IsSystemFilesBusy = true;
        SystemFilesCurrentPath = folderPath;
        NotifyWorkspaceListCounts();
        try
        {
            var entries = await TryListFilesAsync(bot, folderPath);
            if (_disposed || !ReferenceEquals(ActiveBot, bot)) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_disposed || !ReferenceEquals(ActiveBot, bot)) return;
                SystemFileItems.Clear();
                var ordered = OrderSystemEntries(entries, SystemFilesSortDescending);
                foreach (var entry in ordered)
                {
                    SystemFileItems.Add(BuildSpaceItem(entry, OpenSystemFileItem));
                }
                NotifyWorkspaceListCounts();
            });
        }
        finally
        {
            _systemFilesLoading = false;
            IsSystemFilesBusy = false;
            NotifyWorkspaceListCounts();
        }
    }

    private void ResortSystemFileItems()
    {
        var items = SystemFileItems.ToList();
        var sorted = SystemFilesSortDescending
            ? items.OrderByDescending(i => i.IsDirectory).ThenByDescending(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList()
            : items.OrderByDescending(i => i.IsDirectory).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        SystemFileItems.Clear();
        foreach (var item in sorted) SystemFileItems.Add(item);
    }

    private static IEnumerable<RemoteFileEntry> OrderSystemEntries(IReadOnlyList<RemoteFileEntry> entries, bool desc) =>
        desc
            ? entries.OrderByDescending(e => e.IsDirectory).ThenByDescending(e => e.Name, StringComparer.OrdinalIgnoreCase)
            : entries.OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase);

    private async Task<IReadOnlyList<RemoteFileEntry>> TryListFilesAsync(RemoteBot bot, string folderPath)
    {
        try
        {
            return await _workspace.ListFilesAsync(bot.BackingProject, folderPath, _lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            return [];
        }
    }

    private void OpenSkillItem(BotSkillItemViewModel item)
    {
        if (ActiveBot is null) return;
        if (item.IsDirectory)
        {
            _navigator.ShowFiles(ActiveBot.BackingProject, item.FullPath);
        }
        else
        {
            _navigator.ShowFile(ActiveBot.BackingProject, item.FullPath, ActiveBot.Name);
        }
    }

    private void OpenSpaceItem(BotSpaceItemViewModel item)
    {
        if (ActiveBot is null) return;
        if (item.IsDirectory)
        {
            _navigator.ShowFiles(ActiveBot.BackingProject, item.FullPath);
        }
        else
        {
            _navigator.ShowFile(ActiveBot.BackingProject, item.FullPath, ActiveBot.Name);
        }
    }

    private void OpenSystemFileItem(BotSpaceItemViewModel item)
    {
        if (ActiveBot is null) return;
        if (item.IsDirectory)
        {
            _systemFolderStack.Push(SystemFilesCurrentPath);
            SystemFilesTitle = item.Name;
            _ = LoadSystemFolderAsync(ActiveBot, item.FullPath);
        }
        else
        {
            _navigator.ShowFile(ActiveBot.BackingProject, item.FullPath, SystemFilesTitle);
        }
    }

    private static BotSpaceItemViewModel BuildSpaceItem(RemoteFileEntry entry, Action<BotSpaceItemViewModel> open)
    {
        if (entry.IsDirectory)
        {
            return new BotSpaceItemViewModel(
                entry.Name,
                entry.Path,
                isDirectory: true,
                typeLabel: MobileLangResources.Get(MobileLangResourceKind.FilesTypeFolder),
                iconKind: LucideIconKind.Folder,
                iconTint: FolderTintBrush,
                open: open);
        }

        var ext = Path.GetExtension(entry.Name);
        if (AudioExtensions.Contains(ext))
        {
            return new BotSpaceItemViewModel(
                entry.Name,
                entry.Path,
                isDirectory: false,
                typeLabel: MobileLangResources.Get(MobileLangResourceKind.BotSpaceTypeAudio),
                iconKind: LucideIconKind.AudioLines,
                iconTint: AudioTintBrush,
                open: open,
                isAudio: true);
        }
        if (ImageExtensions.Contains(ext))
        {
            return new BotSpaceItemViewModel(
                entry.Name,
                entry.Path,
                isDirectory: false,
                typeLabel: MobileLangResources.Get(MobileLangResourceKind.FilesTypeImage),
                iconKind: LucideIconKind.Image,
                iconTint: ImageTintBrush,
                open: open,
                isImage: true);
        }
        if (Common.MobileFileLinks.IsVideoExtension(entry.Name) || VideoExtensions.Contains(ext))
        {
            return new BotSpaceItemViewModel(
                entry.Name,
                entry.Path,
                isDirectory: false,
                typeLabel: MobileLangResources.Get(MobileLangResourceKind.BotSpaceTypeVideo),
                iconKind: LucideIconKind.Film,
                iconTint: VideoTintBrush,
                open: open,
                isVideo: true);
        }

        var typeLabel = ext.ToLowerInvariant() switch
        {
            ".md" or ".mdx" => MobileLangResources.Get(MobileLangResourceKind.FilesTypeMarkdown),
            ".json" or ".yaml" or ".yml" or ".toml" => MobileLangResources.Get(MobileLangResourceKind.FilesTypeConfig),
            ".cs" or ".ts" or ".tsx" or ".js" or ".py" or ".go" or ".rs" or ".sh" => MobileLangResources.Get(MobileLangResourceKind.FilesTypeCode),
            _ => MobileLangResources.Get(MobileLangResourceKind.FilesTypeText),
        };
        return new BotSpaceItemViewModel(
            entry.Name,
            entry.Path,
            isDirectory: false,
            typeLabel: typeLabel,
            iconKind: LucideIconKind.FileText,
            iconTint: DocTintBrush,
            open: open);
    }

    private void NotifyWorkspaceListCounts()
    {
        OnPropertyChanged(nameof(HasSkillItems));
        OnPropertyChanged(nameof(HasNoSkillItems));
        OnPropertyChanged(nameof(HasSpaceDocuments));
        OnPropertyChanged(nameof(HasNoSpaceDocuments));
        OnPropertyChanged(nameof(HasSpaceMedia));
        OnPropertyChanged(nameof(HasNoSpaceMedia));
        OnPropertyChanged(nameof(HasSystemFileItems));
        OnPropertyChanged(nameof(HasNoSystemFileItems));
    }

    private static string CombineBotSubPath(string homePath, string sub) =>
        string.IsNullOrEmpty(homePath) ? sub : homePath.TrimEnd('/', '\\') + "/" + sub;

    private static string ExtractFolderName(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        var idx = trimmed.LastIndexOfAny(['/', '\\']);
        return idx >= 0 ? trimmed[(idx + 1)..] : trimmed;
    }
}

/// <summary>One selectable chat row inside <c>BotSessionSwitcherSheet</c> on <see cref="BotHomePage"/>.</summary>
public sealed partial class BotSessionSwitcherRowViewModel : ObservableObject
{
    private readonly Action<RemoteBotChat> _select;

    public BotSessionSwitcherRowViewModel(RemoteBotChat chat, bool isCurrent, Action<RemoteBotChat> select)
    {
        Chat = chat;
        IsCurrent = isCurrent;
        _select = select;
        Title = chat.Title;
        Subtitle = chat.Subtitle?.Trim() ?? "";
        HasSubtitle = Subtitle.Length > 0;
        IsHome = chat.IsHome;
        TimeText = chat.LastActivityAt != default ? BotUiHelpers.FormatRelativeTime(chat.LastActivityAt) : "";
        HasTime = TimeText.Length > 0;
    }

    public RemoteBotChat Chat { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public bool HasSubtitle { get; }
    public bool IsHome { get; }
    public bool IsCurrent { get; }
    public string TimeText { get; }
    public bool HasTime { get; }

    [RelayCommand]
    private void Select() => _select(Chat);
}

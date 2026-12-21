using System.Text;
using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;
using MobileSwitch = AwA.Arc.Mobile.Switch;
using MobileTextArea = AwA.Arc.Mobile.TextArea;

namespace Octopus.Mobile.Bots;

/// <summary>
/// Interactive Bot Space page with <see cref="Segmented"/> navigation across Space (editable SOUL.md / MEMORY.md + Work Items),
/// Chats (Create Chat / Open Chat), Channels (enable/disable toggles), and Settings (Pause/Resume + Calendar).
/// </summary>
public sealed class BotDetailPage : Component
{
    private string _activeTab = "home";
    private string _selectedDoc = "SOUL.md";
    private string _docDraft = string.Empty;
    private byte[] _docExpectedBytes = [];
    private bool _savingDoc;
    private string? _docStatus;
    private string? _errorText;
    private string _newChatTitle = string.Empty;
    private bool _creatingChat;
    private IReadOnlyList<RemoteHostProviderSummary> _providers = [];
    private IReadOnlyList<AgentChoiceMessage> _availableModels = [];
    private bool _loadingConfig;
    private bool _savingConfig;
    private string _modelDraft = string.Empty;
    private string? _configStatus;

    public required RemoteBot Bot { get; set; }
    public BotDetailTab InitialTab { get; set; } = BotDetailTab.Home;
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    public string ActiveTab => _activeTab;
    public string SelectedDocument => _selectedDoc;
    public string DocumentDraft
    {
        get => _docDraft;
        set
        {
            _docDraft = value ?? string.Empty;
            if (IsMounted) Invalidate();
        }
    }

    public string? DocumentStatus => _docStatus;
    public string? ErrorText => _errorText;

    protected override void OnMount()
    {
        _activeTab = InitialTab switch
        {
            BotDetailTab.Channels => "channels",
            BotDetailTab.Settings => "settings",
            BotDetailTab.Sessions => "sessions",
            _ => "home",
        };
        _docDraft = Bot.SoulMarkdown;
        _docExpectedBytes = Encoding.UTF8.GetBytes(_docDraft);
        _modelDraft = Bot.Model ?? string.Empty;
        Workspace?.Changed += OnChanged;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
        _ = LoadDocumentAsync(_selectedDoc);
        if (_activeTab == "settings")
        {
            _ = LoadBotConfigOptionsAsync();
        }
    }

    protected override void OnUnmount()
    {
        Workspace?.Changed -= OnChanged;
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
    }

    private void OnChanged() => MobileUiDispatcher.Post(() => { if (IsMounted) Invalidate(); });
    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    public void SelectTab(string tab)
    {
        _activeTab = tab is "sessions" or "channels" or "settings" ? tab : "home";
        if (_activeTab == "settings" && !_loadingConfig && _providers.Count == 0 && _availableModels.Count == 0)
        {
            _ = LoadBotConfigOptionsAsync();
        }

        if (IsMounted) Invalidate();
    }

    public async Task LoadBotConfigOptionsAsync(CancellationToken cancellationToken = default)
    {
        if (_loadingConfig) return;
        var workspace = Workspace ?? MobileHost.Workspace;
        _loadingConfig = true;
        if (IsMounted) Invalidate();

        IReadOnlyList<RemoteHostProviderSummary> providers = [];
        IReadOnlyList<AgentChoiceMessage> models = [];
        try
        {
            try
            {
                var settings = await workspace.GetHostSettingsAsync(Bot.Host, cancellationToken).ConfigureAwait(false);
                providers = settings.Providers.Where(static p => p.Enabled).ToList();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException or TimeoutException)
            {
            }

            try
            {
                models = await workspace.ListBotDefaultModelsAsync(Bot, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException or TimeoutException)
            {
            }
        }
        finally
        {
            MobileUiDispatcher.Post(() =>
            {
                _providers = providers;
                _availableModels = models;
                _modelDraft = Bot.Model ?? string.Empty;
                _loadingConfig = false;
                if (IsMounted) Invalidate();
            });
        }
    }

    public async Task SelectProviderAsync(string? backendRef, CancellationToken cancellationToken = default)
    {
        await SaveBotConfigAsync(backendRef ?? string.Empty, model: null, cancellationToken).ConfigureAwait(false);
    }

    public async Task SelectModelAsync(string? modelId, CancellationToken cancellationToken = default)
    {
        _modelDraft = modelId ?? string.Empty;
        await SaveBotConfigAsync(backendRef: null, model: _modelDraft, cancellationToken).ConfigureAwait(false);
    }

    private async Task SaveBotConfigAsync(string? backendRef, string? model, CancellationToken cancellationToken)
    {
        if (_savingConfig) return;
        var workspace = Workspace ?? MobileHost.Workspace;
        _savingConfig = true;
        _errorText = null;
        _configStatus = null;
        if (IsMounted) Invalidate();

        try
        {
            await workspace.UpdateBotConfigAsync(Bot, backendRef, model, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                _savingConfig = false;
                _modelDraft = Bot.Model ?? string.Empty;
                _configStatus = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsSavedToast);
                if (IsMounted) Invalidate();
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _savingConfig = false;
                _errorText = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    public async Task LoadDocumentAsync(string fileName, CancellationToken cancellationToken = default)
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        _selectedDoc = string.Equals(fileName, "MEMORY.md", StringComparison.OrdinalIgnoreCase) ? "MEMORY.md" : "SOUL.md";
        _docStatus = null;
        _errorText = null;
        try
        {
            var doc = await workspace.ReadBotDocumentAsync(Bot, _selectedDoc, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                _docDraft = doc.Text;
                _docExpectedBytes = doc.RawBytes;
                if (IsMounted) Invalidate();
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _errorText = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    public async Task SaveDocumentAsync(CancellationToken cancellationToken = default)
    {
        if (_savingDoc) return;
        var workspace = Workspace ?? MobileHost.Workspace;
        _savingDoc = true;
        _errorText = null;
        _docStatus = null;
        if (IsMounted) Invalidate();

        try
        {
            var fileName = _selectedDoc;
            var content = _docDraft;
            await workspace.WriteBotDocumentAsync(Bot, fileName, _docExpectedBytes, content, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                _docExpectedBytes = Encoding.UTF8.GetBytes(content);
                _savingDoc = false;
                _docStatus = MobileLangResources.Format(MobileLangResourceKind.BotControlDocEditorSaved, (object)fileName);
                if (IsMounted) Invalidate();
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _savingDoc = false;
                _errorText = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    public async Task<RemoteSession?> CreateChatAsync(string? title = null, CancellationToken cancellationToken = default)
    {
        if (_creatingChat) return null;
        var workspace = Workspace ?? MobileHost.Workspace;
        _creatingChat = true;
        _errorText = null;
        if (IsMounted) Invalidate();

        try
        {
            var chatTitle = string.IsNullOrWhiteSpace(title) ? _newChatTitle : title;
            var created = await workspace.CreateBotChatAsync(Bot, chatTitle, Bot.AgentId, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                _newChatTitle = string.Empty;
                _creatingChat = false;
                if (IsMounted) Invalidate();
                Navigator?.ShowSession(created);
            });
            return created;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or NotSupportedException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _creatingChat = false;
                _errorText = ex.Message;
                if (IsMounted) Invalidate();
            });
            return null;
        }
    }

    public async Task OpenChatAsync(RemoteSession chat, CancellationToken cancellationToken = default)
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        try
        {
            var opened = await workspace.OpenBotChatAsync(Bot, chat, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() => Navigator?.ShowSession(opened));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _errorText = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    public async Task TogglePausedAsync(bool isPaused, CancellationToken cancellationToken = default)
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        try
        {
            await workspace.SetBotPausedAsync(Bot, isPaused, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                _errorText = null;
                if (IsMounted) Invalidate();
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _errorText = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    public async Task ToggleChannelAsync(BotChannelBinding channel, bool enabled, CancellationToken cancellationToken = default)
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        try
        {
            await workspace.ToggleBotChannelAsync(Bot, channel, enabled, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                _errorText = null;
                if (IsMounted) Invalidate();
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _errorText = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    public async Task ToggleWorkItemAsync(RemoteBotWorkItem item, CancellationToken cancellationToken = default)
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var nextStatus = item.IsClosed ? "planned" : "done";
        try
        {
            await workspace.ResolveBotWorkItemAsync(Bot, item, nextStatus, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                _errorText = null;
                if (IsMounted) Invalidate();
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _errorText = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    protected override Node Build()
    {
        var body = _activeTab switch
        {
            "channels" => BuildChannelsView(),
            "settings" => BuildSettingsView(),
            "sessions" => BuildSessionsView(),
            _ => BuildHomeView(),
        };

        var bodyChildren = new List<Node>
        {
            new Segmented
            {
                Value = _activeTab,
                ValueChanged = v => SelectTab(v),
                FullWidth = true,
                Items =
                [
                    new SegmentedItem("home", MobileLangResources.Get(MobileLangResourceKind.BotsTabHome)),
                    new SegmentedItem("sessions", MobileLangResources.Get(MobileLangResourceKind.BotsTabSessions)),
                    new SegmentedItem("channels", MobileLangResources.Get(MobileLangResourceKind.BotsTabConnectors)),
                    new SegmentedItem("settings", MobileLangResources.Get(MobileLangResourceKind.BotsTabSettings)),
                ],
            },
        };

        if (!string.IsNullOrWhiteSpace(_errorText))
        {
            bodyChildren.Add(new Div { Class = "mob-card", Children = [new Text(_errorText) { Class = "mob-pill mob-pill-danger" }] });
        }

        bodyChildren.Add(body);

        return new Page
        {
            Title = Bot.Name,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = Bot.Name,
                Subtitle = $"{Bot.Host.Name} · {Bot.AgentId}" + (Bot.IsPaused ? $" · {MobileLangResources.Get(MobileLangResourceKind.BotsStatusPaused)}" : string.Empty),
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
                Trailing = new IconButton
                {
                    Icon = ArcIcons.CalendarDays,
                    Variant = IconButtonVariant.Plain,
                    AriaLabel = MobileLangResources.Get(MobileLangResourceKind.BotCalendarTitle),
                    OnClick = _ => Navigator?.ShowBotCalendar(Bot),
                },
            },
            Children = [new Div { Class = "mob-body", Children = [.. bodyChildren] }],
        };
    }

    private Node BuildHomeView()
    {
        var sections = new List<Node>();

        // Profile header + Quick Pause/Resume status pill
        var statusPill = Bot.IsPaused
            ? new Span { Class = "mob-pill mob-pill-warning", Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.BotsStatusPaused))] }
            : new Span { Class = "mob-pill mob-pill-success", Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.BotControlConnected))] };

        sections.Add(new Div
        {
            Class = "mob-card",
            Children =
            [
                new Div
                {
                    Class = "mob-row",
                    Children =
                    [
                        MobileAssets.BuildAgentBadge(Bot.AgentId, Bot.Name, Bot.Color, 36),
                        new Div
                        {
                            Class = "mob-col",
                            Children =
                            [
                                new Text(Bot.Name) { Class = "mob-card-title" },
                                new Text(Bot.RoleSummary) { Class = "mob-card-muted" },
                            ],
                        },
                        statusPill,
                    ],
                },
            ],
        });

        if (Bot.Host.IsCloud)
        {
            var desktopCard = new Div
            {
                Class = "mob-card",
                Children =
                [
                    new Div
                    {
                        Class = "mob-row",
                        Children =
                        [
                            new Icon { Document = ArcIcons.Monitor, Size = "20px" },
                            new Div
                            {
                                Class = "mob-col",
                                Children =
                                [
                                    new Text(MobileLangResources.Get(MobileLangResourceKind.CloudDesktopTitle)) { Class = "mob-card-title" },
                                    new Text(Bot.Host.DesktopEnabled
                                        ? MobileLangResources.Get(MobileLangResourceKind.CloudDesktopSubtitle)
                                        : MobileLangResources.Get(MobileLangResourceKind.CloudDesktopUpgradeTitle))
                                    {
                                        Class = "mob-card-muted",
                                    },
                                ],
                            },
                            new MobileButton
                            {
                                Label = MobileLangResources.Get(MobileLangResourceKind.CloudDesktopOpenAction),
                                Variant = Bot.Host.DesktopEnabled ? MobileButtonVariant.Filled : MobileButtonVariant.Tinted,
                                OnClick = _ => Navigator?.ShowCloudDesktop(Bot.Host),
                            },
                        ],
                    },
                ],
            };
            desktopCard.Attributes["data-testid"] = "bot-cloud-desktop-card";
            sections.Add(desktopCard);
        }

        // Editable SOUL.md & MEMORY.md card
        var docChildren = new List<Node>
        {
            new Segmented
            {
                Value = _selectedDoc,
                FullWidth = true,
                ValueChanged = v => { _ = LoadDocumentAsync(v); },
                Items =
                [
                    new SegmentedItem("SOUL.md", "SOUL.md"),
                    new SegmentedItem("MEMORY.md", "MEMORY.md"),
                ],
            },
            new MobileTextArea
            {
                Label = _selectedDoc,
                Placeholder = MobileLangResources.Get(MobileLangResourceKind.BotControlDocEditorPlaceholder),
                Value = _docDraft,
                ValueChanged = v =>
                {
                    _docDraft = v;
                    _docStatus = null;
                    if (IsMounted) Invalidate();
                },
                Rows = 5,
            },
        };

        if (!string.IsNullOrWhiteSpace(_docStatus))
        {
            docChildren.Add(new Text(_docStatus) { Class = "mob-pill mob-pill-success" });
        }

        var saveBtn = new MobileButton
        {
            Label = MobileLangResources.Get(MobileLangResourceKind.BotControlDocEditorSave),
            Variant = MobileButtonVariant.Filled,
            FullWidth = true,
            Disabled = _savingDoc,
            IsLoading = _savingDoc,
            Class = "mob-btn-stretch",
            OnClick = ev => { _ = SaveDocumentAsync(); },
        };
        var saveWrap = new Div { Style = "width:100%;", Children = [saveBtn] };
        saveWrap.Attributes["data-testid"] = "bot-doc-save-btn";
        docChildren.Add(saveWrap);

        var docCard = new Div { Class = "mob-card", Children = [.. docChildren] };
        docCard.Attributes["data-testid"] = "bot-doc-editor-card";
        sections.Add(docCard);

        // Work Items list with status toggle / resolve
        sections.Add(new Text(MobileLangResources.Get(MobileLangResourceKind.BotsHomeWorkItemsHeader)) { Class = "mob-section-title" });
        if (Bot.Items.Count == 0)
        {
            sections.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.BotsHomeWorkItemsEmpty)) { Class = "mob-card-muted" }],
            });
        }
        else
        {
            var rows = new List<Node>();
            foreach (var item in Bot.Items)
            {
                var captured = item;
                var btn = new MobileButton
                {
                    Label = captured.IsClosed
                        ? MobileLangResources.Get(MobileLangResourceKind.BotsSessionsReopen)
                        : MobileLangResources.Get(MobileLangResourceKind.BotCalendarMarkDone),
                    Variant = captured.IsClosed ? MobileButtonVariant.Tinted : MobileButtonVariant.Filled,
                    OnClick = ev => { _ = ToggleWorkItemAsync(captured); },
                };
                var btnWrap = new Div { Children = [btn] };
                btnWrap.Attributes["data-testid"] = $"bot-workitem-toggle-{captured.Id}";
                rows.Add(new ListCell
                {
                    Title = $"#{captured.Number} {captured.Title}",
                    Subtitle = $"{captured.Status}{(string.IsNullOrWhiteSpace(captured.Meta) ? string.Empty : " · " + captured.Meta)}",
                    Trailing = btnWrap,
                });
            }
            sections.Add(new ListGroup { Inset = true, Children = [.. rows] });
        }

        return new Div { Class = "mob-col", Style = "gap: 12px;", Children = [.. sections] };
    }

    private Node BuildSessionsView()
    {
        var items = new List<Node>
        {
            new Div
            {
                Class = "mob-card",
                Children =
                [
                    new TextField
                    {
                        Label = MobileLangResources.Get(MobileLangResourceKind.BotsNewChatTitleLabel),
                        Placeholder = MobileLangResources.Get(MobileLangResourceKind.BotsNewChatTitlePlaceholder),
                        Value = _newChatTitle,
                        ValueChanged = v => { _newChatTitle = v; if (IsMounted) Invalidate(); },
                    },
                    new MobileButton
                    {
                        Label = MobileLangResources.Get(MobileLangResourceKind.BotsNewChatStart),
                        Icon = ArcIcons.Plus,
                        Variant = MobileButtonVariant.Filled,
                        FullWidth = true,
                        Disabled = _creatingChat,
                        IsLoading = _creatingChat,
                        Class = "mob-btn-stretch",
                        OnClick = ev => { _ = CreateChatAsync(); },
                    },
                ],
            },
        };

        if (Bot.Sessions.Count == 0)
        {
            items.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.BotsSessionsEmpty)) { Class = "mob-card-muted" }],
            });
        }
        else
        {
            var rows = new List<Node>();
            foreach (var session in Bot.Sessions)
            {
                var captured = session;
                rows.Add(new ListItem
                {
                    Title = captured.Title,
                    Description = captured.Summary ?? captured.Subtitle,
                    ShowChevron = true,
                    OnClick = ev => { _ = OpenChatAsync(captured); },
                });
            }
            items.Add(new ListGroup { Inset = true, Children = [.. rows] });
        }

        var container = new Div { Class = "mob-col", Style = "gap: 12px;", Children = [.. items] };
        container.Attributes["data-testid"] = "bot-sessions-view";
        return container;
    }

    private Node BuildChannelsView()
    {
        if (Bot.Channels.Count == 0)
        {
            return new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.BotsConnectorsEmpty)) { Class = "mob-card-muted" }],
            };
        }

        var rows = new List<Node>();
        foreach (var channel in Bot.Channels)
        {
            var captured = channel;
            rows.Add(new ListCell
            {
                Title = captured.ChannelName,
                Subtitle = $"{captured.AppId} · {captured.Status}",
                Icon = ArcIcons.Link2,
                Trailing = new MobileSwitch
                {
                    Checked = captured.Connected,
                    CheckedChanged = enabled => { _ = ToggleChannelAsync(captured, enabled); },
                },
            });
        }

        var group = new ListGroup
        {
            Header = MobileLangResources.Get(MobileLangResourceKind.BotsConnectorsHeader),
            Inset = true,
            Children = [.. rows],
        };
        var groupWrap = new Div { Style = "width:100%;", Children = [group] };
        groupWrap.Attributes["data-testid"] = "bot-channels-group";
        return groupWrap;
    }

    private Node BuildSettingsView()
    {
        var isZh = MobileLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var currentProviderName = ResolveProviderDisplayName(Bot.BackendRef, isZh);

        var group = new ListGroup
        {
            Header = MobileLangResources.Get(MobileLangResourceKind.BotsSettingsSectionAutonomy),
            Inset = true,
            Children =
            [
                new ListCell
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.BotsSettingsEnabled),
                    Subtitle = MobileLangResources.Get(MobileLangResourceKind.BotsSettingsEnabledHint),
                    Trailing = new MobileSwitch
                    {
                        Checked = !Bot.IsPaused,
                        CheckedChanged = enabled => { _ = TogglePausedAsync(!enabled); },
                    },
                },
                new ListCell
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.BotsSettingsAgent),
                    Value = Bot.AgentId,
                },
                new ListCell
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.BotsSettingsHost),
                    Value = Bot.Host.Name,
                },
                new ListCell
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsSectionProviders),
                    Value = currentProviderName,
                },
            ],
        };

        var providerRows = new List<Node>
        {
            BuildProviderChoiceCell(
                label: isZh ? "跟随智能体默认" : "Follow agent default",
                subtitle: isZh ? "使用主机的默认账号或配置" : "Use the host default account/profile",
                backendRef: string.Empty,
                selected: string.IsNullOrWhiteSpace(Bot.BackendRef)),
        };

        foreach (var provider in _providers)
        {
            var refValue = $"provider:{provider.Id}";
            var isSelected = string.Equals(Bot.BackendRef, refValue, StringComparison.Ordinal);
            var subtitle = string.IsNullOrWhiteSpace(provider.Protocol)
                ? provider.BaseUrl ?? string.Empty
                : $"{provider.Protocol}{(provider.ModelCount > 0 ? $" · {provider.ModelCount} models" : string.Empty)}";
            providerRows.Add(BuildProviderChoiceCell(
                label: string.IsNullOrWhiteSpace(provider.Name) ? provider.Id : provider.Name,
                subtitle: subtitle,
                backendRef: refValue,
                selected: isSelected));
        }

        var providerGroup = new ListGroup
        {
            Header = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsSectionProviders),
            Inset = true,
            Children = [.. providerRows],
        };
        var providerWrap = new Div { Style = "width:100%;", Children = [providerGroup] };
        providerWrap.Attributes["data-testid"] = "bot-provider-picker";

        var modelChildren = new List<Node>
        {
            new TextField
            {
                Label = isZh ? "默认模型" : "Default Model",
                Placeholder = isZh ? "留空则跟随默认模型，支持填自定义模型 ID" : "Leave blank for default, or enter custom model ID",
                Value = _modelDraft,
                ValueChanged = v => { _modelDraft = v; _configStatus = null; if (IsMounted) Invalidate(); },
            },
            new MobileButton
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.BotControlDocEditorSave),
                Variant = MobileButtonVariant.Filled,
                FullWidth = true,
                Disabled = _savingConfig,
                IsLoading = _savingConfig,
                Class = "mob-btn-stretch",
                OnClick = ev => { _ = SelectModelAsync(_modelDraft); },
            },
        };

        if (!string.IsNullOrWhiteSpace(_configStatus))
        {
            modelChildren.Add(new Text(_configStatus) { Class = "mob-pill mob-pill-success" });
        }

        var modelCard = new Div { Class = "mob-card", Children = [.. modelChildren] };
        modelCard.Attributes["data-testid"] = "bot-model-config-card";

        var children = new List<Node> { group, providerWrap, modelCard };

        if (_availableModels.Count > 0)
        {
            var modelRows = new List<Node>();
            foreach (var choice in _availableModels)
            {
                var captured = choice;
                var selected = string.Equals(Bot.Model, captured.Id, StringComparison.Ordinal);
                modelRows.Add(new ListItem
                {
                    Title = string.IsNullOrWhiteSpace(captured.Label) ? captured.Id : captured.Label,
                    Description = captured.Id,
                    Trailing = selected
                        ? new Span { Class = "mob-pill mob-pill-accent", Children = [new Text(isZh ? "当前" : "Active")] }
                        : null,
                    OnClick = ev => { _ = SelectModelAsync(captured.Id); },
                });
            }

            var modelGroup = new ListGroup
            {
                Header = isZh ? "可选模型" : "Available Models",
                Inset = true,
                Children = [.. modelRows],
            };
            var modelListWrap = new Div { Style = "width:100%;", Children = [modelGroup] };
            modelListWrap.Attributes["data-testid"] = "bot-model-list";
            children.Add(modelListWrap);
        }

        children.Add(new MobileButton
        {
            Label = MobileLangResources.Get(MobileLangResourceKind.BotCalendarTitle),
            Icon = ArcIcons.Clock,
            Variant = MobileButtonVariant.Tinted,
            FullWidth = true,
            Class = "mob-btn-stretch",
            OnClick = _ => Navigator?.ShowBotCalendar(Bot),
        });

        var container = new Div
        {
            Class = "mob-col",
            Style = "gap: 12px;",
            Children = [.. children],
        };
        container.Attributes["data-testid"] = "bot-settings-view";
        return container;
    }

    private ListItem BuildProviderChoiceCell(string label, string subtitle, string backendRef, bool selected)
    {
        var isZh = MobileLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        return new ListItem
        {
            Title = label,
            Description = subtitle,
            Icon = ArcIcons.Server,
            Trailing = selected
                ? new Span { Class = "mob-pill mob-pill-accent", Children = [new Text(isZh ? "当前" : "Active")] }
                : null,
            OnClick = ev => { _ = SelectProviderAsync(backendRef); },
        };
    }

    private string ResolveProviderDisplayName(string? backendRef, bool isZh)
    {
        if (string.IsNullOrWhiteSpace(backendRef))
        {
            return isZh ? "跟随默认" : "Default";
        }

        const string prefix = "provider:";
        var id = backendRef.StartsWith(prefix, StringComparison.Ordinal) ? backendRef[prefix.Length..] : backendRef;
        var matched = _providers.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));
        return matched is not null && !string.IsNullOrWhiteSpace(matched.Name) ? matched.Name : id;
    }
}

using System.Collections.Specialized;
using Octopus.App.AgentGui;
using Octopus.App.Terminals;
using Octopus.Core.Settings;
using Octopus.Core.Terminals;
using Octopus.Remote.Client;

namespace Octopus.App.Runtime;

/// <summary>What the conversation of a Bot on another device needs from this one: files, clipboard, settings.</summary>
public sealed partial class AwWorkbenchRuntime
{
    // UI thread only.
    private readonly Dictionary<string, RemoteBotConversation> _remoteBotConversations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RemoteBotDraft> _remoteBotDrafts = new(StringComparer.Ordinal);

    /// <summary>Lets the subagent inspector follow a conversation that runs on another device, until the result is disposed.</summary>
    internal IDisposable TrackRemoteBotConversation(string chatId, AwAgentGuiTabState state, Action<string> stopSubagent)
    {
        var conversation = new RemoteBotConversation(this, chatId, state, stopSubagent);
        _remoteBotConversations[chatId] = conversation;
        return conversation;
    }

    /// <summary>
    /// Keeps what a chat's composer should start with until its next view asks for it: the draft of the view before, or
    /// the quote a side quest starts from.
    /// </summary>
    internal void StageRemoteBotDraft(string chatId, RemoteBotDraft draft) => _remoteBotDrafts[chatId] = draft;

    internal RemoteBotDraft? TakeRemoteBotDraft(string chatId) => _remoteBotDrafts.Remove(chatId, out var draft) ? draft : null;

    /// <summary>What a terminal needs to show a chat of a Bot that runs in one on its own device.</summary>
    internal AwTerminalTabState CreateRemoteBotTerminalState(RemoteHostClient client, string chatId, string title)
    {
        var state = new AwTerminalTabState
        {
            TabId = chatId,
            Title = title,
            IsDarkTheme = _themeService.IsDark,
            ConnectionFactory = client.OpenTerminal(chatId, supportsClipboardWrite: true),
            // The host knows what runs in it; the terminal only needs something to start.
            LaunchSpec = new LaunchSpec(string.Empty, [], null, new Dictionary<string, string>()),
            PathLinksEnabled = false,
            ClosesWithView = true,
        };
        state.ApplySettings(_settings);
        return state;
    }

    internal Task<string?> ReadClipboardTextAsync() => _platformServices.Clipboard.GetTextAsync();

    private AwAgentGuiTabState? FindConversationState(string itemId) =>
        FindAgentSession(itemId)?.State
        ?? FindHeadlessAgentSession(itemId)?.State
        ?? _remoteBotConversations.GetValueOrDefault(itemId)?.State;

    /// <summary>Applies this device's own preferences to a conversation that runs on another one.</summary>
    internal void ApplyLocalPreferences(AwAgentGuiTabState state)
    {
        state.StreamRevealEffect = _themeService.StreamRevealEffect;
        state.StreamRevealUnit = _themeService.StreamRevealUnit;
        state.Composer.SendShortcut = ComposerSendShortcuts.Normalize(_settings.Current.ComposerSendShortcut);
    }

    internal bool IsModelPinned(string engineId, string modelId) => _settings.Current.Agents.IsModelPinned(engineId, modelId);

    /// <summary>Wires the callbacks that act on this device whatever device the conversation runs on.</summary>
    internal void BindLocalActions(AwAgentGuiTabView view, AwAgentGuiTabState state)
    {
        state.Header.Layout = LayoutState;
        view.OnPickAttachment = () => _ = PickAgentAttachmentsAsync(state);
        view.OnExportConversation = () => _ = ExportAgentConversationAsync(state);
        view.OnCopyConversation = () => CopyAgentConversation(state);
        view.OnCopySessionId = sessionId => _ = _platformServices.Clipboard.SetTextAsync(sessionId);
        view.OnOpenSettings = () => OpenSettings("agents");
        view.OnModelPinToggled = (engineId, modelId) => ToggleModelPin(state.Composer.EnginePicker, engineId, modelId);
        view.OnOpenPlan = () => state.ActivityTray.IsExpanded = !state.ActivityTray.IsExpanded;
    }

    /// <summary>Shows a chat that was just created on the Bot's device.</summary>
    internal async Task OpenRemoteBotChatAsync(string botId, string hostDeviceKey, string chatId, CancellationToken cancellationToken)
    {
        if (_botBridge is not { } bridge)
        {
            return;
        }

        await bridge.SyncRemoteHostBotsAsync(
            NormalizeRemoteHostId(hostDeviceKey),
            ResolveRemoteHostDisplayName(hostDeviceKey),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        RunOnUi(() =>
        {
            if (!_disposed)
            {
                bridge.OpenChatExplicitly(botId, chatId);
            }
        });
    }

    internal sealed record RemoteBotDraft(string Text, IReadOnlyList<AwAttachmentChip> Attachments, IReadOnlyList<AwQuoteChip> Quotes);

    private sealed class RemoteBotConversation : IDisposable
    {
        private readonly AwWorkbenchRuntime _runtime;
        private readonly string _chatId;

        public RemoteBotConversation(AwWorkbenchRuntime runtime, string chatId, AwAgentGuiTabState state, Action<string> stopSubagent)
        {
            _runtime = runtime;
            _chatId = chatId;
            State = state;
            StopSubagent = stopSubagent;
            state.ActivityTray.Subagents.CollectionChanged += OnSubagentsChanged;
        }

        public AwAgentGuiTabState State { get; }

        public Action<string> StopSubagent { get; }

        public void Dispose()
        {
            State.ActivityTray.Subagents.CollectionChanged -= OnSubagentsChanged;
            // A second view of the same chat, such as its own window, may have taken over already.
            if (ReferenceEquals(_runtime._remoteBotConversations.GetValueOrDefault(_chatId), this))
            {
                _runtime._remoteBotConversations.Remove(_chatId);
            }
        }

        private void OnSubagentsChanged(object? sender, NotifyCollectionChangedEventArgs e) => _runtime.RefreshSubagentInspector(_chatId);
    }
}

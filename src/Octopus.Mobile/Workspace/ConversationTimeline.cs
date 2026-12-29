using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.Mobile.Localization;
using Octopus.Remote.Protocol;

namespace Octopus.Mobile.Workspace;

/// <summary>Inline system divider marking an in-session agent switch and context handoff.</summary>
public sealed partial class ConversationAgentSwitchEntry(string id) : ConversationEntry(id)
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTransition), nameof(HasSingleAgent), nameof(SingleAgentName), nameof(HasFallbackText))]
    public partial string FromAgentName { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTransition), nameof(HasSingleAgent), nameof(SingleAgentName), nameof(HasFallbackText))]
    public partial string ToAgentName { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFailed))]
    public partial string Status { get; set; } = "pending";

    [ObservableProperty] public partial int TurnCount { get; set; }
    [ObservableProperty] public partial int ChangedFileCount { get; set; }
    [ObservableProperty] public partial bool IsDelta { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFallbackText))]
    public partial string? FallbackText { get; set; }

    public bool HasTransition => !string.IsNullOrWhiteSpace(FromAgentName) && !string.IsNullOrWhiteSpace(ToAgentName);
    public bool HasSingleAgent => !HasTransition && (!string.IsNullOrWhiteSpace(ToAgentName) || !string.IsNullOrWhiteSpace(FromAgentName));
    public string SingleAgentName => !string.IsNullOrWhiteSpace(ToAgentName) ? ToAgentName : FromAgentName;
    public bool HasFallbackText => !HasTransition && !HasSingleAgent && !string.IsNullOrWhiteSpace(FallbackText);
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool IsFailed => string.Equals(Status, "failed", StringComparison.OrdinalIgnoreCase);

    internal string? CopyableText
    {
        get
        {
            List<string> parts = [];
            if (HasTransition) parts.Add($"{FromAgentName} / {ToAgentName}");
            else if (HasSingleAgent) parts.Add(SingleAgentName);
            else if (!string.IsNullOrWhiteSpace(FallbackText)) parts.Add(FallbackText!);
            if (HasError) parts.Add(ErrorMessage!);
            return parts.Count > 0 ? string.Join("\n", parts) : null;
        }
    }
}

/// <summary>What became of an update given to <see cref="ConversationTimeline.Apply(AcpUpdateMessage)"/>.</summary>
public enum ConversationUpdateResult
{
    Applied,
    /// <summary>One that was applied already (or belongs to an older snapshot): nothing changed.</summary>
    Ignored,
    /// <summary>Arrived before the snapshot it follows: kept until the snapshot is there.</summary>
    Queued,
    /// <summary>
    /// Updates were missed (the phone was away): nothing changed, and the conversation waits for a fresh snapshot.
    /// The caller attaches again (AcpMessages.cs: a device that sees a gap in Sequence attaches again).
    /// </summary>
    Gap,
}

/// <summary>
/// Applies a host's GUI conversation to a <see cref="RemoteConversation"/>: the snapshot an attach returns, then each
/// update in order of its sequence number. Entries keep their objects while the host keeps their ids (a page showing
/// one keeps what was expanded or typed into it); a new one goes after the entry it names, or at the end. Pure: no
/// threads, no network, so it is tested on its own and used by the demo as well as the real host.
/// </summary>
public sealed class ConversationTimeline
{
    private readonly RemoteConversation _target;
    // Updates that came before the snapshot they follow (the event and the attach's answer reach the UI thread in either order).
    private readonly List<AcpUpdateMessage> _early = [];
    // True once the host sends explicit session-level tasks; false falls back to the latest turn's Plan for older hosts.
    private bool _hasExplicitTasks;
    // Changes to entries above the first one shown, while a page of them is on its way (null: none is).
    private Dictionary<string, AcpEntryMessage>? _changedWhileLoading;

    internal ConversationTimeline(RemoteConversation target) => _target = target;

    /// <summary>The number of the last update applied (or of the snapshot).</summary>
    public long Sequence { get; private set; }

    /// <summary>Conversation lifecycle epoch reported by the host (used for incremental resume).</summary>
    public string? Epoch { get; private set; }

    /// <summary>Content digest of the last applied <see cref="AcpComposerMessage"/>.</summary>
    public string? ComposerHash { get; private set; }

    /// <summary>Content digest of the last applied switchable-agents list.</summary>
    public string? SwitchableAgentsHash { get; private set; }

    /// <summary>Wire protocol version reported by the last applied snapshot (1 for older hosts, 2 for ACP 2.0).</summary>
    public int ProtocolVersion { get; private set; } = AcpProtocolVersions.V1;

    /// <summary>A snapshot was applied and no gap was seen since: updates apply.</summary>
    public bool HasSnapshot { get; private set; }

    /// <summary>
    /// Shows the conversation as a fresh attach returned it, then the updates that came early. Supports both
    /// Tier 1 ring-buffer resume (<see cref="AcpSnapshotMessage.Resumed"/>) and Tier 2 entry-hash diff snapshots
    /// (<see cref="AcpSnapshotMessage.EntryOrder"/>). Returns <see cref="ConversationUpdateResult.Gap"/> when updates
    /// were missed or a referenced cached entry is missing.
    /// </summary>
    public ConversationUpdateResult ApplySnapshot(AcpSnapshotMessage snapshot)
    {
        var target = _target;
        ProtocolVersion = snapshot.ProtocolVersion >= AcpProtocolVersions.V2 ? AcpProtocolVersions.V2 : AcpProtocolVersions.V1;
        if (!string.IsNullOrEmpty(snapshot.Epoch)) Epoch = snapshot.Epoch;
        if (!string.IsNullOrEmpty(snapshot.ComposerHash)) ComposerHash = snapshot.ComposerHash;
        if (!string.IsNullOrEmpty(snapshot.SwitchableAgentsHash)) SwitchableAgentsHash = snapshot.SwitchableAgentsHash;

        if (snapshot.Resumed)
        {
            HasSnapshot = true;
            if (snapshot.MissedUpdates is { Count: > 0 } missed)
            {
                foreach (var update in missed)
                {
                    if (Apply(update) == ConversationUpdateResult.Gap)
                    {
                        Epoch = null;
                        return ConversationUpdateResult.Gap;
                    }
                }
            }
            if (snapshot.Sequence > Sequence) Sequence = snapshot.Sequence;
            target.State = StateOf(snapshot.State);
            target.StatusDetail = StatusLine(snapshot.StatusDetail);
            target.ErrorText = NullIfEmpty(snapshot.ErrorText);
            target.AgentId = NullIfEmpty(snapshot.AgentId) ?? target.Session.AgentId;
            target.AgentName = snapshot.AgentName;
            target.HasEarlier = snapshot.HasEarlier;
            target.QueuedCount = snapshot.QueuedPrompts is { } resumedQueued ? resumedQueued.Count : snapshot.QueuedCount;
            if (snapshot.QueuedPrompts is { } resumedInitialQueued) ApplyQueuedPrompts(target.QueuedPrompts, resumedInitialQueued);
            else if (target.QueuedPrompts.Count > 0) target.QueuedPrompts.Clear();
            if (!snapshot.ComposerUnchanged) ApplyComposer(target.Composer, snapshot.Composer);
            if (!snapshot.SwitchableAgentsUnchanged) ApplySwitchableAgents(target, snapshot.SwitchableAgents);
            if (snapshot.Tasks is { } resumedTasks)
            {
                _hasExplicitTasks = true;
                ApplyTasks(target.Tasks, resumedTasks);
            }
            else if (!_hasExplicitTasks)
            {
                SyncFallbackTasks(target);
            }
        }
        else
        {
            Sequence = snapshot.Sequence;
            HasSnapshot = true;
            target.State = StateOf(snapshot.State);
            target.StatusDetail = StatusLine(snapshot.StatusDetail);
            target.ErrorText = NullIfEmpty(snapshot.ErrorText);
            target.AgentId = NullIfEmpty(snapshot.AgentId) ?? target.Session.AgentId;
            target.AgentName = snapshot.AgentName;
            target.HasEarlier = snapshot.HasEarlier;
            target.QueuedCount = snapshot.QueuedPrompts is { } snapQueued ? snapQueued.Count : snapshot.QueuedCount;
            if (snapshot.QueuedPrompts is { } initialQueued) ApplyQueuedPrompts(target.QueuedPrompts, initialQueued);
            else if (target.QueuedPrompts.Count > 0) target.QueuedPrompts.Clear();
            if (!snapshot.ComposerUnchanged) ApplyComposer(target.Composer, snapshot.Composer);
            if (!snapshot.SwitchableAgentsUnchanged) ApplySwitchableAgents(target, snapshot.SwitchableAgents);

            var known = target.Entries.GroupBy(entry => entry.Id, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            if (snapshot.EntryOrder is { } entryOrder)
            {
                var incomingById = snapshot.Entries.GroupBy(entry => entry.Id, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
                List<ConversationEntry> ordered = [with(capacity: entryOrder.Count)];
                foreach (var id in entryOrder)
                {
                    if (incomingById.TryGetValue(id, out var message))
                    {
                        ordered.Add(Upsert(known.GetValueOrDefault(id), message));
                    }
                    else if (known.TryGetValue(id, out var cached))
                    {
                        ordered.Add(cached);
                    }
                    else
                    {
                        Reset();
                        Epoch = null;
                        return ConversationUpdateResult.Gap;
                    }
                }
                Sync(target.Entries, ordered);
            }
            else
            {
                Sync(target.Entries, [.. snapshot.Entries.Select(message => Upsert(known.GetValueOrDefault(message.Id), message))]);
            }

            if (snapshot.Tasks is { } tasks)
            {
                _hasExplicitTasks = true;
                ApplyTasks(target.Tasks, tasks);
            }
            else
            {
                _hasExplicitTasks = false;
                SyncFallbackTasks(target);
            }
        }

        var early = _early.Where(update => update.Sequence > Sequence).OrderBy(update => update.Sequence).ToList();
        _early.Clear();
        foreach (var update in early)
        {
            if (Apply(update) == ConversationUpdateResult.Gap) return ConversationUpdateResult.Gap;
        }
        return ConversationUpdateResult.Applied;
    }

    /// <summary>Clears cached resume epoch/hashes so the next attach requests a full clean snapshot.</summary>
    public void ClearResumeState()
    {
        Epoch = null;
        ComposerHash = null;
        SwitchableAgentsHash = null;
    }

    /// <summary>Applies one update when it is the next one; see <see cref="ConversationUpdateResult"/> for the rest.</summary>
    public ConversationUpdateResult Apply(AcpUpdateMessage update)
    {
        if (!HasSnapshot)
        {
            _early.Add(update);
            return ConversationUpdateResult.Queued;
        }
        if (update.Sequence <= Sequence) return ConversationUpdateResult.Ignored;
        if (update.Sequence > Sequence + 1)
        {
            Reset();
            return ConversationUpdateResult.Gap;
        }
        Sequence = update.Sequence;
        var target = _target;
        var entries = target.Entries;
        foreach (var id in update.Removed)
        {
            for (var i = entries.Count - 1; i >= 0; i--)
            {
                if (entries[i].Id == id) entries.RemoveAt(i);
            }
        }
        foreach (var message in update.Upserts)
        {
            var index = IndexOf(entries, message.Id);
            if (index >= 0)
            {
                var entry = Upsert(entries[index], message);
                // The kind of an id changed (it should not): the new object takes the old one's place.
                if (!ReferenceEquals(entry, entries[index])) entries[index] = entry;
                continue;
            }
            var created = Upsert(null, message);
            var after = message.AfterId is { } afterId ? IndexOf(entries, afterId) : -1;
            if (after < 0 && message.AfterId is not null && target.HasEarlier)
            {
                // An entry above the first one shown, not a new one: the page it is on brings it, in its place.
                _changedWhileLoading?[message.Id] = message;
                continue;
            }
            if (after >= 0) entries.Insert(after + 1, created);
            else entries.Add(created);
        }
        if (update.BlockDeltas is { Count: > 0 } deltas)
        {
            for (var i = 0; i < deltas.Count; i++)
            {
                var delta = deltas[i];
                if (string.IsNullOrEmpty(delta.EntryId)) continue;
                var idx = IndexOf(entries, delta.EntryId);
                if (idx < 0 || entries[idx] is not ConversationAssistantEntry assistant)
                {
                    // Above the first entry shown: a fresh snapshot would not have it either.
                    if (idx < 0 && target.HasEarlier) continue;
                    // Delta arrived for an entry this device does not have -> request a fresh snapshot.
                    Reset();
                    return ConversationUpdateResult.Gap;
                }
                assistant.ApplyBlockDelta(delta);
            }
        }
        if (update.State is { } state)
        {
            var next = StateOf(state);
            // A new state says what is going on now: a line or a failure of the old one does not carry over unless repeated.
            if (update.StatusDetail is null) target.StatusDetail = null;
            if (update.ErrorText is null && next != ConversationState.Error) target.ErrorText = null;
            target.State = next;
        }
        if (update.StatusDetail is not null) target.StatusDetail = StatusLine(update.StatusDetail);
        if (update.ErrorText is not null) target.ErrorText = NullIfEmpty(update.ErrorText);
        if (update.QueuedPrompts is { } queuedPrompts)
        {
            ApplyQueuedPrompts(target.QueuedPrompts, queuedPrompts);
            target.QueuedCount = queuedPrompts.Count;
        }
        else if (update.QueuedCount is { } queued)
        {
            target.QueuedCount = queued;
            if (queued == 0 && target.QueuedPrompts.Count > 0) target.QueuedPrompts.Clear();
        }
        if (update.Composer is { } composer) ApplyComposer(target.Composer, composer);
        if (update.SwitchableAgents is { } switchable) ApplySwitchableAgents(target, switchable);
        if (update.Tasks is { } tasks)
        {
            _hasExplicitTasks = true;
            ApplyTasks(target.Tasks, tasks);
        }
        else if (!_hasExplicitTasks && (update.Upserts.Count > 0 || update.Removed.Count > 0))
        {
            SyncFallbackTasks(target);
        }
        return ConversationUpdateResult.Applied;
    }

    /// <summary>A page of older entries is asked for: what changes in them meanwhile is newer than the page.</summary>
    internal void ExpectEarlier() => _changedWhileLoading = new(StringComparer.Ordinal);

    /// <summary>
    /// Puts a page of older entries on top. It is dropped when <paramref name="beforeId"/> is no longer the oldest entry:
    /// a fresh snapshot came in between.
    /// </summary>
    internal void PrependEarlier(string beforeId, AcpHistoryMessage page)
    {
        var changed = _changedWhileLoading;
        _changedWhileLoading = null;
        var entries = _target.Entries;
        if (entries.Count == 0 || entries[0].Id != beforeId) return;
        var known = entries.Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);
        var index = 0;
        foreach (var message in page.Entries)
        {
            if (known.Add(message.Id)) entries.Insert(index++, Upsert(null, changed?.GetValueOrDefault(message.Id) ?? message));
        }
        _target.HasEarlier = page.HasEarlier;
    }

    /// <summary>The connection to the host went away: until a fresh snapshot, updates are kept rather than applied.</summary>
    public void Reset()
    {
        HasSnapshot = false;
        _hasExplicitTasks = false;
        _early.Clear();
    }

    public static ConversationState StateOf(string? state) => state switch
    {
        AcpStates.Ready => ConversationState.Ready,
        AcpStates.Working => ConversationState.Working,
        AcpStates.Waiting => ConversationState.Waiting,
        AcpStates.Error => ConversationState.Error,
        _ => ConversationState.Connecting,
    };

    public static string KindOf(ConversationOptionKind kind) => kind switch
    {
        ConversationOptionKind.Model => AcpOptionKinds.Model,
        ConversationOptionKind.Mode => AcpOptionKinds.Mode,
        ConversationOptionKind.Permission => AcpOptionKinds.Permission,
        _ => AcpOptionKinds.Effort,
    };

    // ---- entries ----

    // The entry with the message's content: the same object when it is of the message's kind, a new one otherwise.
    private static ConversationEntry Upsert(ConversationEntry? existing, AcpEntryMessage message)
    {
        switch (message.Kind)
        {
            case AcpEntryKinds.User:
            {
                var entry = existing as ConversationUserEntry ?? new ConversationUserEntry(message.Id);
                entry.Text = message.Text ?? "";
                if (!entry.Attachments.SequenceEqual(message.Attachments ?? [])) entry.Attachments = [.. message.Attachments ?? []];
                return entry;
            }
            case AcpEntryKinds.Permission:
            {
                var entry = existing as ConversationPermissionEntry ?? new ConversationPermissionEntry(message.Id);
                var card = message.Permission ?? new AcpPermissionMessage();
                entry.Title = card.Title;
                entry.Detail = NullIfEmpty(card.Detail);
                entry.Warning = NullIfEmpty(card.Warning);
                if (!entry.Options.Select(option => (option.Id, option.Label, option.Kind)).SequenceEqual(card.Options.Select(option => (option.Id, option.Label, option.Detail))))
                {
                    entry.Options = [.. card.Options.Select(option => new ConversationPermissionOption(entry, option.Id, option.Label, option.Detail))];
                }
                entry.ResolvedSummary = NullIfEmpty(card.ResolvedSummary);
                entry.IsResolved = card.IsResolved;
                if (card.IsResolved) entry.IsAnswering = false;
                return entry;
            }
            case AcpEntryKinds.Question:
            {
                var entry = existing as ConversationQuestionEntry ?? new ConversationQuestionEntry(message.Id);
                var card = message.Question ?? new AcpQuestionMessage();
                entry.Title = card.Title;
                var fields = card.Fields.Select(field => new ConversationQuestionField(field.Id, field.Prompt, field.MultiSelect, field.AllowFreeText,
                    field.Choices.Select(choice => new ConversationOption(choice.Id, choice.Label, NullIfEmpty(choice.Detail))))).ToList();
                // The same questions again (only the state changed): what was picked so far stays.
                if (fields.Count != entry.Fields.Count || !fields.Zip(entry.Fields).All(pair => pair.Second.IsSameAs(pair.First))) entry.Fields = fields;
                entry.ResolvedSummary = NullIfEmpty(card.ResolvedSummary);
                entry.IsResolved = card.IsResolved;
                if (card.IsResolved) entry.IsAnswering = false;
                return entry;
            }
            case AcpEntryKinds.AgentSwitch:
            {
                var entry = existing as ConversationAgentSwitchEntry ?? new ConversationAgentSwitchEntry(message.Id);
                var sw = message.AgentSwitch ?? new AcpAgentSwitchMessage();
                entry.FromAgentName = !string.IsNullOrWhiteSpace(sw.FromAgentName) ? sw.FromAgentName : sw.FromAgentId;
                entry.ToAgentName = !string.IsNullOrWhiteSpace(sw.ToAgentName) ? sw.ToAgentName : sw.ToAgentId;
                entry.Status = string.IsNullOrWhiteSpace(sw.Status) ? "pending" : sw.Status;
                entry.TurnCount = sw.TurnCount;
                entry.ChangedFileCount = sw.ChangedFileCount;
                entry.IsDelta = sw.IsDelta;
                entry.ErrorMessage = NullIfEmpty(sw.ErrorMessage) ?? NullIfEmpty(message.ErrorText);
                entry.FallbackText = NullIfEmpty(message.Text);
                return entry;
            }
            default:
            {
                // An assistant turn; a kind this phone does not know yet is shown as one too (its text, if any).
                var entry = existing as ConversationAssistantEntry ?? new ConversationAssistantEntry(message.Id);
                entry.Text = message.Text ?? "";
                entry.Thought = NullIfEmpty(message.Thought);
                entry.IsStreaming = message.IsStreaming;
                entry.ErrorText = NullIfEmpty(message.ErrorText);
                entry.Duration = NullIfEmpty(message.Duration);
                var plan = (message.Plan ?? []).Select(item => new ConversationPlanItem(item.Content, item.Status)).ToList();
                if (!entry.Plan.SequenceEqual(plan)) entry.Plan = plan;
                var notes = (message.Notes ?? []).Select(note => new ConversationWorkNote(note.Text, note.BeforeToolIndex)).ToList();
                if (!entry.Notes.SequenceEqual(notes)) entry.Notes = notes;
                var tools = entry.Tools.ToDictionary(tool => tool.Id, StringComparer.Ordinal);
                Sync(entry.Tools, [.. (message.Tools ?? []).DistinctBy(tool => tool.Id).Select(tool => Fill(tools.GetValueOrDefault(tool.Id) ?? new ConversationTool(tool.Id), tool))]);
                if (message.Blocks is { Count: > 0 } v2Blocks)
                {
                    entry.SyncFromV2Blocks(v2Blocks);
                }
                else
                {
                    entry.SyncWorkArea();
                }
                return entry;
            }
        }
    }

    private static ConversationTool Fill(ConversationTool tool, AcpToolMessage message)
    {
        tool.Title = message.Title;
        tool.Kind = message.Kind;
        tool.Status = message.Status;
        tool.Command = NullIfEmpty(message.Command);
        tool.Path = NullIfEmpty(message.Path);
        tool.Added = message.Added;
        tool.Removed = message.Removed;
        tool.ExitCode = message.ExitCode;
        tool.Output = NullIfEmpty(message.Output);
        var diff = (message.Diff ?? []).Select(line => new ConversationDiffLine(line)).ToList();
        if (!tool.Diff.SequenceEqual(diff)) tool.Diff = diff;
        return tool;
    }

    private static void ApplyComposer(ConversationComposer composer, AcpComposerMessage message)
    {
        static IReadOnlyList<ConversationOption> Options(List<AcpOptionMessage> options) =>
            [.. options.Select(option => new ConversationOption(option.Id, option.Label, NullIfEmpty(option.Detail)))];

        var models = Options(message.Models);
        if (!composer.Models.SequenceEqual(models)) composer.Models = models;
        composer.Model = message.Model;
        var modes = Options(message.Modes);
        if (!composer.Modes.SequenceEqual(modes)) composer.Modes = modes;
        composer.Mode = message.Mode;
        var permissions = message.Permissions is { Count: > 0 } ? Options(message.Permissions) : [];
        if (!composer.Permissions.SequenceEqual(permissions)) composer.Permissions = permissions;
        composer.Permission = message.Permission;
        var efforts = Options(message.Efforts);
        if (!composer.Efforts.SequenceEqual(efforts)) composer.Efforts = efforts;
        composer.Effort = message.Effort;
        var commands = (message.Commands ?? []).Select(command => new ConversationSlashCommand(
            command.Name,
            command.Description,
            NullIfEmpty(command.InputHint),
            command.IsSkill,
            string.IsNullOrEmpty(command.Prefix) ? "/" : command.Prefix)).ToList();
        if (!composer.Commands.SequenceEqual(commands)) composer.Commands = commands;
        var promptSuggestion = AcpPromptSuggestionValidation.Validate(message.PromptSuggestion);
        if (!string.Equals(composer.PromptSuggestion, promptSuggestion, StringComparison.Ordinal))
        {
            composer.PromptSuggestion = promptSuggestion;
        }
    }

    private static void ApplySwitchableAgents(RemoteConversation target, IReadOnlyList<AcpSwitchableAgentMessage>? incoming)
    {
        if (incoming is null)
        {
            if (target.Composer.SwitchableAgents.Count > 0) target.Composer.SwitchableAgents = [];
            return;
        }

        List<ConversationSwitchableAgent> mapped = [with(capacity: incoming.Count)];
        foreach (var raw in incoming)
        {
            if (string.IsNullOrWhiteSpace(raw.Id)) continue;
            var models = CollectSwitchableModels(raw);
            var efforts = (raw.Efforts ?? [])
                .Where(static e => !string.IsNullOrWhiteSpace(e.Id))
                .Select(static e => new ConversationOption(e.Id, string.IsNullOrWhiteSpace(e.Label) ? e.Id : e.Label, null))
                .ToList();
            mapped.Add(new ConversationSwitchableAgent(
                Id: raw.Id,
                Name: string.IsNullOrWhiteSpace(raw.Name) ? raw.Id : raw.Name,
                Subtitle: NullIfEmpty(raw.Subtitle),
                IsCurrent: raw.IsCurrent,
                Models: models,
                Efforts: efforts));
            if (raw.IsCurrent)
            {
                target.AgentId = raw.Id;
                if (!string.IsNullOrWhiteSpace(raw.Name)) target.AgentName = raw.Name;
            }
        }

        if (!target.Composer.SwitchableAgents.SequenceEqual(mapped))
        {
            target.Composer.SwitchableAgents = mapped;
        }
    }

    private static List<ConversationOption> CollectSwitchableModels(AcpSwitchableAgentMessage agent)
    {
        List<ConversationOption> result = [];
        HashSet<string> seen = [with(StringComparer.OrdinalIgnoreCase)];

        void AddRange(IReadOnlyList<AcpSwitchableModelMessage>? source)
        {
            if (source is null) return;
            foreach (var m in source)
            {
                if (string.IsNullOrWhiteSpace(m.Id) || !seen.Add(m.Id)) continue;
                var label = string.IsNullOrWhiteSpace(m.Label) ? m.Id : m.Label;
                var detail = NullIfEmpty(m.Note) ?? NullIfEmpty(m.ProviderName);
                result.Add(new ConversationOption(m.Id, label, detail));
            }
        }

        AddRange(agent.Models);
        if (agent.Backends is not null)
        {
            foreach (var backend in agent.Backends)
            {
                AddRange(backend.Models);
            }
        }
        return result;
    }

    private static void ApplyTasks(ObservableCollection<ConversationWorkflowTask> target, IReadOnlyList<AcpWorkflowTaskMessage> incoming)
    {
        if (incoming.Count == 0)
        {
            if (target.Count > 0) target.Clear();
            return;
        }
        var known = target.GroupBy(t => t.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        List<ConversationWorkflowTask> next = [with(capacity: incoming.Count)];
        HashSet<string> seen = [with(StringComparer.Ordinal)];
        for (var i = 0; i < incoming.Count; i++)
        {
            var msg = incoming[i];
            var id = string.IsNullOrWhiteSpace(msg.Id) ? (i + 1).ToString() : msg.Id;
            if (!seen.Add(id)) continue;
            var task = known.GetValueOrDefault(id) ?? new ConversationWorkflowTask(id);
            task.Title = msg.Title;
            task.Status = string.IsNullOrWhiteSpace(msg.Status) ? "pending" : msg.Status;
            task.ActiveForm = NullIfEmpty(msg.ActiveForm);
            task.Owner = NullIfEmpty(msg.Owner);
            var blockedBy = msg.BlockedBy ?? [];
            if (!task.BlockedBy.SequenceEqual(blockedBy)) task.BlockedBy = [.. blockedBy];
            next.Add(task);
        }
        Sync(target, next);
    }

    private static void ApplyQueuedPrompts(ObservableCollection<ConversationQueuedPrompt> target, IReadOnlyList<AcpQueuedPromptMessage> incoming)
    {
        if (incoming.Count == 0)
        {
            if (target.Count > 0) target.Clear();
            return;
        }
        var known = target.GroupBy(q => q.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        List<ConversationQueuedPrompt> next = [with(capacity: incoming.Count)];
        HashSet<string> seen = [with(StringComparer.Ordinal)];
        for (var i = 0; i < incoming.Count; i++)
        {
            var msg = incoming[i];
            var id = string.IsNullOrWhiteSpace(msg.Id) ? $"q{i + 1}" : msg.Id;
            if (!seen.Add(id)) continue;
            var item = known.GetValueOrDefault(id) ?? new ConversationQueuedPrompt(id);
            item.Text = msg.Text ?? "";
            var attachments = msg.Attachments ?? [];
            if (!item.Attachments.SequenceEqual(attachments)) item.Attachments = [.. attachments];
            next.Add(item);
        }
        for (var i = 0; i < next.Count; i++)
        {
            next[i].Position = i + 1;
            next[i].CanMoveUp = i > 0;
            next[i].CanMoveDown = i < next.Count - 1;
        }
        Sync(target, next);
    }

    // Older hosts only send per-turn Plan entries; mirror the latest non-empty Plan so the task tray still works.
    private static void SyncFallbackTasks(RemoteConversation target)
    {
        ConversationAssistantEntry? latest = null;
        for (var i = target.Entries.Count - 1; i >= 0; i--)
        {
            if (target.Entries[i] is ConversationAssistantEntry { HasPlan: true } assistant)
            {
                latest = assistant;
                break;
            }
        }
        if (latest is null)
        {
            if (target.Tasks.Count > 0) target.Tasks.Clear();
            return;
        }
        List<AcpWorkflowTaskMessage> mapped = [with(capacity: latest.Plan.Count)];
        for (var i = 0; i < latest.Plan.Count; i++)
        {
            mapped.Add(new AcpWorkflowTaskMessage
            {
                Id = (i + 1).ToString(),
                Title = latest.Plan[i].Content,
                Status = latest.Plan[i].Status,
            });
        }
        ApplyTasks(target.Tasks, mapped);
    }

    // ---- helpers ----

    private static int IndexOf(ObservableCollection<ConversationEntry> entries, string id)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Id == id) return i;
        }
        return -1;
    }

    /// <summary>Makes a collection hold the target's objects in the target's order with as few changes as it takes (a page keeps its rows).</summary>
    internal static void Sync<T>(ObservableCollection<T> collection, IReadOnlyList<T> target) where T : class
    {
        for (var i = 0; i < target.Count; i++)
        {
            if (i < collection.Count && ReferenceEquals(collection[i], target[i])) continue;
            var at = -1;
            for (var j = i + 1; j < collection.Count; j++)
            {
                if (ReferenceEquals(collection[j], target[i]))
                {
                    at = j;
                    break;
                }
            }
            if (at >= 0) collection.Move(at, i);
            else collection.Insert(i, target[i]);
        }
        while (collection.Count > target.Count) collection.RemoveAt(collection.Count - 1);
    }

    // Hosts write their lines in English; the ones known here are shown in the phone's language.
    private static string? StatusLine(string? text) => text == AcpStatusLines.ContinuedOnDesktop
        ? MobileLangResources.Get(MobileLangResourceKind.ConversationContinuedOnComputer)
        : NullIfEmpty(text);

    private static string? NullIfEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;
}

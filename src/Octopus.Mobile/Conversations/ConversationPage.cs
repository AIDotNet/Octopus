using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.App.Common.Mentions;
using Octopus.Mobile.Common;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Voice;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Conversations;

/// <summary>
/// Mobile AI conversation stream:
/// - Renders assistant turns via <see cref="AwA.Arc.Markdown"/> + <see cref="StreamMark.Mermaid.MermaidPlugin"/>.
/// - Displays collapsible tool steps and inline approval cards with #410-safe 2-column action buttons.
/// - Composer supports <c>@</c> mention autocomplete (<see cref="MentionText"/>), <c>/</c> slash commands
///   (<see cref="SlashCommandText"/>), quoted excerpts (<see cref="QuoteText"/>), and hold-to-talk voice bar.
/// </summary>
public sealed class ConversationPage : Component
{
    private static readonly string[] BuiltInSlashCommands = ["/plan", "/compact", "/review", "/test", "/diff"];

    private string _draft = string.Empty;
    private string? _stagedQuote;
    private bool _voiceMode;
    private bool _stepsExpanded = true;
    private readonly List<MentionToken> _mentions = [];

    public required RemoteSession Session { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public MobileVoiceService? Voice { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    public string Draft
    {
        get => _draft;
        set
        {
            _draft = value ?? string.Empty;
            if (IsMounted) Invalidate();
        }
    }

    public bool IsVoiceMode
    {
        get => _voiceMode;
        set
        {
            _voiceMode = value;
            if (IsMounted) Invalidate();
        }
    }

    public IReadOnlyList<string> ActiveAutocompleteSuggestions => ComputeSuggestions();

    protected override void OnMount()
    {
        Workspace?.Changed += OnChanged;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
        MobileLangResources.LanguageChanged += OnLanguageChanged;
    }

    protected override void OnUnmount()
    {
        Workspace?.Changed -= OnChanged;
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
        MobileLangResources.LanguageChanged -= OnLanguageChanged;
    }

    private void OnChanged() { if (IsMounted) Invalidate(); }
    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }
    private void OnLanguageChanged(object? sender, string language) { if (IsMounted) Invalidate(); }

    public void StageQuote(string selection)
    {
        var normalized = QuoteText.Normalize(selection);
        _stagedQuote = normalized.Length > 0 ? normalized : null;
        if (IsMounted) Invalidate();
    }

    public void ApplySuggestion(string suggestion)
    {
        var spans = MentionText.Scan(_draft, _mentions);
        if (SlashCommandText.FindQuery(_draft, _draft.Length, spans) is { } slash)
        {
            var (text, _) = SlashCommandText.ApplyInsertion(_draft, _draft.Length, slash, suggestion);
            _draft = text;
        }
        else if (MentionText.FindQuery(_draft, _draft.Length, spans) is { } mention)
        {
            var tokenText = suggestion.StartsWith('@') ? suggestion : "@" + suggestion;
            var token = new MentionToken("agent", suggestion.TrimStart('@').ToLowerInvariant(), tokenText);
            _mentions.Add(token);
            _draft = _draft[..mention.Start] + tokenText + " " + _draft[mention.End..];
        }
        else
        {
            _draft = string.IsNullOrEmpty(_draft) ? suggestion + " " : _draft + " " + suggestion + " ";
        }
        if (IsMounted) Invalidate();
    }

    public void SendDraft()
    {
        var body = _draft.Trim();
        if (body.Length == 0 && string.IsNullOrEmpty(_stagedQuote)) return;

        var composed = string.IsNullOrEmpty(_stagedQuote)
            ? body
            : $"> {_stagedQuote.Replace("\n", "\n> ", StringComparison.Ordinal)}\n\n{body}";

        var workspace = Workspace ?? MobileHost.Workspace;
        _ = workspace.SendConversationMessageAsync(Session, composed);
        _draft = string.Empty;
        _stagedQuote = null;
        _mentions.Clear();
        if (IsMounted) Invalidate();
    }

    protected override Node Build()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var voice = Voice ?? MobileHost.Voice;
        var entries = workspace.GetConversationEntries(Session);

        var timelineNodes = new List<Node>();
        if (entries.Count == 0)
        {
            timelineNodes.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.ConversationEmpty)) { Class = "mob-card-muted" }],
            });
        }
        else
        {
            foreach (var entry in entries)
            {
                timelineNodes.Add(BuildEntry(workspace, entry));
            }
        }

        var footerNodes = new List<Node>();

        if (!string.IsNullOrEmpty(_stagedQuote))
        {
            footerNodes.Add(new Div
            {
                Class = "mob-step-row",
                Children =
                [
                    new Text($"> {_stagedQuote}") { Class = "mob-col" },
                    new IconButton
                    {
                        Icon = ArcIcons.X,
                        Variant = IconButtonVariant.Plain,
                        AriaLabel = MobileLangResources.Get(MobileLangResourceKind.Cancel),
                        OnClick = ev =>
                        {
                            _stagedQuote = null;
                            if (IsMounted) Invalidate();
                        },
                    },
                ],
            });
        }

        var suggestions = ComputeSuggestions();
        if (suggestions.Count > 0)
        {
            var items = new List<Node>();
            foreach (var suggestion in suggestions)
            {
                var captured = suggestion;
                items.Add(new MobileButton
                {
                    Label = captured,
                    Variant = MobileButtonVariant.Plain,
                    FullWidth = true,
                    Class = "mob-btn-stretch",
                    OnClick = _ => ApplySuggestion(captured),
                });
            }
            var ac = new Div { Class = "mob-autocomplete", Children = [.. items] };
            ac.Attributes["data-testid"] = "conversation-autocomplete";
            footerNodes.Add(ac);
        }

        if (_voiceMode)
        {
            var listening = voice.State == VoiceCaptureState.Listening;
            var voiceLabel = listening
                ? (string.IsNullOrWhiteSpace(voice.PartialTranscript)
                    ? MobileLangResources.Get(MobileLangResourceKind.VoiceListening)
                    : voice.PartialTranscript)
                : MobileLangResources.Get(MobileLangResourceKind.VoiceHoldToTalk);

            footerNodes.Add(new Div
            {
                Class = "mob-composer-row",
                Children =
                [
                    new IconButton
                    {
                        Icon = ArcIcons.Keyboard,
                        Variant = IconButtonVariant.Tinted,
                        AriaLabel = MobileLangResources.Get(MobileLangResourceKind.VoiceSwitchToKeyboard),
                        OnClick = ev =>
                        {
                            _voiceMode = false;
                            if (IsMounted) Invalidate();
                        },
                    },
                    new Div
                    {
                        Class = "mob-col",
                        Children =
                        [
                            new MobileButton
                            {
                                Label = voiceLabel,
                                Icon = ArcIcons.Mic,
                                Variant = listening ? MobileButtonVariant.Filled : MobileButtonVariant.Tinted,
                                FullWidth = true,
                                Class = "mob-btn-stretch",
                                OnClick = _ => ToggleHoldToTalk(voice),
                            },
                        ],
                    },
                ],
            });
        }
        else
        {
            footerNodes.Add(new Div
            {
                Class = "mob-composer-row",
                Children =
                [
                    new IconButton
                    {
                        Icon = ArcIcons.Mic,
                        Variant = IconButtonVariant.Plain,
                        AriaLabel = MobileLangResources.Get(MobileLangResourceKind.VoiceSwitchToVoice),
                        OnClick = ev =>
                        {
                            _voiceMode = true;
                            if (IsMounted) Invalidate();
                        },
                    },
                    new Div
                    {
                        Class = "mob-col",
                        Children =
                        [
                            new TextField
                            {
                                Placeholder = MobileLangResources.Get(MobileLangResourceKind.ConversationPlaceholder),
                                Value = _draft,
                                ValueChanged = v =>
                                {
                                    _draft = v;
                                    if (IsMounted) Invalidate();
                                },
                                OnSubmit = _ => SendDraft(),
                            },
                        ],
                    },
                    new IconButton
                    {
                        Icon = ArcIcons.ArrowUp,
                        Variant = IconButtonVariant.Filled,
                        AriaLabel = MobileLangResources.Get(MobileLangResourceKind.Send),
                        OnClick = _ => SendDraft(),
                    },
                ],
            });
        }

        var composer = new Div { Class = "mob-composer", Children = [.. footerNodes] };
        composer.Attributes["data-testid"] = "conversation-composer";

        return new Page
        {
            Title = Session.Title,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            KeyboardSource = SafeArea?.KeyboardSource,
            Scrollable = true,
            Header = new Navbar
            {
                Title = Session.Title,
                Subtitle = $"{Session.Project.Name} · {Session.Subtitle ?? Session.AgentId}",
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
                Trailing = new Div
                {
                    Class = "mob-header-actions",
                    Children =
                    [
                        new IconButton
                        {
                            Icon = ArcIcons.Terminal,
                            Variant = IconButtonVariant.Plain,
                            AriaLabel = MobileLangResources.Get(MobileLangResourceKind.Terminal),
                            OnClick = _ => Navigator?.ShowTerminal(Session),
                        },
                        new IconButton
                        {
                            Icon = ArcIcons.Ellipsis,
                            Variant = IconButtonVariant.Plain,
                            AriaLabel = MobileLangResources.Get(MobileLangResourceKind.ConversationMode),
                            OnClick = _ => Navigator?.ShowSessionDetails(Session),
                        },
                    ],
                },
            },
            Footer = composer,
            Children = [new Div { Class = "mob-body", Children = [.. timelineNodes] }],
        };
    }

    private Node BuildEntry(IRemoteWorkspace workspace, ConversationEntry entry)
    {
        if (entry.IsUser)
        {
            return new Div
            {
                Class = "mob-user-bubble",
                Children = [new Text(entry.Markdown)],
            };
        }

        var parts = new List<Node>();

        if (entry.Steps is { Count: > 0 })
        {
            parts.Add(new MobileButton
            {
                Label = $"{MobileLangResources.Get(MobileLangResourceKind.ConversationWorkArea)} ({entry.Steps.Count})",
                Variant = MobileButtonVariant.Plain,
                OnClick = ev =>
                {
                    _stepsExpanded = !_stepsExpanded;
                    if (IsMounted) Invalidate();
                },
            });

            if (_stepsExpanded)
            {
                foreach (var step in entry.Steps)
                {
                    parts.Add(new Div
                    {
                        Class = "mob-step-row",
                        Children =
                        [
                            new Text(step.Verb) { Style = "font-weight: 600;" },
                            new Text(step.Target) { Style = "font-family: var(--arc-font-mono);" },
                        ],
                    });
                }
            }
        }

        parts.Add(MobileMarkdownRenderer.Build(entry.Markdown));

        if (entry.Approval is { } approval)
        {
            if (approval.IsResolved)
            {
                parts.Add(new Div
                {
                    Class = "mob-step-row",
                    Children =
                    [
                        new Text($"{MobileLangResources.Get(MobileLangResourceKind.ConversationResolved)}: {approval.Resolution}"),
                    ],
                });
            }
            else
            {
                var approvalCard = new Div
                {
                    Class = "mob-perm-strip",
                    Children =
                    [
                        new Text(approval.Title) { Class = "mob-card-title" },
                        new Div { Class = "mob-code-view", Children = [new Text(approval.CommandSummary)] },
                        ActivityTabView.BuildTwoColumnActionButtons(
                            leftId: $"conv-deny-{approval.Id}",
                            leftLabel: MobileLangResources.Get(MobileLangResourceKind.Cancel),
                            leftVariant: MobileButtonVariant.Tinted,
                            leftDestructive: true,
                            leftClick: () => _ = workspace.ResolveApprovalAsync(approval, allow: false),
                            rightId: $"conv-allow-{approval.Id}",
                            rightLabel: MobileLangResources.Get(MobileLangResourceKind.ConversationSubmit),
                            rightVariant: MobileButtonVariant.Filled,
                            rightDestructive: false,
                            rightClick: () => _ = workspace.ResolveApprovalAsync(approval, allow: true)),
                    ],
                };
                approvalCard.Attributes["data-testid"] = $"conv-approval-{approval.Id}";
                parts.Add(approvalCard);
            }
        }

        return new Div { Class = "mob-assistant-block", Children = [.. parts] };
    }

    private IReadOnlyList<string> ComputeSuggestions()
    {
        if (string.IsNullOrEmpty(_draft)) return [];
        var spans = MentionText.Scan(_draft, _mentions);

        if (SlashCommandText.FindQuery(_draft, _draft.Length, spans) is { } slash)
        {
            return BuiltInSlashCommands
                .Where(c => c[1..].StartsWith(slash.Query, StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }

        if (MentionText.FindQuery(_draft, _draft.Length, spans) is { } mention)
        {
            var candidates = Session.Project.Host.Agents.Select(static a => "@" + a.Name)
                .Concat(Session.Project.Sessions.Select(static s => "@" + s.Title))
                .Distinct(StringComparer.OrdinalIgnoreCase);

            return candidates
                .Where(c => c[1..].Contains(mention.Query, StringComparison.OrdinalIgnoreCase))
                .Take(5)
                .ToArray();
        }

        return [];
    }

    private void ToggleHoldToTalk(MobileVoiceService voice)
    {
        if (voice.State == VoiceCaptureState.Listening)
        {
            var text = voice.FinishHoldToTalkAsync().GetAwaiter().GetResult();
            if (!string.IsNullOrWhiteSpace(text))
            {
                _draft = string.IsNullOrEmpty(_draft) ? text : _draft + " " + text;
            }
            if (IsMounted) Invalidate();
        }
        else
        {
            voice.BeginHoldToTalk();
            if (IsMounted) Invalidate();
        }
    }
}

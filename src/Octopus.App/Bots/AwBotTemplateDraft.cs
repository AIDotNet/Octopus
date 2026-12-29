using Octopus.App.Localization;
using Octopus.Core.Bots;
using static Octopus.App.Bots.AwBotUiHelpers;

namespace Octopus.App.Bots;

internal sealed record AwBotTemplateDraft
{
    public required BotTemplateDefinition Template { get; init; }
    public required string Name { get; init; }
    public required string Soul { get; init; }
    public required string Color { get; init; }
    public required string Icon { get; init; }
    public string Image { get; init; } = "";
    public string Permission { get; init; } = BotGroupPermissionModes.ReadOnly;
    public IReadOnlyList<string> SelectedConnectors { get; init; } = [];
    public bool NeedsConnectorSignIn => SelectedConnectors.Any(id => BotCatalog.FindConnectorApp(id)?.AuthMode is "oauth" or "bearer");
    public bool Scheduled { get; init; }
    public bool LookAround { get; init; }
    public int LookAroundIntervalHours { get; init; } = BotDefinition.DefaultLookAroundIntervalHours;
    public bool MaintainMemory { get; init; }
    public int TaskCount => (Scheduled ? 1 : 0) + (LookAround ? 1 : 0) + (MaintainMemory ? 1 : 0);
    public required string TaskTitle { get; init; }
    public required string Prompt { get; init; }
    public required AwBotTaskTiming Timing { get; init; }
    public string Cron => Timing.Cron;

    public static AwBotTemplateDraft Create(BotTemplateDefinition template, bool isZh)
    {
        var avatar = BotAvatarSpec.ForTemplate(template.Id, template.Color);
        var task = template.Automation;
        return new()
        {
            Template = template,
            Name = isZh ? template.DefaultName : template.EnglishName,
            Soul = isZh ? template.DefaultSoulZh : template.DefaultSoulEn,
            Color = avatar.ColorHex,
            Icon = avatar.FormatIcon(),
            Permission = task is null ? "same_as_chat" : BotGroupPermissionModes.ReadOnly,
            TaskTitle = (isZh ? task?.TitleZh : task?.TitleEn) ?? "",
            Prompt = (isZh ? task?.PromptZh : task?.PromptEn) ?? "",
            Timing = AwBotTaskTiming.FromCron(task?.Cron ?? "0 9 * * 1-5"),
        };
    }

    public AwBotTemplateDraft ToggleConnector(string id)
    {
        if (Template.Automation?.ConnectorIds.Contains(id, StringComparer.Ordinal) != true) return this;
        return this with
        {
            SelectedConnectors = SelectedConnectors.Contains(id, StringComparer.Ordinal)
                ? [.. SelectedConnectors.Where(item => item != id)]
                : [.. SelectedConnectors, id],
        };
    }

    public DateTimeOffset? NextRun(TimeProvider clock) => Timing.NextRun(clock);

    public string? ValidationError(TimeProvider clock)
    {
        if (!Scheduled) return null;
        if (Timing.ValidationError(clock) is { } error) return error;
        return string.IsNullOrWhiteSpace(Prompt) ? L(AppLangResourceKind.BotStarterMissingPrompt) : null;
    }

    public BotStarterSetup? BuildStarter() =>
        !Scheduled && SelectedConnectors.Count == 0 ? null :
            new(SelectedConnectors, Scheduled ? new BotStarterTask(TaskTitle, Cron, Prompt) : null);

    public static BotTemplateAutomation? SuggestTask(BotDefinition bot)
    {
        if (IsRemote(bot) || BotCatalog.FindTemplate(bot.TemplateId).Automation is not { } task) return null;
        return bot.Schedules.Any(s => !s.IsCompleted && !s.IsBuiltIn
            && (s.Title == task.TitleZh || s.Title == task.TitleEn || s.Prompt == task.PromptZh || s.Prompt == task.PromptEn))
            ? null : task;
    }

    public static BotDefinition CreatePreview(NewBotRequest request, TimeProvider clock)
    {
        var home = new BotChat { Kind = BotChatKind.Home, Title = L(AppLangResourceKind.BotRightTabHome), Status = BotChatStatus.Idle };
        var bot = new BotDefinition
        {
            Name = request.Name,
            Slug = request.Name.ToLowerInvariant().Replace(' ', '-'),
            AgentId = request.AgentId,
            HostDeviceKey = request.HostDeviceKey,
            BackendRef = request.BackendRef,
            Model = request.Model,
            WorkingDirectory = request.WorkingDirectory,
            Color = request.Color,
            Icon = request.Icon,
            Image = request.Image,
            Soul = request.Soul,
            TemplateId = request.TemplateId,
            PermissionMode = request.PermissionMode ?? "same_as_chat",
            LookAroundEnabled = request.LookAroundEnabled,
            LookAroundIntervalHours = request.LookAroundIntervalHours,
            TidyUpMemoryEnabled = request.TidyUpMemoryEnabled,
            HomeChatId = home.Id,
            ActiveChatId = home.Id,
            Chats = [home],
        };
        request.Starter?.ApplyToNewBot(bot, clock);
        return bot;
    }
}

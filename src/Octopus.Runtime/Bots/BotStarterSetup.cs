using Octopus.Core.Bots;

namespace Octopus.App.Bots;

// Only explicit selections belong here. A template id alone must never grant access or schedule work.
public sealed record BotStarterSetup(IReadOnlyList<string> ConnectorIds, BotStarterTask? Task)
{
    public void ApplyToNewBot(BotDefinition bot, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(bot);
        ArgumentNullException.ThrowIfNull(clock);
        var template = BotCatalog.FindTemplate(bot.TemplateId);
        var now = clock.GetUtcNow();
        var connectors = new List<BotConnectorBinding>();
        foreach (var id in ConnectorIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (template.Automation?.ConnectorIds.Contains(id, StringComparer.OrdinalIgnoreCase) != true
                || BotCatalog.FindConnectorApp(id) is not { } app)
            {
                throw new ArgumentException("Unknown connector for this template.", nameof(bot));
            }

            connectors.Add(CreateBinding(app, now));
        }

        if (Task is { } task)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(task.Prompt);
            var schedule = new BotSchedule
            {
                Title = string.IsNullOrWhiteSpace(task.Title) ? null : task.Title.Trim(),
                Prompt = task.Prompt.Trim(),
                Cron = task.Cron.Trim(),
                CreatedBy = "user",
                CreatedAt = now,
            };
            schedule.NextRunAt = BotScheduler.ComputeNext(schedule, now, clock.LocalTimeZone)
                ?? throw new ArgumentException("A recurring task needs a cron expression with a future occurrence.", nameof(bot));
            bot.Schedules.Add(schedule);
        }

        bot.Connectors.AddRange(connectors);
    }

    internal static BotConnectorBinding CreateBinding(ConnectorAppDefinition app, DateTimeOffset now) => new()
    {
        AppId = app.Id,
        DisplayName = app.Name,
        Category = app.CategoryId,
        Description = app.DescriptionZh,
        Url = BotCatalog.ResolveMcpUrl(app),
        Transport = app.Transport,
        AuthMode = app.AuthMode,
        VariableValue = app.UrlVariable?.DefaultValue,
        Enabled = true,
        ConnectedAt = now,
    };
}

public sealed record BotStarterTask(string Title, string Cron, string Prompt);

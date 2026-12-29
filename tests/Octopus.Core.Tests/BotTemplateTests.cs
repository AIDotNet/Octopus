using Octopus.Core.Bots;
using Xunit;

namespace Octopus.Core.Tests;

public sealed class BotTemplateTests
{
    [Fact]
    public void Starter_roles_have_distinct_avatars_bilingual_briefs_and_usable_recommendations()
    {
        Assert.Equal(["blank", "pr", "ci", "daily", "product", "architecture", "qa", "research"], BotCatalog.Templates.Select(t => t.Id));
        Assert.Null(BotCatalog.FindTemplate(null).Automation);
        Assert.Equal("blank", BotCatalog.FindTemplate("unknown").Id);
        var icons = new HashSet<string>(StringComparer.Ordinal);
        foreach (var role in BotCatalog.Templates.Skip(1))
        {
            Assert.Equal(4, role.DefaultSoulZh.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
            Assert.Equal(4, role.DefaultSoulEn.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
            var avatar = BotAvatarSpec.ForTemplate(role.Id);
            Assert.Equal(role.Color, avatar.ColorHex);
            Assert.True(icons.Add(avatar.FormatIcon()));
            var task = role.Automation;
            Assert.NotNull(task);
            Assert.False(string.IsNullOrWhiteSpace(task.PromptZh));
            Assert.False(string.IsNullOrWhiteSpace(task.PromptEn));
            Assert.True(CronExpression.TryParse(task.Cron, out var expression));
            Assert.NotNull(expression);
            Assert.NotNull(expression.Next(DateTimeOffset.UnixEpoch, TimeZoneInfo.Utc));
            Assert.NotEmpty(task.ConnectorIds);
            foreach (var id in task.ConnectorIds)
            {
                var app = BotCatalog.FindConnectorApp(id);
                Assert.NotNull(app);
                Assert.True(Uri.TryCreate(BotCatalog.ResolveMcpUrl(app), UriKind.Absolute, out var uri));
                Assert.Equal(Uri.UriSchemeHttps, uri.Scheme);
            }
        }
    }
}

using Avalonia.Media.Imaging;
using Octopus.Core.Bots;

namespace Octopus.App.Bots.Groups;

/// <summary>A group-owner-relative Bot identity plus presentation and reachability for the original member picker.</summary>
public sealed record BotGroupBotOption(
    BotDefinition Bot,
    string HostName,
    bool CanSelect = true,
    string? UnavailableReason = null,
    Bitmap? AvatarImage = null,
    string? AgentName = null);

public sealed class BotGroupSelectionOptions
{
    private readonly HashSet<string> _existing;
    public BotGroupSelectionOptions(IReadOnlyList<BotGroupBotOption> members, BotGroupDefinition? existingGroup = null)
    {
        _existing = existingGroup?.Members.Select(m => m.BotId).ToHashSet(StringComparer.Ordinal) ?? [];
        var rows = members.DistinctBy(m => m.Bot.Id, StringComparer.Ordinal).ToList();
        foreach (var member in existingGroup?.Members ?? [])
        {
            if (rows.Any(m => m.Bot.Id == member.BotId)) continue;
            var source = member.Source;
            var bot = source is null
                ? new BotDefinition { Id = member.BotId, Name = member.BotId, Color = "#9CA3AF", AgentId = "" }
                : FromReference(source);
            rows.Add(new(bot, string.IsNullOrWhiteSpace(source?.HostId) ? "群聊所在主机" : source.HostId,
                CanSelect: false, UnavailableReason: "现有成员暂不可用；可以保留或移除"));
        }
        Members = rows;
    }

    public IReadOnlyList<BotGroupBotOption> Members { get; }
    public IReadOnlyList<BotDefinition> Bots => Members.Select(m => m.Bot).ToArray();
    public bool IsExistingMember(string key) => _existing.Contains(key);

    public IReadOnlyList<BotGroupMemberReference> BuildReferences(IEnumerable<string> selectedKeys)
    {
        var references = new List<BotGroupMemberReference>();
        foreach (var key in selectedKeys.Distinct(StringComparer.Ordinal))
        {
            var option = Members.FirstOrDefault(m => m.Bot.Id == key)
                ?? throw new InvalidOperationException("所选群成员已不可用，请重新打开成员选择。");
            if (!option.CanSelect && !_existing.Contains(key)) throw new InvalidOperationException(option.UnavailableReason ?? "所选 Bot 暂时无法加入群聊。");
            var bot = option.Bot;
            var remote = BotGroupMemberIdentity.TryParse(key, out var hostId, out var botId);
            references.Add(new BotGroupMemberReference
            {
                HostId = remote ? hostId : null,
                BotId = remote ? botId : key,
                BotName = bot.Name,
                BotColor = bot.Color,
                BotIcon = bot.Icon,
                BotImage = bot.Image,
                AgentId = bot.AgentId,
            });
        }
        return references;
    }

    public static BotDefinition FromReference(BotGroupMemberReference source) => new()
    {
        Id = source.MemberId,
        Name = source.BotName,
        Color = source.BotColor,
        Icon = source.BotIcon,
        Image = source.BotImage,
        AgentId = source.AgentId,
        HostDeviceKey = string.IsNullOrWhiteSpace(source.HostId) ? "local" : "remote:" + source.HostId,
    };
}

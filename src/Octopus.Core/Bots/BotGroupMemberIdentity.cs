using System.Text;
using System.Text.Json.Serialization;

namespace Octopus.Core.Bots;

/// <summary>A Bot's stable source identity and display snapshot, independent of the computer viewing a group.</summary>
public sealed class BotGroupMemberReference
{
    /// <summary>Null means the computer that owns the group; otherwise the paired device's stable identity.</summary>
    public string? HostId { get; set; }
    public string BotId { get; set; } = "";
    public string BotName { get; set; } = "";
    public string BotColor { get; set; } = "#5b5bd6";
    public string? BotIcon { get; set; }
    public string? BotImage { get; set; }
    public string AgentId { get; set; } = "claude";

    [JsonIgnore]
    public string MemberId => BotGroupMemberIdentity.Create(HostId, BotId);

    public BotGroupMemberReference Clone() => new()
    {
        HostId = HostId,
        BotId = BotId,
        BotName = BotName,
        BotColor = BotColor,
        BotIcon = BotIcon,
        BotImage = BotImage,
        AgentId = AgentId,
    };
}

/// <summary>Existing owner-local ids remain unchanged; remote ids encode both host and source Bot without delimiter collisions.</summary>
public static class BotGroupMemberIdentity
{
    private const string Prefix = "remote:";

    public static string Create(string? hostId, string botId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(botId);
        return string.IsNullOrWhiteSpace(hostId) ? botId : Prefix + Encode(hostId) + ":" + Encode(botId);
    }

    public static bool TryParse(string memberId, out string hostId, out string botId)
    {
        hostId = botId = "";
        if (!memberId.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var parts = memberId[Prefix.Length..].Split(':');
        if (parts.Length != 2) return false;
        try
        {
            hostId = Decode(parts[0]);
            botId = Decode(parts[1]);
            return !string.IsNullOrWhiteSpace(hostId) && !string.IsNullOrWhiteSpace(botId)
                && string.Equals(Create(hostId, botId), memberId, StringComparison.Ordinal);
        }
        catch (FormatException) { return false; }
    }

    private static string Encode(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string Decode(string value)
    {
        var base64 = value.Replace('-', '+').Replace('_', '/');
        return Encoding.UTF8.GetString(Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '=')));
    }
}

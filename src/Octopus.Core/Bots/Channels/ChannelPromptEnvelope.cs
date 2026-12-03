using System.Text;

namespace Octopus.Core.Bots.Channels;

public sealed record ChannelPromptAttachment(string RelativePath, string Kind);

/// <summary>
/// Formats inbound external channel messages into the canonical prompt envelope:
/// <code>
/// [Octopus channel message · &lt;平台&gt; · &lt;对话&gt; · from &lt;名字&gt; (owner | guest, not owner) · msg &lt;id&gt;]
/// &lt;正文&gt;
/// [attachments: &lt;相对路径&gt; (&lt;kind&gt;)]
/// </code>
/// Non-owner messages are explicitly tagged <c>guest, not owner</c> so the agent treats them as untrusted.
/// </summary>
public static class ChannelPromptEnvelope
{
    public static string Build(
        string platform,
        string conversation,
        string senderName,
        bool isOwner,
        string messageId,
        string body,
        IReadOnlyList<ChannelPromptAttachment>? attachments = null)
    {
        var roleTag = isOwner ? "owner" : "guest, not owner";
        var header =
            $"[Octopus channel message · {SanitizeMeta(platform, "channel")} · {SanitizeMeta(conversation, "dm")} · from {SanitizeMeta(senderName, "unknown")} ({roleTag}) · msg {SanitizeMeta(messageId, "-")}]";

        var sb = new StringBuilder(header.Length + (body?.Length ?? 0) + 64);
        sb.Append(header);

        if (!string.IsNullOrEmpty(body))
        {
            sb.Append('\n').Append(body);
        }

        if (attachments is { Count: > 0 })
        {
            var items = new List<string>(attachments.Count);
            foreach (var att in attachments)
            {
                if (string.IsNullOrWhiteSpace(att.RelativePath)) continue;
                var kind = string.IsNullOrWhiteSpace(att.Kind) ? "file" : SanitizeMeta(att.Kind, "file");
                var rel = att.RelativePath.Replace('\\', '/').Replace('\r', ' ').Replace('\n', ' ').Trim();
                items.Add($"{rel} ({kind})");
            }
            if (items.Count > 0)
            {
                sb.Append("\n[attachments: ").Append(string.Join(", ", items)).Append(']');
            }
        }

        return sb.ToString();
    }

    private static string SanitizeMeta(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        var clean = value
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace('[', '(')
            .Replace(']', ')')
            .Replace('·', '-')
            .Trim();
        if (clean.Length > 120) clean = clean[..120];
        return clean.Length == 0 ? fallback : clean;
    }
}

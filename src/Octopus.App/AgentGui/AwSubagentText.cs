using Octopus.App.Localization;

namespace Octopus.App.AgentGui;

/// <summary>The localized parts of <see cref="AwSubagentActivityItem"/>, which itself is shared with hosts without a UI.</summary>
public static class AwSubagentText
{
    extension(AwSubagentActivityItem)
    {
        public static string FormatToolCount(int count) =>
            count > 0 ? AppLangResources.Format(AppLangResourceKind.SubagentToolCount, count) : string.Empty;
    }

    extension(AwSubagentActivityItem item)
    {
        public string ToolCountText => AwSubagentActivityItem.FormatToolCount(item.Steps.Count);

        public string MetaText(DateTimeOffset now) =>
            item.Steps.Count > 0 ? $"{item.ToolCountText} · {item.ElapsedText(now)}" : item.ElapsedText(now);
    }
}

using System.Text;
using Octopus.App.Common;
using Octopus.App.Files;
using StreamMark.Core.Model;
using StreamMark.Core.Parsing;

namespace Octopus.App.AgentGui;

/// <summary>Offer an explicit file-tab action for standalone pictures the local timeline cannot load automatically.</summary>
internal static class AwLocalImageLinks
{
    internal static string? ForDisplay(string text, MarkdownProfile profile, IReadOnlyList<string> roots, string label)
    {
        StringBuilder? result = null;
        var copied = 0;
        foreach (var block in MarkdownParser.Parse(text, profile))
        {
            // Use the same parser as the view. Code examples, escaped syntax and linked images are not actions.
            if (block is not ParagraphBlock { Content: var content } || content.Links.Length != 0
                || content.Objects is not [{ Kind: InlineObjectKind.Image } image]
                || content.Text.AsSpan().Trim() is not [InlineObject.Placeholder]
                || !TryGetTarget(image.Value, roots, out var target))
            {
                continue;
            }

            var source = text.AsSpan(block.Range.Start, block.Range.Length);
            var trimmed = source.Trim();
            if (!trimmed.StartsWith("![", StringComparison.Ordinal) || !trimmed.EndsWith(')'))
            {
                continue;
            }

            var start = block.Range.Start + source.Length - source.TrimStart().Length;
            result ??= new StringBuilder(text.Length);
            result.Append(text, copied, start - copied);
            var name = string.IsNullOrWhiteSpace(image.Alt) ? Path.GetFileName(target) : image.Alt;
            result.Append('[').Append(label).Append(" · ").Append(EscapeLabel(name)).Append("](<").Append(target).Append(">)");
            copied = start + trimmed.Length;
        }

        return result?.Append(text, copied, text.Length - copied).ToString();
    }

    private static string EscapeLabel(string label) => label.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("[", "\\[", StringComparison.Ordinal).Replace("]", "\\]", StringComparison.Ordinal)
        .Replace('<', '‹').Replace('>', '›').ReplaceLineEndings(" ");

    private static bool TryGetTarget(string url, IReadOnlyList<string> roots, out string target)
    {
        target = string.Empty;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsFile || uri.IsUnc || uri.Host.Length != 0
            || !Path.IsPathFullyQualified(uri.LocalPath) || AwFileKinds.Detect(uri.LocalPath) != AwFileKind.Image)
        {
            return false;
        }

        // Use a lexical check only. Never probe the filesystem in the render path or add a directory to the allowlist.
        var fileUri = url.StartsWith("file:", StringComparison.OrdinalIgnoreCase);
        var path = uri.LocalPath;
        if (AwMarkdownImages.IsUnderAllowedRoot(path, roots)
            || (!fileUri && path.Contains('%') && AwMarkdownImages.IsUnderAllowedRoot(Uri.UnescapeDataString(path), roots)))
        {
            return false;
        }

        // A file: URL is not a clickable scheme in chat. Use the workbench's regular local-path link handling.
        target = fileUri ? uri.AbsolutePath : url.Replace('\\', '/');
        return !target.StartsWith("//", StringComparison.Ordinal) && !target.AsSpan().ContainsAny("<>\r\n\0");
    }
}

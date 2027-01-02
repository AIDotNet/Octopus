using System.Text;
using Octopus.App.Common;
using Octopus.App.Files;
using StreamMark.AwAUI.Extensions;
using StreamMark.Core.Model;
using StreamMark.Core.Parsing;

namespace Octopus.App.AgentGui;

/// <summary>Offer an explicit file-tab action for standalone pictures the local timeline cannot load automatically.</summary>
internal sealed record AwLocalImageLinks(string Text, MarkdownServices Services)
{
    internal static AwLocalImageLinks? ForDisplay(string text, MarkdownServices services, string label)
    {
        StringBuilder? result = null;
        HashSet<string>? fileUrls = null;
        var copied = 0;
        foreach (var block in MarkdownParser.Parse(text, services.Profile))
        {
            // Use the same parser as the view. Code examples, escaped syntax and linked images are not actions.
            if (block is not ParagraphBlock { Content: var content } || content.Links.Length != 0
                || content.Objects is not [{ Kind: InlineObjectKind.Image } image]
                || content.Text.AsSpan().Trim() is not [InlineObject.Placeholder]
                || block.Range.Start < copied || block.Range.Length < 0 || block.Range.Start > text.Length - block.Range.Length)
            {
                continue;
            }

            var source = text.AsSpan(block.Range.Start, block.Range.Length);
            var trimmed = source.Trim();
            if (!trimmed.StartsWith("![", StringComparison.Ordinal) || !trimmed.EndsWith(')')
                || !TryGetTarget(image.Value, services.Images.Policy.AllowedFileRoots, out var target, out var fileName))
            {
                continue;
            }

            if (target.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                (fileUrls ??= new(StringComparer.Ordinal)).Add(target);
            }

            var start = block.Range.Start + source.Length - source.TrimStart().Length;
            result ??= new StringBuilder(text.Length);
            result.Append(text, copied, start - copied);
            var name = string.IsNullOrWhiteSpace(image.Alt) ? fileName : image.Alt;
            result.Append('[').Append(label).Append(" · ").Append(EscapeLabel(name)).Append("](<").Append(target).Append(">)");
            copied = start + trimmed.Length;
        }

        if (result is null)
        {
            return null;
        }

        var display = result.Append(text, copied, text.Length - copied).ToString();
        return new(display, fileUrls is null ? services : AwMarkdownImages.WithPreviewLinks(services, fileUrls));
    }

    private static string EscapeLabel(string label) => label.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("[", "\\[", StringComparison.Ordinal).Replace("]", "\\]", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal).Replace("*", "\\*", StringComparison.Ordinal)
        .Replace("`", "\\`", StringComparison.Ordinal).Replace('<', '‹').Replace('>', '›').ReplaceLineEndings(" ");

    private static bool TryGetTarget(string url, IReadOnlyList<string> roots, out string target, out string fileName)
    {
        target = fileName = string.Empty;
        // Strip URL suffixes before .NET interprets a bare absolute path as a filename containing '?' or '#'.
        if (url.AsSpan().IndexOfAny('?', '#') is >= 0 and var suffix)
        {
            url = url[..suffix];
        }

        // An explicit localhost authority otherwise becomes a UNC path even on Unix.
        const string localhost = "file://localhost/";
        if (url.StartsWith(localhost, StringComparison.OrdinalIgnoreCase))
        {
            url = "file:///" + url[localhost.Length..];
        }

        if (url is [_, ':', '/' or '\\', '/' or '\\', ..]
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsFile || uri.IsUnc || uri.Host.Length != 0)
        {
            return false;
        }

        // A raw path may have one level of URL escaping. A file URI has already been decoded by LocalPath.
        var fileUri = url.StartsWith("file:", StringComparison.OrdinalIgnoreCase);
        var path = fileUri ? uri.LocalPath : Uri.UnescapeDataString(url);
        if (!Path.IsPathFullyQualified(path) || path.StartsWith("//", StringComparison.Ordinal)
            || path.StartsWith(@"\\", StringComparison.Ordinal) || path.AsSpan().ContainsAny("<>\r\n\0"))
        {
            return false;
        }

        try
        {
            // Match the fetcher's lexical containment check without probing files or resolving symlinks during rendering.
            path = Path.GetFullPath(AwMarkdownImages.StripExtendedPathPrefix(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (AwFileKinds.Detect(path) != AwFileKind.Image || AwMarkdownImages.IsUnderAllowedRoot(path, roots))
        {
            return false;
        }

        fileName = Path.GetFileName(path);
        target = fileUri ? uri.AbsoluteUri : url.Replace(Path.DirectorySeparatorChar, '/');
        return !target.AsSpan().ContainsAny("<>\r\n\0");
    }
}

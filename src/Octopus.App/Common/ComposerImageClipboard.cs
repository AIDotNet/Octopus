using System.Text;

namespace Octopus.App.Common;

/// <summary>One picture attached to the composer, as it goes onto the clipboard: its MIME type, base64 payload and name.</summary>
public sealed record ComposerClipboardImage(string MimeType, string Base64, string Name);

/// <summary>
/// The dual-format clipboard payload for a composer that carries pictures: the selected text plus the pictures as data-URI
/// images, so a copy out of the composer reaches rich targets (Word, browsers, other chat apps) with its pictures (#325).
/// A target that only takes pictures still gets the first one as a bitmap, written by the caller.
/// </summary>
public static class ComposerImageClipboard
{
    /// <summary>Pictures bigger than this (decoded) are left out of the HTML: the clipboard would carry tens of megabytes.</summary>
    public const int MaxInlineBytes = 8 * 1024 * 1024;

    /// <summary>The plain text of the copy and its HTML fragment (paragraphs of text followed by the inline pictures).</summary>
    public static (string PlainText, string HtmlFragment) Build(string? text, IReadOnlyList<ComposerClipboardImage> images)
    {
        var plain = text ?? "";
        var html = new StringBuilder(plain.Length + images.Count * 256);
        var normalized = plain.Replace("\r\n", "\n").Replace('\r', '\n');
        foreach (var paragraph in normalized.Split("\n\n"))
        {
            html.Append("<p>").Append(EncodeWithBreaks(paragraph)).Append("</p>");
        }
        foreach (var image in images)
        {
            if (!CanInline(image)) continue;
            html.Append("<img src=\"data:")
                .Append(Encode(image.MimeType))
                .Append(";base64,")
                .Append(image.Base64)
                .Append("\" alt=\"")
                .Append(Encode(image.Name))
                .Append("\">");
        }
        // With no text and no picture small enough to inline the fragment would be empty; the text still goes out.
        return (plain, html.ToString());
    }

    /// <summary>True when the picture is an image and small enough to inline into the HTML.</summary>
    internal static bool CanInline(ComposerClipboardImage image)
    {
        if (string.IsNullOrEmpty(image.Base64) || !image.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        // base64 carries 3 bytes per 4 characters (padding aside).
        return image.Base64.Length * 3L / 4 <= MaxInlineBytes;
    }

    private static string EncodeWithBreaks(string text)
    {
        var builder = new StringBuilder(text.Length + 16);
        foreach (var ch in text)
        {
            if (ch == '\n') builder.Append("<br>");
            else builder.Append(Encode(ch.ToString()));
        }
        return builder.ToString();
    }

    private static string Encode(string text) => System.Net.WebUtility.HtmlEncode(text);
}

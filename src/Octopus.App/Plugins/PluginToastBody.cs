using System.Text;

namespace Octopus.App.Plugins;

internal readonly record struct FormattedPluginToast(
    bool IsLong,
    string ToastTitle,
    string ToastDescription,
    string DialogTitle,
    string DialogBody);

/// <summary>
/// Keeps a plugin notification's body (or a long <c>ui.toast</c> message) inside a toast. A toast has no height limit
/// of its own (Arc's stack measures it at infinite height), so a long message used to grow one card past the bottom of
/// the screen; text above the limit is shown as a short preview and the whole text is offered in a scrollable dialog
/// instead (#322).
/// </summary>
internal static class PluginToastBody
{
    /// <summary>Bodies longer than this many lines (or characters) do not fit a toast.</summary>
    internal const int MaxLines = 6;

    internal const int MaxChars = 320;

    internal const int MaxTitleLines = 2;

    internal const int MaxTitleChars = 120;

    /// <summary>True when the text needs the preview + dialog treatment rather than the whole text in the toast.</summary>
    internal static bool IsLong(string? body, int maxLines = MaxLines, int maxChars = MaxChars)
    {
        if (string.IsNullOrEmpty(body)) return false;
        if (body.Length > maxChars) return true;
        var lines = 0;
        foreach (var ch in body)
        {
            if (ch == '\n' && ++lines >= maxLines) return true;
        }
        return false;
    }

    /// <summary>The first <paramref name="maxLines"/> lines / <paramref name="maxChars"/> characters, with an ellipsis when cut.</summary>
    internal static string Preview(string? body, int maxLines = MaxLines, int maxChars = MaxChars)
    {
        if (string.IsNullOrEmpty(body)) return "";

        var builder = new StringBuilder(Math.Min(body.Length, maxChars + 1));
        var lines = 0;
        var cut = false;
        for (var i = 0; i < body.Length; i++)
        {
            var ch = body[i];
            if (ch == '\n' && ++lines >= maxLines)
            {
                cut = true;
                break;
            }
            if (builder.Length >= maxChars || (builder.Length == maxChars - 1 && char.IsHighSurrogate(ch)))
            {
                cut = true;
                break;
            }
            builder.Append(ch);
        }

        var preview = builder.ToString().TrimEnd();
        return cut ? preview + "…" : preview;
    }

    /// <summary>
    /// Formats a plugin toast/notification so neither a long <paramref name="description"/> (<c>notifications.show</c>)
    /// nor a long <paramref name="title"/> (<c>ui.toast</c>) can overflow the viewport.
    /// </summary>
    internal static FormattedPluginToast FormatToast(string title, string? description, string source)
    {
        if (string.IsNullOrEmpty(description))
        {
            if (IsLong(title))
            {
                return new FormattedPluginToast(
                    IsLong: true,
                    ToastTitle: source,
                    ToastDescription: Preview(title),
                    DialogTitle: source,
                    DialogBody: title);
            }

            return new FormattedPluginToast(
                IsLong: false,
                ToastTitle: title,
                ToastDescription: source,
                DialogTitle: title,
                DialogBody: title);
        }

        var bodyLong = IsLong(description);
        var titleLong = IsLong(title, MaxTitleLines, MaxTitleChars);
        if (!bodyLong && !titleLong)
        {
            return new FormattedPluginToast(
                IsLong: false,
                ToastTitle: title,
                ToastDescription: $"{description}\n{source}",
                DialogTitle: title,
                DialogBody: description);
        }

        var toastTitle = titleLong ? Preview(title, MaxTitleLines, MaxTitleChars) : title;
        var toastBody = bodyLong ? Preview(description) : description;
        var dialogBody = titleLong ? $"{title}\n\n{description}" : description;
        return new FormattedPluginToast(
            IsLong: true,
            ToastTitle: toastTitle,
            ToastDescription: $"{toastBody}\n{source}",
            DialogTitle: toastTitle,
            DialogBody: dialogBody);
    }
}

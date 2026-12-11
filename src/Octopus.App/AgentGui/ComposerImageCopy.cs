using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Octopus.App.Common;

namespace Octopus.App.AgentGui;

/// <summary>
/// Copies a composer's text together with its pictures. A composer is a text box, so its own copy/cut would drop the
/// picture attachments that live beside the text; this writes the selected (or whole) text and the pictures as one
/// clipboard payload so the composition can be pasted into another window with its pictures (#325).
/// </summary>
internal static class ComposerImageCopy
{
    /// <summary>True when the composer holds at least one picture that can go onto the clipboard.</summary>
    internal static bool HasImages(IEnumerable<AttachmentChipViewModel>? chips) =>
        chips?.Any(IsClipboardImage) == true;

    /// <summary>
    /// Writes text + pictures to <paramref name="clipboard"/>. When <paramref name="cut"/> is true the copied pictures are
    /// removed from the composer afterwards (and the selected text, which the text box would have removed itself).
    /// </summary>
    internal static async Task CopyAsync(
        TextBox input,
        IEnumerable<AttachmentChipViewModel> chips,
        IClipboard clipboard,
        bool cut)
    {
        var copied = chips.Where(IsClipboardImage).ToList();
        if (copied.Count == 0) return;

        var images = copied
            .Select(chip => new ComposerClipboardImage(
                chip.Attachment.MimeType ?? "image/png",
                chip.Attachment.Base64Data!,
                chip.Label))
            .ToList();

        // The selection wins when there is one; without it the whole composer text goes out with the pictures.
        var selection = input.SelectedText;
        var text = string.IsNullOrEmpty(selection) ? input.Text ?? "" : selection;
        var (plainText, html) = ComposerImageClipboard.Build(text, images);
        using var data = RichClipboardWriter.CreateDataTransfer(plainText, html);

        // A target that only takes pictures (a chat window) still gets the first one as a bitmap.
        Bitmap? bitmap = null;
        try
        {
            bitmap = new Bitmap(new MemoryStream(Convert.FromBase64String(images[0].Base64)));
        }
        catch (Exception e) when (e is FormatException or ArgumentException or NotSupportedException or IOException)
        {
            // Undecodable payload: the HTML data URI still carries the picture.
        }
        if (bitmap is not null) data.Items[0].SetBitmap(bitmap);
        try
        {
            await clipboard.SetDataAsync(data);
        }
        finally
        {
            bitmap?.Dispose();
        }

        if (!cut) return;
        foreach (var chip in copied) chip.RemoveChipCommand?.Execute(null);
        if (!string.IsNullOrEmpty(selection)) input.SelectedText = "";
    }

    private static bool IsClipboardImage(AttachmentChipViewModel chip) =>
        chip.Attachment.Kind == "image" && !string.IsNullOrEmpty(chip.Attachment.Base64Data);
}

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
    /// True when Cmd/Ctrl+C or Cmd/Ctrl+X should bundle the composer's image attachments with the text.
    /// Partial text selections stay with the native <see cref="TextBox"/> so copying or cutting a single word never
    /// deletes attached images or overwrites the clipboard with a bitmap.
    /// </summary>
    internal static bool ShouldInterceptCopyOrCut(string? fullText, string? selectedText, bool hasImages)
    {
        if (!hasImages) return false;
        if (string.IsNullOrEmpty(selectedText)) return true;
        return !string.IsNullOrEmpty(fullText) && selectedText.Length >= fullText.Length;
    }

    /// <summary>
    /// Writes text + pictures to <paramref name="clipboard"/>. When <paramref name="cut"/> is true and the clipboard
    /// write succeeds, the copied pictures and copied text are removed from the composer.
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
        var hasSelection = !string.IsNullOrEmpty(selection);
        var text = hasSelection ? selection : input.Text ?? "";
        var (plainText, html) = ComposerImageClipboard.Build(text, images);
        using var data = RichClipboardWriter.CreateDataTransfer(plainText, html);

        // A target that only takes pictures (a chat window) still gets the first inline-safe picture as a bitmap.
        Bitmap? bitmap = null;
        var firstInline = images.FirstOrDefault(ComposerImageClipboard.CanInline);
        if (firstInline is not null)
        {
            try
            {
                using var stream = new MemoryStream(Convert.FromBase64String(firstInline.Base64));
                bitmap = new Bitmap(stream);
            }
            catch (Exception e) when (e is FormatException or ArgumentException or NotSupportedException or IOException)
            {
                // Undecodable payload: the HTML data URI still carries the picture.
            }
        }
        if (bitmap is not null) data.Items[0].SetBitmap(bitmap);

        var written = false;
        try
        {
            await clipboard.SetDataAsync(data);
            written = true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.WriteLine($"[Octopus.AgentGui] Failed to write rich image clipboard payload: {ex.Message}");
        }
        finally
        {
            bitmap?.Dispose();
        }

        if (!cut || !written) return;
        foreach (var chip in copied) chip.RemoveChipCommand?.Execute(null);
        if (hasSelection)
        {
            input.SelectedText = "";
        }
        else if (!string.IsNullOrEmpty(input.Text))
        {
            input.Text = "";
        }
    }

    private static bool IsClipboardImage(AttachmentChipViewModel chip) =>
        chip.Attachment.Kind == "image" && !string.IsNullOrEmpty(chip.Attachment.Base64Data);
}

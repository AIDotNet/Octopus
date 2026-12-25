using AwAUI;
using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.AgentGui;
using Xunit;

namespace Octopus.App.Tests;

public sealed class PastedImageTests
{
    [Fact]
    public async Task Clipboard_png_is_saved_byte_for_byte_without_encoding_it_again()
    {
        using var session = AwTestApp.Fresh();
        using var mounted = session.MountNode(new AwAgentComposerView { State = new AwComposerState() }, new Size(720, 260));
        var clipboard = mounted.Root.Input.Clipboard!;
        var png = Png(8, 8);
        Assert.True(await clipboard.SetDataAsync("image/png", png));

        using var image = await AwPastedImages.ReadAsync(clipboard);

        Assert.NotNull(image);
        Assert.Null(image.Bitmap);
        var (path, saved) = AwPastedImages.Save(image);
        Assert.True(await saved.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.Equal(png, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        File.Delete(path);
    }

    [Fact]
    public void Interlaced_or_truncated_png_is_not_taken_as_is()
    {
        var png = Png(8, 8);
        Assert.True(AwPastedImages.IsSupportedPng(png));
        Assert.False(AwPastedImages.IsSupportedPng(png.AsSpan(0, 20)));
        png[28] = 1;
        Assert.False(AwPastedImages.IsSupportedPng(png));
    }

    [Fact]
    public void Pasting_a_large_image_attaches_it_before_its_file_is_written()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwComposerState { SupportsImageAttachments = true };
        var bitmap = Noise(1600, 1200);
        var composer = new AwAgentComposerView { State = state, ReadClipboardImageAsync = () => Task.FromResult<Bitmap?>(bitmap) };
        using var mounted = session.MountNode(composer, new Size(720, 260));
        session.PumpFrames(2);
        mounted.Root.FocusManager.Focus(Find(mounted.Root.RootElement, static e => e is InputElement)!);
        session.PumpFrames(1);

        mounted.Window.TypeKey(PhysicalKey.KeyV, OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control);

        // Encoding this takes far longer than the key press, so doing it on the UI thread would leave nothing to wait for.
        var chip = Assert.Single(state.Attachments);
        var saving = AwPastedImages.FindSave(chip.FullPath);
        Assert.NotNull(saving);
        Assert.Contains("#" + chip.Label, state.InputText, StringComparison.Ordinal);

        Assert.True(SpinWait.SpinUntil(() => saving.IsCompleted, TimeSpan.FromSeconds(100)));
        Assert.True(File.Exists(chip.FullPath));
        File.Delete(chip.FullPath!);
    }

    [Fact]
    public async Task Sending_waits_for_the_file_of_a_pasted_image()
    {
        using var written = new ManualResetEventSlim();
        var path = Path.Combine(Path.GetTempPath(), $"octopus-paste-{Guid.NewGuid():N}.png");
        var saving = AwPastedImages.Track(path, () =>
        {
            written.Wait();
            return true;
        });
        AwAttachmentChip[] chips = [new("a", "a", "/other/file.png", IsImage: true), new("b", "b", path, IsImage: true)];

        using var cancelled = new CancellationTokenSource();
        var abandoned = AwPastedImages.WhenSavedAsync(chips, cancelled.Token);
        var waiting = AwPastedImages.WhenSavedAsync(chips, TestContext.Current.CancellationToken);
        Assert.False(waiting.IsCompleted);
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        Assert.False(waiting.IsCompleted);

        written.Set();
        await waiting.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.True(await saving);
        Assert.Null(AwPastedImages.FindSave(path));
        Assert.True(AwPastedImages.WhenSavedAsync(chips, TestContext.Current.CancellationToken).IsCompleted);
    }

    [Fact]
    public void Card_keeps_its_frame_while_saving_and_shows_the_image_afterwards()
    {
        using var session = AwTestApp.Fresh();
        using var written = new ManualResetEventSlim();
        var path = Path.Combine(session.Paths.Root, "pasted.png");
        var saving = AwPastedImages.Track(path, () =>
        {
            written.Wait();
            File.WriteAllBytes(path, Png(8, 8));
            return true;
        });
        var card = new AwAttachmentThumbnailCard { Attachment = new AwAttachmentChip("a", "a", path, IsImage: true) };
        Assert.True(card.Attachment.HasThumbnail);

        using var mounted = session.MountNode(card, new Size(200, 200));
        session.PumpFrames(2);
        Assert.NotNull(FindSlot(mounted.Root.RootElement, "attachment-thumbnail-card"));
        Assert.Null(FindImage(mounted.Root.RootElement));

        written.Set();
        Assert.True(SpinWait.SpinUntil(() => saving.IsCompleted, TimeSpan.FromSeconds(30)));
        for (var i = 0; i < 100 && FindImage(mounted.Root.RootElement) is null; i++)
        {
            Thread.Sleep(20);
            session.PumpFrames(1);
        }

        Assert.NotNull(FindImage(mounted.Root.RootElement));
    }

    [Fact]
    public void Failed_save_reports_no_file()
    {
        // An image without data cannot be written.
        var (path, saved) = AwPastedImages.Save(new AwPastedImage(null, null));
        Assert.True(SpinWait.SpinUntil(() => saved.IsCompleted, TimeSpan.FromSeconds(30)));
        Assert.False(File.Exists(path));
        Assert.Null(AwPastedImages.FindSave(path));
    }

    [Fact]
    public void Shrink_averages_blocks_of_pixels()
    {
        using var source = new Bitmap(new PixelSize(5, 4));
        for (var y = 0; y < 4; y++)
        {
            var row = source.GetRow(y);
            for (var x = 0; x < 5; x++)
            {
                row.Slice(x * 4, 4).Fill((byte)(x < 2 ? (y % 2) * 100 : 200));
            }
        }

        using var small = AwAttachmentThumbnailSource.Shrink(source, 2);

        Assert.Equal((2, 2), (small.Width, small.Height));
        Assert.Equal([50, 50, 50, 50, 200, 200, 200, 200], small.GetRow(0)[..8].ToArray());
        Assert.Equal([50, 50, 50, 50, 200, 200, 200, 200], small.GetRow(1)[..8].ToArray());
    }

    private static byte[] Png(int width, int height)
    {
        using var bitmap = Noise(width, height);
        return PngCodec.Encode(bitmap);
    }

    private static Bitmap Noise(int width, int height)
    {
        var random = new Random(7);
        var bitmap = new Bitmap(new PixelSize(width, height));
        for (var y = 0; y < height; y++)
        {
            var row = bitmap.GetRow(y);
            random.NextBytes(row);
            for (var x = 3; x < width * 4; x += 4)
            {
                row[x] = 255;
            }
        }

        return bitmap;
    }

    private static Element? FindSlot(Element root, string slot) =>
        Find(root, e => string.Equals(e.GetAttribute("data-slot"), slot, StringComparison.Ordinal));

    private static Element? FindImage(Element root) =>
        Find(root, static e => (e.GetAttribute("class") ?? string.Empty).Contains("aw-attachment-thumb-img", StringComparison.Ordinal) || e is ImageElement);

    private static Element? Find(Element root, Func<Element, bool> match)
    {
        if (match(root))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (Find(child, match) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}

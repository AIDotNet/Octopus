using AwAUI;
using AwAUI.Graphics;
using AwAUI.Headless;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Localization;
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

    [Fact]
    public async Task Pasting_image_and_text_together_keeps_both_image_and_text()
    {
        using var session = AwTestApp.Fresh();
        AppLangResources.SetLanguage("zh-CN");

        var state = new AwComposerState
        {
            SupportsImageAttachments = true,
            InputText = "看看",
        };
        var composer = new AwAgentComposerView { State = state };
        using var mounted = session.MountNode(composer, new Size(720, 260));
        session.PumpFrames(2);

        var inputEl = Assert.IsType<InputElement>(Find(mounted.Root.RootElement, static e => e is InputElement));
        mounted.Root.FocusManager.Focus(inputEl);
        session.PumpFrames(1);

        var clipboard = Assert.IsType<HeadlessClipboard>(mounted.Root.Input.Clipboard);
        var png = Png(8, 8);
        Assert.True(await clipboard.SetDataAsync("image/png", png, "请帮我看下这个报错"));

        var pasteMod = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        mounted.Window.TypeKey(PhysicalKey.KeyV, pasteMod);
        session.PumpFrames(2);

        var chip = Assert.Single(state.Attachments);
        Assert.True(chip.IsImage);
        Assert.Equal("图1", chip.Label);
        Assert.Equal("看看 #图1 请帮我看下这个报错", state.InputText);
        Assert.Same(inputEl, mounted.Root.FocusManager.FocusedElement);
        Assert.True(inputEl.IsFocused);

        mounted.Window.TypeText("！");
        session.PumpFrames(1);
        Assert.Equal("看看 #图1 请帮我看下这个报错！", state.InputText);

        var saving = AwPastedImages.FindSave(chip.FullPath);
        if (saving is not null)
        {
            Assert.True(SpinWait.SpinUntil(() => saving.IsCompleted, TimeSpan.FromSeconds(30)));
        }

        if (chip.FullPath is not null && File.Exists(chip.FullPath))
        {
            File.Delete(chip.FullPath);
        }
    }

    [Fact]
    public async Task Pasting_image_with_inline_object_replacement_text_places_token_in_position()
    {
        using var session = AwTestApp.Fresh();
        AppLangResources.SetLanguage("zh-CN");

        var state = new AwComposerState { SupportsImageAttachments = true };
        var composer = new AwAgentComposerView { State = state };
        using var mounted = session.MountNode(composer, new Size(720, 260));
        session.PumpFrames(2);

        var inputEl = Assert.IsType<InputElement>(Find(mounted.Root.RootElement, static e => e is InputElement));
        mounted.Root.FocusManager.Focus(inputEl);
        session.PumpFrames(1);

        var clipboard = Assert.IsType<HeadlessClipboard>(mounted.Root.Input.Clipboard);
        Assert.True(await clipboard.SetDataAsync("image/png", Png(8, 8), "前文\uFFFC后文"));

        var pasteMod = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        mounted.Window.TypeKey(PhysicalKey.KeyV, pasteMod);
        session.PumpFrames(2);

        var chip = Assert.Single(state.Attachments);
        Assert.Equal("前文 #图1 后文", state.InputText);
        Assert.DoesNotContain('\uFFFC', state.InputText);

        var saving = AwPastedImages.FindSave(chip.FullPath);
        if (saving is not null)
        {
            Assert.True(SpinWait.SpinUntil(() => saving.IsCompleted, TimeSpan.FromSeconds(30)));
        }

        if (chip.FullPath is not null && File.Exists(chip.FullPath))
        {
            File.Delete(chip.FullPath);
        }
    }

    [Fact]
    public async Task Pasting_image_with_only_object_replacement_char_does_not_leave_placeholder()
    {
        using var session = AwTestApp.Fresh();
        AppLangResources.SetLanguage("zh-CN");

        var state = new AwComposerState { SupportsImageAttachments = true };
        var composer = new AwAgentComposerView { State = state };
        using var mounted = session.MountNode(composer, new Size(720, 260));
        session.PumpFrames(2);

        var inputEl = Assert.IsType<InputElement>(Find(mounted.Root.RootElement, static e => e is InputElement));
        mounted.Root.FocusManager.Focus(inputEl);
        session.PumpFrames(1);

        var clipboard = Assert.IsType<HeadlessClipboard>(mounted.Root.Input.Clipboard);
        Assert.True(await clipboard.SetDataAsync("image/png", Png(8, 8), "\uFFFC"));

        var pasteMod = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        mounted.Window.TypeKey(PhysicalKey.KeyV, pasteMod);
        session.PumpFrames(2);

        var chip = Assert.Single(state.Attachments);
        Assert.Equal("#图1 ", state.InputText);
        Assert.DoesNotContain('\uFFFC', state.InputText);

        var saving = AwPastedImages.FindSave(chip.FullPath);
        if (saving is not null)
        {
            Assert.True(SpinWait.SpinUntil(() => saving.IsCompleted, TimeSpan.FromSeconds(30)));
        }

        if (chip.FullPath is not null && File.Exists(chip.FullPath))
        {
            File.Delete(chip.FullPath);
        }
    }

    [Fact]
    public async Task Pasting_image_file_and_text_keeps_both_while_suppressing_redundant_finder_filename()
    {
        using var session = AwTestApp.Fresh();
        AppLangResources.SetLanguage("zh-CN");

        var imagePath = Path.Combine(session.Paths.Root, "screenshot.png");
        File.WriteAllBytes(imagePath, Png(8, 8));
        var file = HeadlessStorageFile.FromTempPath(imagePath);

        var state = new AwComposerState { SupportsImageAttachments = true };
        var composer = new AwAgentComposerView { State = state };
        using var mounted = session.MountNode(composer, new Size(720, 260));
        session.PumpFrames(2);

        var inputEl = Assert.IsType<InputElement>(Find(mounted.Root.RootElement, static e => e is InputElement));
        mounted.Root.FocusManager.Focus(inputEl);
        session.PumpFrames(1);

        var clipboard = Assert.IsType<HeadlessClipboard>(mounted.Root.Input.Clipboard);
        var pasteMod = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

        // Finder-style file copy: plain text is only the filename -> attach file without dumping filename text.
        Assert.True(await clipboard.SetFilesAsync([file]));
        clipboard.Text = "screenshot.png";
        mounted.Window.TypeKey(PhysicalKey.KeyV, pasteMod);
        session.PumpFrames(2);

        Assert.Single(state.Attachments);
        Assert.Equal(string.Empty, state.InputText);

        // Include the previous path to check that a repeated file is deduplicated without losing the new image or text.
        var secondPath = Path.Combine(session.Paths.Root, "detail.png");
        File.WriteAllBytes(secondPath, Png(16, 16));
        Assert.True(await clipboard.SetFilesAsync([file, HeadlessStorageFile.FromTempPath(secondPath)]));
        clipboard.Text = "这段报错怎么修";
        mounted.Window.TypeKey(PhysicalKey.KeyV, pasteMod);
        session.PumpFrames(2);

        Assert.Collection(state.Attachments,
            first => Assert.Equal(imagePath, first.FullPath),
            second => Assert.Equal(secondPath, second.FullPath));
        Assert.Equal("这段报错怎么修", state.InputText);
    }

    [Fact]
    public async Task Pasting_multiple_image_files_with_bitmap_and_text_keeps_all_files_and_text()
    {
        using var session = AwTestApp.Fresh();
        AppLangResources.SetLanguage("zh-CN");

        var path1 = Path.Combine(session.Paths.Root, "a.png");
        var path2 = Path.Combine(session.Paths.Root, "b.png");
        File.WriteAllBytes(path1, Png(8, 8));
        File.WriteAllBytes(path2, Png(8, 8));

        var state = new AwComposerState { SupportsImageAttachments = true };
        var composer = new AwAgentComposerView { State = state };
        using var mounted = session.MountNode(composer, new Size(720, 260));
        session.PumpFrames(2);

        var inputEl = Assert.IsType<InputElement>(Find(mounted.Root.RootElement, static e => e is InputElement));
        mounted.Root.FocusManager.Focus(inputEl);
        session.PumpFrames(1);

        var clipboard = Assert.IsType<HeadlessClipboard>(mounted.Root.Input.Clipboard);
        Assert.True(await clipboard.SetDataAsync("image/png", Png(8, 8), "对比这两张图"));
        Assert.True(await clipboard.SetFilesAsync([HeadlessStorageFile.FromTempPath(path1), HeadlessStorageFile.FromTempPath(path2)]));

        var pasteMod = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        mounted.Window.TypeKey(PhysicalKey.KeyV, pasteMod);
        session.PumpFrames(2);

        Assert.Equal(2, state.Attachments.Count);
        Assert.Equal("对比这两张图", state.InputText);
    }

    [Fact]
    public void Pasting_image_and_text_via_async_clipboard_keeps_both_without_double_paste()
    {
        using var session = AwTestApp.Fresh();
        AppLangResources.SetLanguage("zh-CN");

        var pendingBitmap = new TaskCompletionSource<Bitmap?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = new AwComposerState { SupportsImageAttachments = true };
        var composer = new AwAgentComposerView
        {
            State = state,
            ReadClipboardImageAsync = () => pendingBitmap.Task,
        };
        using var mounted = session.MountNode(composer, new Size(720, 260));
        session.PumpFrames(2);

        var inputEl = Assert.IsType<InputElement>(Find(mounted.Root.RootElement, static e => e is InputElement));
        mounted.Root.FocusManager.Focus(inputEl);
        session.PumpFrames(1);

        var clipboard = Assert.IsType<HeadlessClipboard>(mounted.Root.Input.Clipboard);
        clipboard.Text = "异步文本说明";

        var pasteMod = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        mounted.Window.TypeKey(PhysicalKey.KeyV, pasteMod);
        session.PumpFrames(1);

        // Text must not be pasted prematurely before the async image read resolves.
        Assert.Equal(string.Empty, state.InputText);

        pendingBitmap.SetResult(Noise(8, 8));
        for (var i = 0; i < 100 && state.Attachments.Count == 0; i++)
        {
            Thread.Sleep(20);
            session.PumpFrames(1);
        }

        var chip = Assert.Single(state.Attachments);
        Assert.Equal("#图1 异步文本说明", state.InputText);

        var saving = AwPastedImages.FindSave(chip.FullPath);
        if (saving is not null)
        {
            Assert.True(SpinWait.SpinUntil(() => saving.IsCompleted, TimeSpan.FromSeconds(30)));
        }

        if (chip.FullPath is not null && File.Exists(chip.FullPath))
        {
            File.Delete(chip.FullPath);
        }
    }

    [Fact]
    public async Task Plain_paste_shortcut_with_image_and_text_pastes_only_text()
    {
        using var session = AwTestApp.Fresh();
        AppLangResources.SetLanguage("zh-CN");

        var state = new AwComposerState { SupportsImageAttachments = true };
        var composer = new AwAgentComposerView { State = state };
        using var mounted = session.MountNode(composer, new Size(720, 260));
        session.PumpFrames(2);

        var inputEl = Assert.IsType<InputElement>(Find(mounted.Root.RootElement, static e => e is InputElement));
        mounted.Root.FocusManager.Focus(inputEl);
        session.PumpFrames(1);

        var clipboard = Assert.IsType<HeadlessClipboard>(mounted.Root.Input.Clipboard);
        Assert.True(await clipboard.SetDataAsync("image/png", Png(8, 8), "只要纯文本"));

        var pasteMod = (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control) | KeyModifiers.Shift;
        mounted.Window.TypeKey(PhysicalKey.KeyV, pasteMod);
        session.PumpFrames(2);

        Assert.Empty(state.Attachments);
        Assert.Equal("只要纯文本", state.InputText);
    }

    [Fact]
    public void IsRedundantFileText_recognizes_filenames_paths_and_file_uris_only()
    {
        var files = new StorageFile[]
        {
            HeadlessStorageFile.FromTempPath("/tmp/dir/a.png"),
            HeadlessStorageFile.FromTempPath("/tmp/dir/b.txt"),
        };

        Assert.True(AwComposerClipboardPaste.IsRedundantFileText("a.png", files));
        Assert.True(AwComposerClipboardPaste.IsRedundantFileText("a.png\nb.txt", files));
        Assert.True(AwComposerClipboardPaste.IsRedundantFileText("/tmp/dir/a.png\r\n\"/tmp/dir/b.txt\"", files));
        Assert.True(AwComposerClipboardPaste.IsRedundantFileText("file:///tmp/dir/a.png", files));
        Assert.False(AwComposerClipboardPaste.IsRedundantFileText("a.png 请看这张图", files));
        Assert.False(AwComposerClipboardPaste.IsRedundantFileText("帮我看下报错", files));
    }

    [Fact]
    public async Task SendPromptAsync_waits_for_pasted_image_save_and_encodes_inline_base64_for_acp()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var png = Png(8, 8);
        var path = Path.Combine(session.Paths.Root, $"paste-{Guid.NewGuid():N}.png");
        using var allowWrite = new ManualResetEventSlim();
        var saving = AwPastedImages.Track(path, () =>
        {
            allowWrite.Wait();
            File.WriteAllBytes(path, png);
            return true;
        });

        IReadOnlyList<AcpPromptAttachment>? sentAttachments = null;
        var fake = new LiveAcpSessionTests.InMemoryFakeAgentTransport
        {
            OnPrompt = (_, attachments, written, _) =>
            {
                written?.Invoke();
                sentAttachments = attachments;
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            },
        };
        var state = new AwAgentGuiTabState { AgentId = "agy", AgentName = "Antigravity CLI", WorkingDirectory = session.Paths.Root };
        await using var controller = new AwAcpSessionController(state, fake, new AgentCatalog(session.Paths));
        await controller.StartAsync(cancellationToken: ct);

        var chip = new AwAttachmentChip("att-1", "图1", path, IsImage: true);
        var sendTask = controller.SendPromptAsync("#图1 看一下", [chip], cancellationToken: ct);
        Assert.False(sendTask.IsCompleted);

        allowWrite.Set();
        Assert.True(await saving.WaitAsync(TimeSpan.FromSeconds(30), ct));
        await sendTask.WaitAsync(TimeSpan.FromSeconds(30), ct);

        var attachment = Assert.Single(sentAttachments!);
        Assert.Equal("image", attachment.Kind);
        Assert.Equal(path, attachment.Path);
        Assert.Equal("image/png", attachment.MimeType);
        Assert.Equal(Convert.ToBase64String(png), attachment.Base64Data);

        var blocks = AcpProtocolParser.BuildPromptBlocks("#图1 看一下", sentAttachments, new AntigravityAcpDialect(), agentSupportsImages: true);
        Assert.Equal(2, blocks.Count);
        Assert.Equal("text", blocks[0]?["type"]?.GetValue<string>());
        Assert.Equal("#图1 看一下", blocks[0]?["text"]?.GetValue<string>());
        Assert.Equal("image", blocks[1]?["type"]?.GetValue<string>());
        Assert.Equal("image/png", blocks[1]?["mimeType"]?.GetValue<string>());
        Assert.Equal(Convert.ToBase64String(png), blocks[1]?["data"]?.GetValue<string>());
    }

    [Fact]
    public async Task SendPromptAsync_sniffs_image_mime_and_keeps_path_fallback_for_unsupported_or_plain_files()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        byte[] jpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];
        var misnamedPath = Path.Combine(session.Paths.Root, "photo.png");
        await File.WriteAllBytesAsync(misnamedPath, jpegBytes, ct);

        var heicPath = Path.Combine(session.Paths.Root, "photo.heic");
        await File.WriteAllBytesAsync(heicPath, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], ct);

        var textPath = Path.Combine(session.Paths.Root, "notes.txt");
        await File.WriteAllTextAsync(textPath, "hello", ct);

        IReadOnlyList<AcpPromptAttachment>? sentAttachments = null;
        var fake = new LiveAcpSessionTests.InMemoryFakeAgentTransport
        {
            OnPrompt = (_, attachments, written, _) =>
            {
                written?.Invoke();
                sentAttachments = attachments;
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            },
        };
        var state = new AwAgentGuiTabState { AgentId = "agy", AgentName = "Antigravity CLI", WorkingDirectory = session.Paths.Root };
        await using var controller = new AwAcpSessionController(state, fake, new AgentCatalog(session.Paths));
        await controller.StartAsync(cancellationToken: ct);

        AwAttachmentChip[] chips =
        [
            new("img-1", "图1", misnamedPath, IsImage: true),
            new("img-2", "图2", heicPath, IsImage: true),
            new("file-1", "notes.txt", textPath, IsImage: false),
        ];

        await controller.SendPromptAsync("check attachments", chips, cancellationToken: ct);

        Assert.NotNull(sentAttachments);
        Assert.Equal(3, sentAttachments.Count);

        Assert.Equal("image", sentAttachments[0].Kind);
        Assert.Equal("image/jpeg", sentAttachments[0].MimeType);
        Assert.Equal(Convert.ToBase64String(jpegBytes), sentAttachments[0].Base64Data);

        Assert.Equal("image", sentAttachments[1].Kind);
        Assert.Equal(heicPath, sentAttachments[1].Path);
        Assert.Null(sentAttachments[1].MimeType);
        Assert.Null(sentAttachments[1].Base64Data);

        Assert.Equal("file", sentAttachments[2].Kind);
        Assert.Equal(textPath, sentAttachments[2].Path);
        Assert.Null(sentAttachments[2].MimeType);
        Assert.Null(sentAttachments[2].Base64Data);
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

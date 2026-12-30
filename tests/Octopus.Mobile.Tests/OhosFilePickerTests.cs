using AwAUI.Platform;
using Octopus.Mobile.Ohos;
using Octopus.Mobile.Terminals;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class OhosFilePickerTests
{
    [Fact]
    public async Task Cancellation_allows_reopening_and_stale_callbacks_cannot_replace_the_new_selection()
    {
        var picker = new OhosFilePicker();
        var first = 0;
        var next = 0;
        var pending = picker.OpenAsync(new FilePickerOptions(), (id, images) =>
        {
            first = id;
            return !images;
        });
        picker.Complete(first, 0, "", []);
        Assert.Empty(await pending);

        var options = new FilePickerOptions();
        var image = new FilePickerFileType("Images");
        image.MimeTypes.Add("image/*");
        options.FileTypes.Add(image);
        var reopened = picker.OpenAsync(options, (id, images) =>
        {
            next = id;
            return images;
        });
        picker.Complete(first, 1, "stale.jpg", [1]);
        Assert.False(reopened.IsCompleted);
        var bytes = new byte[] { 2, 3 };
        picker.Complete(next, 1, "photo.jpg", bytes);
        bytes[0] = 9;
        var file = Assert.Single(await reopened);
        Assert.Equal("photo.jpg", file.Name);
        Assert.Equal(2, await file.GetSizeAsync());
        await using var stream = await file.OpenReadAsync();
        Assert.Equal(2, stream.ReadByte());
    }

    [Fact]
    public async Task Oversize_and_failed_dispatch_do_not_leave_the_picker_busy()
    {
        var picker = new OhosFilePicker();
        var options = new FilePickerOptions();
        await Assert.ThrowsAsync<InvalidDataException>(() => picker.OpenAsync(options, (_, _) => false));
        var pending = picker.OpenAsync(options, (id, _) =>
        {
            picker.Complete(id, -2, "", []);
            return true;
        });
        await Assert.ThrowsAsync<ImageTooLargeException>(() => pending);
        var final = picker.OpenAsync(options, (_, _) => true);
        picker.Cancel();
        Assert.Empty(await final);
    }
}

using AwAUI.Platform;

namespace Octopus.Mobile.Terminals;

/// <summary>Choosing a picture or any file with the system's picker.</summary>
public static class ImagePicking
{
    /// <summary>The most bytes read from a chosen file: a larger one is turned down before it is read whole.</summary>
    public const long MaxReadBytes = 64L * 1024 * 1024;

    /// <summary>
    /// One picture from the system's picker: the photo library on iOS, the system's picker for pictures on Android.
    /// Null when nothing was chosen or the picker is not there.
    /// </summary>
    public static Task<PickedImage?> PickWithStorageAsync(StorageProvider? storage)
    {
        var pictures = new FilePickerFileType("Images");
        foreach (var pattern in (ReadOnlySpan<string>)["*.png", "*.jpg", "*.jpeg", "*.gif", "*.webp", "*.bmp", "*.heic"]) pictures.Patterns.Add(pattern);
        pictures.MimeTypes.Add("image/*");
        pictures.AppleUniformTypeIdentifiers.Add("public.image");
        return PickAsync(storage, pictures);
    }

    /// <summary>
    /// One arbitrary file from the system's file picker (Documents/Files on iOS, system file picker on Android).
    /// Null when nothing was chosen or the picker is not available.
    /// </summary>
    public static Task<PickedImage?> PickFileWithStorageAsync(StorageProvider? storage) => PickAsync(storage, type: null);

    private static async Task<PickedImage?> PickAsync(StorageProvider? storage, FilePickerFileType? type)
    {
        if (storage is not { IsSupported: true } || !storage.Capabilities.HasFlag(FilePickerCapabilities.OpenFile)) return null;
        var options = new FilePickerOptions { AllowMultiple = false };
        if (type is not null) options.FileTypes.Add(type);
        if (await storage.OpenFileAsync(options) is not { } file) return null;
        if (await file.GetSizeAsync() > MaxReadBytes) throw new ImageTooLargeException();
        await using var stream = await file.OpenReadAsync();
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes);
        return new PickedImage(file.Name, bytes.ToArray());
    }
}

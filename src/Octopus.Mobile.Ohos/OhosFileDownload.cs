using AwAUI.Platform;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Files;

namespace Octopus.Mobile.Ohos;

/// <summary>
/// Saves a downloaded file where the person says (<c>DocumentViewPicker.save</c> behind <see cref="StorageProvider"/>);
/// without a picker, or when it fails, into <c>&lt;dataDirectory&gt;/downloads/</c>, and says where that is.
/// </summary>
internal static class OhosFileDownload
{
    public static async Task<SavedFileResult> SaveAsync(
        StorageProvider? storage,
        string dataDirectory,
        string sourcePath,
        string fileName,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);

        var safeName = FileDownloading.SanitizeFileName(fileName);
        if (storage is { IsSupported: true } && storage.Capabilities.HasFlag(FilePickerCapabilities.SaveFile))
        {
            try
            {
                return await FileDownloading.SaveWithStorageAsync(storage, sourcePath, safeName, "", cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                MobileDiagnostics.Warn(
                    "FILES",
                    $"HarmonyOS SaveFilePicker failed, falling back to app downloads directory: {ex.Message}");
            }
        }

        return await SaveToAppDownloadsAsync(dataDirectory, sourcePath, safeName, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<SavedFileResult> SaveToAppDownloadsAsync(
        string dataDirectory,
        string sourcePath,
        string fileName,
        CancellationToken cancellationToken)
    {
        var downloadsDir = Path.Combine(dataDirectory, "downloads");
        Directory.CreateDirectory(downloadsDir);

        var targetPath = AllocateUniquePath(downloadsDir, fileName);
        var tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";

        try
        {
            await using (var source = new FileStream(
                sourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                65536,
                useAsync: true))
            await using (var destination = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                65536,
                useAsync: true))
            {
                await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, targetPath, overwrite: false);
            return new SavedFileResult(SavedFileOutcome.Saved, targetPath);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                MobileDiagnostics.Warn("FILES", $"A partial download could not be removed: {e.Message}");
            }

            throw;
        }
    }

    private static string AllocateUniquePath(string directory, string fileName)
    {
        var candidate = Path.Combine(directory, fileName);
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var i = 1; i < 10_000; i++)
        {
            candidate = Path.Combine(directory, $"{stem} ({i}){extension}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(directory, $"{stem}-{Guid.NewGuid():N}{extension}");
    }
}

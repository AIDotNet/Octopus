using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Files;

namespace Octopus.Mobile.Ohos;

/// <summary>
/// HarmonyOS 远程文件下载保存实现：
/// 优先调用 <see cref="IStorageProvider.SaveFilePickerAsync"/>（底层为 HarmonyOS <c>DocumentViewPicker.save</c>）
/// 让用户选择保存位置；若系统文件选择器不可用或发生异常，则原子写入应用可访问的持久化下载目录
/// <c>&lt;dataDirectory&gt;/downloads/</c> 并返回清晰的路径状态。
/// </summary>
internal static class OhosFileDownload
{
    public static async Task<SavedFileResult> SaveAsync(
        TopLevel? topLevel,
        IStorageProvider? fallbackStorageProvider,
        string dataDirectory,
        string sourcePath,
        string fileName,
        string mimeType,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        _ = mimeType;

        var safeName = FileDownloading.SanitizeFileName(fileName);
        var storage = topLevel?.StorageProvider is { CanSave: true } topStorage
            ? topStorage
            : fallbackStorageProvider is { CanSave: true } fallbackStorage
                ? fallbackStorage
                : null;

        if (storage is not null)
        {
            try
            {
                return await SaveWithPickerAsync(storage, sourcePath, safeName, cancellationToken).ConfigureAwait(false);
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

    private static async Task<SavedFileResult> SaveWithPickerAsync(
        IStorageProvider storage,
        string sourcePath,
        string fileName,
        CancellationToken cancellationToken)
    {
        IStorageFolder? downloads = null;
        try
        {
            downloads = await storage.TryGetWellKnownFolderAsync(WellKnownFolder.Downloads).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NotSupportedException or UnauthorizedAccessException or IOException)
        {
        }

        var ext = Path.GetExtension(fileName);
        var options = new FilePickerSaveOptions
        {
            SuggestedFileName = fileName,
            SuggestedStartLocation = downloads,
            DefaultExtension = string.IsNullOrWhiteSpace(ext) ? null : ext.TrimStart('.'),
            ShowOverwritePrompt = true,
        };

        using var picked = await storage.SaveFilePickerAsync(options).ConfigureAwait(false);
        if (picked is null)
        {
            return new SavedFileResult(SavedFileOutcome.Cancelled);
        }

        cancellationToken.ThrowIfCancellationRequested();

        await using var source = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            65536,
            useAsync: true);
        await using var destination = await picked.OpenWriteAsync().ConfigureAwait(false);
        if (destination.CanSeek)
        {
            try
            {
                destination.SetLength(0);
            }
            catch (IOException)
            {
            }
        }

        await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);

        var displayLocation = string.IsNullOrWhiteSpace(picked.Name) ? fileName : picked.Name;
        return new SavedFileResult(SavedFileOutcome.Saved, displayLocation);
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
            catch
            {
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

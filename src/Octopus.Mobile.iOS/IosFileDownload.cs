using AwAUI.Platform;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Files;
using Octopus.Mobile.Localization;

namespace Octopus.Mobile.iOS;

/// <summary>
/// Saves or shares downloaded remote files on iOS by staging them under <c>Caches/downloads/</c> with their original
/// file name and presenting <see cref="UIActivityViewController"/> ("Save to Files", "Save Image", AirDrop, etc.).
/// </summary>
internal static class IosFileDownload
{
    public static async Task<SavedFileResult> SaveAsync(
        StorageProvider? storage,
        string sourceFilePath,
        string fileName,
        string mimeType,
        CancellationToken cancellationToken)
    {
        var cacheRoot = NSFileManager.DefaultManager.GetUrls(NSSearchPathDirectory.CachesDirectory, NSSearchPathDomain.User).FirstOrDefault()?.Path
            ?? Path.GetTempPath();
        var downloadsRoot = Path.Combine(cacheRoot, "downloads");
        PruneStaleDownloads(downloadsRoot);

        var targetDir = Path.Combine(downloadsRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(targetDir);
        var stagedPath = Path.Combine(targetDir, fileName);

        await using (var source = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true))
        await using (var dest = new FileStream(stagedPath, FileMode.Create, FileAccess.Write, FileShare.Read, 65536, useAsync: true))
        {
            await source.CopyToAsync(dest, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();

        var tcs = new TaskCompletionSource<SavedFileResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        UIActivityViewController? presentedController = null;
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            try
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(cancellationToken);
                    return;
                }

                var presenter = FindTopViewController();
                if (presenter is null
                    || presenter.View?.Window is null
                    || presenter.IsBeingDismissed
                    || presenter.PresentedViewController is not null)
                {
                    tcs.TrySetException(new IOException(MobileLangResources.Get(MobileLangResourceKind.FileShareUnavailable)));
                    return;
                }

                var fileUrl = NSUrl.FromFilename(stagedPath);
                var controller = new UIActivityViewController([fileUrl], null);
                presentedController = controller;
                controller.CompletionWithItemsHandler = (_, completed, _, error) =>
                {
                    if (error is not null)
                    {
                        // NSUserCancelledError (3072) indicates the user cancelled the share extension.
                        if (error.Domain == NSError.CocoaErrorDomain && error.Code == 3072)
                        {
                            tcs.TrySetResult(new SavedFileResult(SavedFileOutcome.Cancelled));
                        }
                        else
                        {
                            tcs.TrySetException(new IOException(error.LocalizedDescription));
                        }
                    }
                    else
                    {
                        tcs.TrySetResult(completed
                            ? new SavedFileResult(SavedFileOutcome.Shared, fileName)
                            : new SavedFileResult(SavedFileOutcome.Cancelled));
                    }
                };
                if (controller.PopoverPresentationController is { } popover && presenter.View is { } view)
                {
                    popover.SourceView = view;
                    popover.SourceRect = new CGRect(view.Bounds.GetMidX(), view.Bounds.GetMidY(), 1, 1);
                    popover.PermittedArrowDirections = 0;
                }

                presenter.PresentViewController(controller, animated: true, completionHandler: null);
            }
            catch (Exception ex)
            {
                MobileDiagnostics.Error("FILES", "iOS file download share sheet failed", ex);
                tcs.TrySetException(new IOException(ex.Message, ex));
            }
        });

        using var cancellation = cancellationToken.Register(() =>
        {
            if (tcs.TrySetCanceled(cancellationToken))
            {
                UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
                {
                    if (presentedController is { PresentingViewController: not null } c && !c.IsBeingDismissed)
                    {
                        c.DismissViewController(animated: true, completionHandler: null);
                    }
                });
            }
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    private static UIViewController? FindTopViewController()
    {
        UIWindow? window = null;
        foreach (var scene in UIApplication.SharedApplication.ConnectedScenes)
        {
            if (scene is UIWindowScene windowScene && windowScene.ActivationState == UISceneActivationState.ForegroundActive)
            {
                window = windowScene.Windows.FirstOrDefault(w => w.IsKeyWindow) ?? windowScene.Windows.FirstOrDefault();
                if (window is not null) break;
            }
        }
        var current = window?.RootViewController;
        while (current?.PresentedViewController is { } presented)
        {
            current = presented;
        }
        return current;
    }

    private static void PruneStaleDownloads(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return;
            var cutoff = DateTime.UtcNow.AddHours(-1);
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                if (Directory.GetCreationTimeUtc(dir) < cutoff)
                {
                    try { Directory.Delete(dir, recursive: true); }
                    catch { }
                }
            }
        }
        catch
        {
        }
    }
}

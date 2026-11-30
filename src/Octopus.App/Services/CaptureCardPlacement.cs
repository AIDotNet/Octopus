using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;

namespace Octopus.App.Services;

/// <summary>Waits for the destination window and the rendered thumbnail before reporting screen coordinates.</summary>
internal sealed partial record CaptureCardPlacement(Border Card, Rect Target)
{
    internal static Task<CaptureCardPlacement?> WaitAsync(
        Window window, Func<CaptureCardPlacement?> findCard, CancellationToken cancellationToken) =>
        WaitAsync(window.RequestAnimationFrame, () => IsReady(window) ? findCard() : null, cancellationToken);

    internal static async Task<CaptureCardPlacement?> WaitAsync(
        Action<Action<TimeSpan>> requestFrame, Func<CaptureCardPlacement?> sample, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        var stopping = timeout.Token;
        var completion = new TaskCompletionSource<CaptureCardPlacement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CaptureCardPlacement? previous = null;

        void Frame(TimeSpan _)
        {
            if (stopping.IsCancellationRequested) return;
            var current = sample();
            if (current is not null && current == previous)
            {
                completion.TrySetResult(current);
                return;
            }

            previous = current;
            requestFrame(Frame);
        }

        requestFrame(Frame);
        try { return await completion.Task.WaitAsync(stopping).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
    }

    private static bool IsReady(Window window)
    {
        if (!window.IsVisible || !window.IsActive || window.WindowState == WindowState.Minimized
            || !window.IsArrangeValid)
        {
            return false;
        }

        // AppKit can make the window key while its desktop is still sliding into view.
        // A headless window has no native desktop to check.
        var handle = window.TryGetPlatformHandle();
        var nativeWindow = handle?.HandleDescriptor switch
        {
            "NSWindow" => handle.Handle,
            "NSView" => Send(handle.Handle, Selector("window")),
            _ => 0,
        };
        return nativeWindow == 0 || SendBool(nativeWindow, Selector("isOnActiveSpace")) != 0;
    }

    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Selector(string name);

    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint target, nint selector);

    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static partial byte SendBool(nint target, nint selector);
}

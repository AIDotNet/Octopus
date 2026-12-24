using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Octopus.Host;

/// <summary>
/// Keeps Xlib from ending the process. Its default handlers call <c>exit()</c> both on a protocol error (a capture that
/// races with a shrinking screen gets BadMatch) and when the X server goes away, which would take the whole
/// <c>octopus-host</c> down together with every agent running in it.
/// </summary>
[SupportedOSPlatform("linux")]
internal static unsafe partial class X11ErrorTraps
{
    private static readonly ConcurrentDictionary<nint, byte> BrokenDisplays = new();

    // Xlib calls the handler on the thread that reads the reply.
    [ThreadStatic]
    private static byte s_lastError;

    /// <summary>Code of the last protocol error read on this thread since <see cref="ResetLastError"/>, or 0.</summary>
    public static int LastError => s_lastError;

    public static void ResetLastError() => s_lastError = 0;

    /// <summary>Installs the process-wide handlers. Safe to call more than once.</summary>
    public static void Install()
    {
        _ = XSetErrorHandler(&OnProtocolError);
        // The default one calls exit() itself, before the per-display exit handler from Watch gets a say.
        _ = XSetIOErrorHandler(&OnIoError);
    }

    /// <summary>Makes losing this display's server set <see cref="IsBroken"/> instead of ending the process.</summary>
    public static void Watch(nint display)
    {
        BrokenDisplays.TryRemove(display, out _);
        try
        {
            XSetIOErrorExitHandler(display, &OnConnectionLost, display);
        }
        catch (EntryPointNotFoundException)
        {
            // libX11 before 1.7 has no way to survive this; the cloud image ships a newer one.
        }
    }

    public static bool IsBroken(nint display) => BrokenDisplays.ContainsKey(display);

    /// <summary>Call after closing the display, because Xlib may reuse the pointer.</summary>
    public static void Forget(nint display) => BrokenDisplays.TryRemove(display, out _);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnProtocolError(nint display, XErrorEvent* error)
    {
        s_lastError = error->ErrorCode;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnIoError(nint display) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnConnectionLost(nint display, nint userData) => BrokenDisplays[userData] = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct XErrorEvent
    {
        public int Type;
        public nint Display;
        public nuint ResourceId;
        public nuint Serial;
        public byte ErrorCode;
        public byte RequestCode;
        public byte MinorCode;
    }

    [LibraryImport("libX11.so.6")]
    private static partial nint XSetErrorHandler(delegate* unmanaged[Cdecl]<nint, XErrorEvent*, int> handler);

    [LibraryImport("libX11.so.6")]
    private static partial nint XSetIOErrorHandler(delegate* unmanaged[Cdecl]<nint, int> handler);

    [LibraryImport("libX11.so.6")]
    private static partial void XSetIOErrorExitHandler(nint display, delegate* unmanaged[Cdecl]<nint, nint, void> handler, nint userData);
}

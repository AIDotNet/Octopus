using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Octopus.Platform.MacOS;

/// <summary>
/// With a full-size content view AppKit still hands the title-bar strip to the window server as a drag region, so the
/// window moves before the app's own hit test is asked. The region only excludes what a view reports from
/// <c>_opaqueRectForWindowMoveWhenInTitlebar</c>; overriding the public <c>mouseDownCanMoveWindow</c> does not change it.
/// The selector is private (Chromium overrides it for the same reason): if AppKit drops it, the added method is never
/// called and the stock behaviour returns. Caption areas keep working through <c>performWindowDragWithEvent:</c>.
/// </summary>
public sealed unsafe class MacTitleBarDragGuard : ITitleBarDragGuard
{
    internal const string OpaqueRectSelector = "_opaqueRectForWindowMoveWhenInTitlebar";

    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string ContentViewClass = "AwAUIView";
    private const string RectGetterTypeEncoding = "{CGRect={CGPoint=dd}{CGSize=dd}}@:";

    public bool Install() => InstallOn(ContentViewClass);

    internal static bool InstallOn(string viewClassName)
    {
        try
        {
            var viewClass = GetClass(viewClassName);
            if (viewClass == IntPtr.Zero)
            {
                return false;
            }

            // class_addMethod only fails when the class itself already defines the method, which is just as good.
            delegate* unmanaged[Cdecl]<IntPtr, IntPtr, CGRect> imp = &OnOpaqueRect;
            _ = ClassAddMethod(viewClass, Sel(OpaqueRectSelector), (IntPtr)imp, RectGetterTypeEncoding);
            return true;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CGRect OnOpaqueRect(IntPtr self, IntPtr cmd)
    {
        _ = cmd;
        return SendRect(self, Sel("bounds"));
    }

    internal static CGRect SendRect(IntPtr receiver, IntPtr selector)
    {
        // x64 returns a struct this large through a hidden pointer, which needs the _stret entry point; arm64 has none.
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return SendRectDirect(receiver, selector);
        }

        SendRectStret(out var rect, receiver, selector);
        return rect;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct CGRect(double X, double Y, double Width, double Height);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA2101", Justification = "ObjC runtime API takes UTF-8 C strings.")]
    [DllImport(ObjC, EntryPoint = "objc_getClass")]
    private static extern IntPtr GetClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA2101", Justification = "ObjC runtime API takes UTF-8 C strings.")]
    [DllImport(ObjC, EntryPoint = "sel_registerName")]
    private static extern IntPtr Sel([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA2101", Justification = "ObjC runtime API takes UTF-8 C strings.")]
    [DllImport(ObjC, EntryPoint = "class_addMethod")]
    private static extern byte ClassAddMethod(IntPtr cls, IntPtr name, IntPtr imp, [MarshalAs(UnmanagedType.LPUTF8Str)] string types);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern CGRect SendRectDirect(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend_stret")]
    private static extern void SendRectStret(out CGRect result, IntPtr receiver, IntPtr selector);
}

using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Platform.Linux;
using Octopus.Platform.MacOS;
using Octopus.Platform.Windows;

namespace Octopus.Platform.Tests;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA2101", Justification = "ObjC runtime API takes UTF-8 C strings.")]
public sealed class TitleBarDragGuardTests
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";

    [Fact]
    public void Each_platform_registers_its_guard()
    {
        AssertRegistered<MacTitleBarDragGuard>(new ServiceCollection().AddMacOSPlatform());
        AssertRegistered<NoTitleBarDragGuard>(new ServiceCollection().AddWindowsPlatform());
        AssertRegistered<NoTitleBarDragGuard>(new ServiceCollection().AddLinuxPlatform());
        Assert.False(new NoTitleBarDragGuard().Install());
    }

    [Fact]
    public void Unknown_view_class_is_reported_and_does_not_throw()
    {
        if (!OperatingSystem.IsMacOS()) return;
        Assert.False(MacTitleBarDragGuard.InstallOn("OctopusNoSuchView"));
    }

    [Fact]
    public void Guarded_view_excludes_its_whole_bounds_from_the_title_bar_drag_region()
    {
        if (!OperatingSystem.IsMacOS()) return;
        NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit");
        const string className = "OctopusDragGuardTestView";
        var viewClass = AllocateClassPair(GetClass("NSView"), className, 0);
        Assert.NotEqual(IntPtr.Zero, viewClass);
        RegisterClassPair(viewClass);

        Assert.True(MacTitleBarDragGuard.InstallOn(className));
        Assert.True(MacTitleBarDragGuard.InstallOn(className));

        var view = Send(Send(viewClass, Sel("alloc")), Sel("init"));
        try
        {
            SendSize(view, Sel("setFrameSize:"), 640, 40);
            var rect = MacTitleBarDragGuard.SendRect(view, Sel(MacTitleBarDragGuard.OpaqueRectSelector));
            Assert.Equal(new MacTitleBarDragGuard.CGRect(0, 0, 640, 40), rect);
        }
        finally
        {
            _ = Send(view, Sel("release"));
        }
    }

    private static void AssertRegistered<T>(IServiceCollection services) =>
        Assert.Equal(typeof(T), Assert.Single(services, d => d.ServiceType == typeof(ITitleBarDragGuard)).ImplementationType);

    [DllImport(ObjC, EntryPoint = "objc_getClass")]
    private static extern IntPtr GetClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC, EntryPoint = "sel_registerName")]
    private static extern IntPtr Sel([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC, EntryPoint = "objc_allocateClassPair")]
    private static extern IntPtr AllocateClassPair(IntPtr superclass, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, nuint extraBytes);

    [DllImport(ObjC, EntryPoint = "objc_registerClassPair")]
    private static extern void RegisterClassPair(IntPtr cls);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendSize(IntPtr receiver, IntPtr selector, double width, double height);
}

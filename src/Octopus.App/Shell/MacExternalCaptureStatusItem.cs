using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Octopus.App.Shell;

/// <summary>AppKit status item sized to match the OctoScope artwork. Used only on the UI thread.</summary>
[SupportedOSPlatform("macos")]
internal sealed partial class MacExternalCaptureStatusItem : IExternalCaptureStatusItem
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string ActionSelector = "octopusExternalCaptureMenuAction:";
    private static readonly Dictionary<IntPtr, MacExternalCaptureStatusItem> Targets = [];
    private static readonly IntPtr TargetClass = RegisterTargetClass();

    private readonly IntPtr _bar = Send(GetClass("NSStatusBar"), Sel("systemStatusBar"));
    private readonly IntPtr _target = Send(Send(TargetClass, Sel("alloc")), Sel("init"));
    private readonly IntPtr _statusItem;
    private readonly IntPtr _button;
    private readonly IntPtr _toggle;
    private readonly IntPtr _openSettings;
    private readonly IntPtr _ready = LoadImage("ready");
    private readonly IntPtr _accepted = LoadImage("copied");

    public event Action? ToggleRequested;
    public event Action? SettingsRequested;

    internal MacExternalCaptureStatusItem()
    {
        // The artwork is 20 pt wide in a 24 pt item, matching OctoScope's side margins.
        _statusItem = Send(SendDouble(_bar, Sel("statusItemWithLength:"), 24), Sel("retain"));
        SendBool(_statusItem, Sel("setVisible:"), false);
        _button = Send(_statusItem, Sel("button"));
        Send(_button, Sel("setImageScaling:"), 2); // NSImageScaleNone
        Send(_button, Sel("setImagePosition:"), 1); // NSImageOnly

        var menu = Send(Send(GetClass("NSMenu"), Sel("alloc")), Sel("init"));
        _toggle = AddMenuItem(menu);
        _openSettings = AddMenuItem(menu);
        Targets.Add(_target, this);
        Send(_statusItem, Sel("setMenu:"), menu);
        Send(menu, Sel("release"));
    }

    public void SetLabels(string receive, string openSettings)
    {
        var title = NSString(receive);
        Send(_button, Sel("setToolTip:"), title);
        Send(_ready, Sel("setAccessibilityDescription:"), title);
        Send(_accepted, Sel("setAccessibilityDescription:"), title);
        Send(_toggle, Sel("setTitle:"), title);
        Send(_openSettings, Sel("setTitle:"), NSString(openSettings));
    }

    public void SetListening(bool visible, bool enabled)
    {
        Send(_toggle, Sel("setState:"), enabled ? 1 : 0);
        SendBool(_statusItem, Sel("setVisible:"), visible);
    }

    public void SetAccepted(bool accepted) => Send(_button, Sel("setImage:"), accepted ? _accepted : _ready);

    public void Dispose()
    {
        Targets.Remove(_target);
        Send(_bar, Sel("removeStatusItem:"), _statusItem);
        Send(_statusItem, Sel("release"));
        Send(_target, Sel("release"));
        Send(_ready, Sel("release"));
        Send(_accepted, Sel("release"));
    }

    private IntPtr AddMenuItem(IntPtr menu)
    {
        var item = Send(Send(GetClass("NSMenuItem"), Sel("alloc")), Sel("init"));
        Send(item, Sel("setTarget:"), _target);
        Send(item, Sel("setAction:"), Sel(ActionSelector));
        Send(menu, Sel("addItem:"), item);
        Send(item, Sel("release"));
        return item;
    }

    private static unsafe IntPtr RegisterTargetClass()
    {
        var targetClass = AllocateClass(GetClass("NSObject"), "OctopusExternalCaptureMenuTarget", 0);
        delegate* unmanaged<IntPtr, IntPtr, IntPtr, void> action = &OnMenuAction;
        AddMethod(targetClass, Sel(ActionSelector), (IntPtr)action, "v@:@");
        RegisterClass(targetClass);
        return targetClass;
    }

    [UnmanagedCallersOnly]
    private static void OnMenuAction(IntPtr target, IntPtr selector, IntPtr sender)
    {
        if (!Targets.TryGetValue(target, out var item)) return;
        // Closing the menu can remove this status item. Change settings after AppKit finishes tracking the click.
        Dispatcher.UIThread.Post(() =>
        {
            if (sender == item._toggle) item.ToggleRequested?.Invoke();
            else if (sender == item._openSettings) item.SettingsRequested?.Invoke();
        });
    }

    private static unsafe IntPtr LoadImage(string state)
    {
        // Original user-drawn OctoScope PDF, kept as a vector template for Retina and standard displays.
        using var asset = AssetLoader.Open(new Uri($"avares://Octopus/Assets/Icon/capture-menu-{state}.pdf"));
        using var bytes = new MemoryStream();
        asset.CopyTo(bytes);
        fixed (byte* source = bytes.GetBuffer())
        {
            var data = SendBytes(GetClass("NSData"), Sel("dataWithBytes:length:"), (IntPtr)source, (nuint)bytes.Length);
            var image = Send(Send(GetClass("NSImage"), Sel("alloc")), Sel("initWithData:"), data);
            SendSize(image, Sel("setSize:"), new(20, 16.4));
            SendBool(image, Sel("setTemplate:"), true);
            return image;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct ImageSize(double width, double height)
    {
        public readonly double Width = width;
        public readonly double Height = height;
    }

    private static IntPtr NSString(string text) =>
        SendUtf8(GetClass("NSString"), Sel("stringWithUTF8String:"), text);

    [LibraryImport(ObjC, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr GetClass(string name);

    [LibraryImport(ObjC, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr Sel(string name);

    [LibraryImport(ObjC, EntryPoint = "objc_allocateClassPair", StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr AllocateClass(IntPtr superclass, string name, nuint extraBytes);

    [LibraryImport(ObjC, EntryPoint = "class_addMethod", StringMarshalling = StringMarshalling.Utf8)]
    private static partial void AddMethod(IntPtr type, IntPtr selector, IntPtr method, string encoding);

    [LibraryImport(ObjC, EntryPoint = "objc_registerClassPair")]
    private static partial void RegisterClass(IntPtr type);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial IntPtr Send(IntPtr receiver, IntPtr selector);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr argument);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial IntPtr SendDouble(IntPtr receiver, IntPtr selector, double argument);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial void SendBool(IntPtr receiver, IntPtr selector, [MarshalAs(UnmanagedType.I1)] bool argument);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial void SendSize(IntPtr receiver, IntPtr selector, ImageSize size);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial IntPtr SendBytes(IntPtr receiver, IntPtr selector, IntPtr bytes, nuint length);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend", StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr SendUtf8(IntPtr receiver, IntPtr selector, string argument);
}

using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.OpenHarmony;
using Octopus.Mobile.Diagnostics;

namespace Octopus.Mobile.Ohos;

/// <summary>
/// HarmonyOS NativeAOT 入口：向 <c>libavalonia_ohos_bridge.so</c> 导出完整的 <c>avaoh_*</c> 原生符号，
/// 并通过 <see cref="OpenHarmonyHost"/> 以 <see cref="Avalonia.Controls.ApplicationLifetimes.ISingleViewApplicationLifetime"/>
/// 驱动共享的 <see cref="MobileApp"/>。
/// </summary>
public static partial class Program
{
    private static readonly Lazy<OpenHarmonyHost> Host = new(CreateHost);

    private static OpenHarmonyHost CreateHost()
    {
        var launcher = new OpenHarmonyLauncher(OpenHarmonySystemRequests.RequestAsync);
        var storageProvider = new OpenHarmonyStorageProvider(OpenHarmonySystemRequests.RequestAsync, CanPickFolders() != 0);
        OhosPlatform.Configure(launcher, storageProvider, Report);
        MarkPlatformConfiguredAndFlushDeepLink();

        var host = new OpenHarmonyHost(
            ConfigureApp,
            Present,
            Report,
            GetInputWindowId,
            s_initialTheme,
            launcher,
            storageProvider,
            s_initialAccent);
        host.UseInsetsCommands(OpenHarmonySystemRequests.RequestAsync);
        return host;
    }

    private static AppBuilder ConfigureApp() =>
        AppBuilder.Configure<MobileApp>()
            .With(new OpenHarmonyTextDragOptions())
            .UseOctopusMobile()
            .AfterSetup(_ => MobileDiagnostics.AttachDispatcher());

    [UnmanagedCallersOnly(EntryPoint = "avaoh_resize")]
    public static void Resize(long surface, int width, int height, double scaling) =>
        Host.Value.UpdateSurface(surface, width, height, scaling);

    [UnmanagedCallersOnly(EntryPoint = "avaoh_destroy")]
    public static void Destroy(long surface)
    {
        if (Host.IsValueCreated)
        {
            Host.Value.DestroySurface(surface);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "avaoh_touch")]
    public static void Touch(long surface, long contact, int phase, double x, double y)
    {
        if (Host.IsValueCreated)
        {
            Host.Value.Touch(surface, contact, (TouchPhase)phase, x, y);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "avaoh_touch_with_details")]
    public static void TouchWithDetails(
        long surface,
        long contact,
        int phase,
        double x,
        double y,
        int pen,
        int modifiers,
        double pressure,
        double tiltX,
        double tiltY)
    {
        if (Host.IsValueCreated)
        {
            Host.Value.Touch(surface, contact, (TouchPhase)phase, x, y, pen != 0, modifiers, pressure, tiltX, tiltY);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "avaoh_pointer")]
    public static void Pointer(
        long surface,
        int phase,
        int button,
        double x,
        double y,
        double wheelX,
        double wheelY,
        int modifiers)
    {
        if (Host.IsValueCreated)
        {
            Host.Value.HardwarePointer(surface, phase, button, x, y, wheelX, wheelY, modifiers);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "avaoh_pointer_with_gesture")]
    public static void PointerWithGesture(
        long surface,
        int phase,
        int button,
        double x,
        double y,
        double wheelX,
        double wheelY,
        int modifiers,
        long dragGesture)
    {
        if (Host.IsValueCreated)
        {
            Host.Value.HardwarePointer(surface, phase, button, x, y, wheelX, wheelY, modifiers, dragGesture);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "avaoh_key")]
    public static int Key(long surface, int down, int code, int modifiers, int unicode, int locks) =>
        Host.IsValueCreated && Host.Value.HardwareKey(surface, down != 0, code, modifiers, unicode, locks) ? 1 : 0;

    [UnmanagedCallersOnly(EntryPoint = "avaoh_input_blur")]
    public static void InputBlur(long surface)
    {
        if (Host.IsValueCreated)
        {
            Host.Value.HardwareInputBlur(surface);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "avaoh_drag")]
    public static unsafe int ReceiveDrag(
        long surface,
        int phase,
        double x,
        double y,
        int modifiers,
        int formats,
        byte* payload,
        int length)
    {
        if (!Host.IsValueCreated || length is < 0 or > 1_048_576 || (length != 0 && payload is null))
        {
            return 0;
        }

        var data = Encoding.UTF8.GetString(new ReadOnlySpan<byte>(payload, length));
        return (int)Host.Value.ReceiveDragEffect(surface, phase, x, y, modifiers, formats, data);
    }

    [UnmanagedCallersOnly(EntryPoint = "avaoh_accessibility_configure")]
    public static void ConfigureAccessibility(long surface, long registration, int enabled)
    {
        if (Host.IsValueCreated)
        {
            Host.Value.SetAccessibility(surface, registration, enabled != 0);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "avaoh_accessibility_invoke")]
    public static void InvokeAccessibility(long surface, long registration, int id)
    {
        if (Host.IsValueCreated)
        {
            Host.Value.InvokeAccessibility(surface, registration, id);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "avaoh_accessibility_action")]
    public static void AccessibilityAction(
        long surface,
        long registration,
        int id,
        OpenHarmonyAccessibilityAction action)
    {
        if (Host.IsValueCreated)
        {
            Host.Value.InvokeAccessibility(surface, registration, id, action);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "avaoh_paste")]
    public static void Paste()
    {
        if (Host.IsValueCreated)
        {
            Host.Value.PasteToFocusedTextBox();
        }
    }

    [LibraryImport("libavalonia_ohos_bridge.so", EntryPoint = "avaoh_present")]
    private static partial void Present(long surface, nint pixels, int width, int height, int rowBytes);

    [LibraryImport("libavalonia_ohos_bridge.so", EntryPoint = "avaoh_report", StringMarshalling = StringMarshalling.Utf8)]
    private static partial void Report(string message);

    [LibraryImport("libavalonia_ohos_bridge.so", EntryPoint = "avaoh_ime_window_id")]
    private static partial int GetInputWindowId();

    [LibraryImport("libavalonia_ohos_bridge.so", EntryPoint = "avaoh_can_pick_folders")]
    private static partial int CanPickFolders();
}

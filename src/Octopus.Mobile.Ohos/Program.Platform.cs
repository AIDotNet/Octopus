using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Media;
using Avalonia.OpenHarmony;
using Avalonia.Platform;

namespace Octopus.Mobile.Ohos;

/// <summary>
/// 平台生命周期、主题、安全区（AvoidArea）、显示拓扑与子窗口事件的 <c>avaoh_*</c> 导出转发。
/// </summary>
public static partial class Program
{
    private static readonly Lock DeepLinkGate = new();
    private static PlatformThemeVariant s_initialTheme = PlatformThemeVariant.Light;
    private static uint? s_initialAccent;
    private static bool s_platformConfigured;
    private static Uri? s_pendingDeepLink;

    [UnmanagedCallersOnly(EntryPoint = "avaoh_open_uri")]
    public static unsafe int OpenUri(byte* uri, int length)
    {
        if (length is <= 0 or > 65_536 || uri is null)
        {
            return 0;
        }

        try
        {
            var raw = Encoding.UTF8.GetString(new ReadOnlySpan<byte>(uri, length));
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var parsed))
            {
                return 0;
            }

            lock (DeepLinkGate)
            {
                if (!s_platformConfigured)
                {
                    s_pendingDeepLink = parsed;
                    return 1;
                }
            }

            MobileHost.HandleDeepLink(parsed);
            return 1;
        }
        catch (Exception ex)
        {
            Report($"OpenUri failed: {ex.Message}");
            return 0;
        }
    }

    private static void MarkPlatformConfiguredAndFlushDeepLink()
    {
        Uri? pending;
        lock (DeepLinkGate)
        {
            s_platformConfigured = true;
            pending = s_pendingDeepLink;
            s_pendingDeepLink = null;
        }

        if (pending is not null)
        {
            MobileHost.HandleDeepLink(pending);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "avaoh_set_accent")]
    public static void SetAccent(uint argb)
    {
        s_initialAccent = argb;
        if (Host.IsValueCreated)
        {
            Host.Value.SetAccent(argb);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "avaoh_set_lifecycle")]
    public static void SetLifecycle(int transition) =>
        Host.Value.SetLifecycle((OpenHarmonyLifecycleEvent)transition);

    [UnmanagedCallersOnly(EntryPoint = "avaoh_set_theme")]
    public static void SetTheme(int dark)
    {
        s_initialTheme = dark != 0 ? PlatformThemeVariant.Dark : PlatformThemeVariant.Light;
        if (Host.IsValueCreated)
        {
            Host.Value.SetTheme(s_initialTheme);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "avaoh_set_displays")]
    public static void SetDisplays(nint displays, int count) =>
        Host.Value.UpdateNativeDisplays(displays, count);

    [UnmanagedCallersOnly(EntryPoint = "avaoh_set_window_position")]
    public static void SetWindowPosition(long display, int x, int y) =>
        Host.Value.SetWindowPosition(display, new PixelPoint(x, y));

    [UnmanagedCallersOnly(EntryPoint = "avaoh_set_surface_offset")]
    public static void SetSurfaceOffset(long surface, int x, int y) =>
        Host.Value.SetSurfaceOffset(surface, new PixelPoint(x, y));

    [UnmanagedCallersOnly(EntryPoint = "avaoh_request_back")]
    public static int RequestBack() =>
        Host.IsValueCreated && Host.Value.RequestBack() ? 1 : 0;

    [UnmanagedCallersOnly(EntryPoint = "avaoh_set_avoid_area")]
    public static unsafe void SetAvoidArea(int kind, int* data)
    {
        if (data is null)
        {
            return;
        }

        Host.Value.SetWindowAvoidArea((OpenHarmonyAvoidAreaKind)kind, ReadAvoidArea(data));
    }

    [UnmanagedCallersOnly(EntryPoint = "avaoh_set_child_avoid_area")]
    public static unsafe void SetChildAvoidArea(long surface, int kind, int* data)
    {
        if (data is null)
        {
            return;
        }

        Host.Value.SetChildAvoidArea(surface, (OpenHarmonyAvoidAreaKind)kind, ReadAvoidArea(data));
    }

    [UnmanagedCallersOnly(EntryPoint = "avaoh_set_window_inset_properties")]
    public static void SetInsetProperties(int edgeToEdge, int hasColor, uint color) =>
        Host.Value.SetWindowInsetProperties(edgeToEdge != 0, hasColor != 0 ? Color.FromUInt32(color) : null);

    [UnmanagedCallersOnly(EntryPoint = "avaoh_clear_window_insets")]
    public static void ClearInsets()
    {
        if (Host.IsValueCreated)
        {
            Host.Value.ClearWindowInsets();
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "avaoh_report_title_bar")]
    public static void ReportTitleBar(int extended, double height, double buttonInset)
    {
        if (Host.IsValueCreated)
        {
            Host.Value.ReportTitleBar(extended != 0, height, buttonInset);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "avaoh_title_bar_press")]
    public static int TitleBarPress(long surface, int mouse, long contact, double x, double y, int modifiers) =>
        Host.IsValueCreated && Host.Value.DispatchTitleBarPress(surface, mouse != 0, contact, x, y, modifiers) ? 1 : 0;

    [UnmanagedCallersOnly(EntryPoint = "avaoh_update_child_surface")]
    public static void UpdateChildSurface(int key, long token, int width, int height, double scaling)
    {
        if (Host.IsValueCreated)
        {
            Host.Value.UpdateChildSurface(key, token, width, height, scaling);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "avaoh_close_child_surface")]
    public static void CloseChildSurface(int key, long token)
    {
        if (Host.IsValueCreated)
        {
            Host.Value.CloseChildSurface(key, token);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "avaoh_report_child_frame")]
    public static void ReportChildFrame(int key, int windowId, long displayId, int x, int y, int width, int height)
    {
        if (Host.IsValueCreated)
        {
            Host.Value.ReportChildFrame(key, windowId, displayId, new PixelRect(x, y, width, height));
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "avaoh_report_child_event")]
    public static void ReportChildEvent(int key, int state)
    {
        if (Host.IsValueCreated)
        {
            Host.Value.ReportChildEvent(key, (OpenHarmonyChildWindowEvent)state);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "avaoh_request_child_close")]
    public static int RequestChildClose(int key) =>
        Host.IsValueCreated && Host.Value.RequestChildClose(key) ? 1 : 0;

    [UnmanagedCallersOnly(EntryPoint = "avaoh_report_tray_event")]
    public static unsafe void ReportTrayEvent(long id, byte* menuCode, int length)
    {
        if (Host.IsValueCreated && length is >= 0 and <= 256 && (length == 0 || menuCode is not null))
        {
            Host.Value.ReportTrayEvent(id, Encoding.UTF8.GetString(new ReadOnlySpan<byte>(menuCode, length)));
        }
    }

    private static unsafe OpenHarmonyAvoidArea ReadAvoidArea(int* data) =>
        new(ReadRect(data), ReadRect(data + 4), ReadRect(data + 8), ReadRect(data + 12));

    private static unsafe PixelRect ReadRect(int* data) => new(data[0], data[1], data[2], data[3]);
}

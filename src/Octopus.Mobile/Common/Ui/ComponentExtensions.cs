using AwAUI.UI;

namespace Octopus.Mobile.Common.Ui;

/// <summary>What pages ask the window they are shown in for.</summary>
public static class ComponentExtensions
{
    /// <summary>Puts <paramref name="text"/> on the clipboard; false where there is none or the system refuses.</summary>
    public static async Task<bool> CopyTextAsync(this Component component, string text)
    {
        if (component.Root?.Input.Clipboard is not { } clipboard) return false;
        try
        {
            return await clipboard.SetTextAsync(text);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException)
        {
            MobileDiagnosticsLog(ex);
            return false;
        }
    }

    /// <summary>The text on the clipboard, or null.</summary>
    public static async Task<string?> ReadClipboardAsync(this Component component)
    {
        if (component.Root?.Input.Clipboard is not { } clipboard) return null;
        try
        {
            return await clipboard.GetTextAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException)
        {
            MobileDiagnosticsLog(ex);
            return null;
        }
    }

    private static void MobileDiagnosticsLog(Exception ex) => System.Diagnostics.Debug.WriteLine($"Clipboard: {ex.Message}");
}

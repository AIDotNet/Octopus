using System.Diagnostics;

namespace Octopus.Platform.MacOS;

/// <summary>
/// Sends native macOS notifications via <c>/usr/bin/osascript</c> with positional arguments so both signed <c>.app</c>
/// bundles and unsigned local builds deliver Notification Center banners safely without AppleScript string injection (#349).
/// </summary>
public sealed class MacSystemNotificationService : ISystemNotificationService
{
    private const string ScriptWithSound =
        "on run argv\n" +
        "display notification (item 2 of argv) with title (item 1 of argv) sound name \"default\"\n" +
        "end run";

    private const string ScriptSilent =
        "on run argv\n" +
        "display notification (item 2 of argv) with title (item 1 of argv)\n" +
        "end run";

    public void Send(string title, string body, bool playSound = true)
    {
        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(body)) return;
        try
        {
            var psi = BuildStartInfo(title, body, playSound);
            using var process = Process.Start(psi);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            // Never disrupt the desktop UI if osascript is unavailable or blocked.
        }
    }

    internal static ProcessStartInfo BuildStartInfo(string title, string body, bool playSound)
    {
        var psi = new ProcessStartInfo("/usr/bin/osascript")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add(playSound ? ScriptWithSound : ScriptSilent);
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(title ?? "");
        psi.ArgumentList.Add(body ?? "");
        return psi;
    }
}

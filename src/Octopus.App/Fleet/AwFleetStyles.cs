using AwAUI.UI;
using Octopus.Localization;

namespace Octopus.App.Fleet;

/// <summary>Styles of the fleet workbench, registered when the page is first shown.</summary>
[StylesheetAsset("AwFleetStyles.css")]
internal static partial class AwFleetStyles
{
    public const string SourceName = "octopus:fleet/fleet.css";

    private static int s_registered;

    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref s_registered, 1) == 0)
        {
            AppStyleSheets.Register(Css, SourceName);
        }
    }
}

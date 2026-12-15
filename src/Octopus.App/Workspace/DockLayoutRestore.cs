using System.Text;
using System.Text.Json;

namespace Octopus.App.Workspace;

internal static class DockLayoutRestore
{
    // Bound startup work before Arc creates group controls and we hydrate visible tabs.
    // Keep the old policy's largest budget without guessing which monitors a window spans.
    private const int MaxRestoredGroups = 16;

    public static bool CanRestore(string json)
    {
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json));
        var groups = 0;
        try
        {
            while (reader.Read())
            {
                // Arc writes one group property per tab strip, regardless of the number of tabs.
                if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("group"u8) && ++groups > MaxRestoredGroups)
                {
                    return false;
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }
        return groups > 0;
    }
}

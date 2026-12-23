using System.Runtime.CompilerServices;
using Octopus.Remote.Client;

namespace Octopus.App.Bots.Remote;

/// <summary>
/// Counts the views of each conversation per connection. The device keeps one subscription for all of them, so only the
/// last view that leaves may end it.
/// </summary>
internal static class RemoteConversationViewers
{
    private static readonly ConditionalWeakTable<RemoteHostClient, Dictionary<string, int>> ByClient = [];

    public static void Enter(RemoteHostClient client, string itemId)
    {
        var counts = ByClient.GetOrCreateValue(client);
        lock (counts)
        {
            counts[itemId] = counts.GetValueOrDefault(itemId) + 1;
        }
    }

    /// <summary>True when nobody is left.</summary>
    public static bool Leave(RemoteHostClient client, string itemId)
    {
        var counts = ByClient.GetOrCreateValue(client);
        lock (counts)
        {
            var left = counts.GetValueOrDefault(itemId) - 1;
            if (left > 0)
            {
                counts[itemId] = left;
                return false;
            }

            counts.Remove(itemId);
            return true;
        }
    }
}

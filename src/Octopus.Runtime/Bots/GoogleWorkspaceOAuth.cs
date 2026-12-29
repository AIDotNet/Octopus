using Octopus.Core.Bots;
using Octopus.Platform;

namespace Octopus.App.Bots;

internal sealed class GoogleWorkspaceOAuth(BotMcpOAuthClient oauth, ISecretStore? secrets)
{
    internal const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    internal const string Scopes = "https://www.googleapis.com/auth/gmail.readonly https://www.googleapis.com/auth/drive.readonly "
        + "https://www.googleapis.com/auth/calendar.calendarlist.readonly https://www.googleapis.com/auth/calendar.events.readonly";
    private const string ClientService = "Octopus/google-workspace";
    private const string ClientKey = "desktop-client";

    internal static string AuthMode(string appId, string? token) =>
        appId == "google" && BotOAuthCredential.TryDeserialize(token, out var credential) && credential?.TokenEndpoint == TokenEndpoint
            ? "oauth" : "bearer";

    internal static IEnumerable<(string Name, string Url)> Endpoints(BotConnectorBinding binding, string name, string url)
    {
        if (binding.AppId != "google" || url != BotCatalog.GoogleWorkspaceUrl)
        {
            yield return (name, url);
            yield break;
        }

        if (!binding.HasSecret) yield break;
        yield return ("google-gmail", BotCatalog.GoogleWorkspaceUrl);
        yield return ("google-calendar", "https://calendarmcp.googleapis.com/mcp/v1");
        yield return ("google-drive", "https://drivemcp.googleapis.com/mcp/v1");
        yield return ("google-docs", "https://docsmcp.googleapis.com/mcp/v1");
    }

    internal async Task<BotMcpOAuthResult> AuthorizeAsync(string clientId, string clientSecret, CancellationToken cancellationToken)
    {
        var supplied = !string.IsNullOrWhiteSpace(clientId) || !string.IsNullOrWhiteSpace(clientSecret);
        if (!supplied && secrets is { IsAvailable: true })
        {
            var stored = await secrets.GetAsync(ClientService, ClientKey, cancellationToken).ConfigureAwait(false);
            if (stored?.Split('\n', 2) is [var id, var secret])
            {
                clientId = id;
                clientSecret = secret;
            }
        }

        clientId = clientId.Trim();
        clientSecret = clientSecret.Trim();
        if (!clientId.EndsWith(".apps.googleusercontent.com", StringComparison.OrdinalIgnoreCase)
            || clientId.Any(char.IsWhiteSpace) || clientSecret.Length == 0 || clientSecret.Any(char.IsWhiteSpace))
        {
            return new(false, Error: "client");
        }

        var result = await oauth.SignInGoogleAsync(clientId, clientSecret, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded || result.Credential is not { } grant) return result;
        if (!grant.CanRefresh || grant.Scope is null || Scopes.Split(' ').Except(grant.Scope.Split(' '), StringComparer.Ordinal).Any())
        {
            return new(false, Error: "permissions");
        }

        if (supplied && secrets is { IsAvailable: true })
        {
            await secrets.SetAsync(ClientService, ClientKey, clientId + "\n" + clientSecret, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }
}

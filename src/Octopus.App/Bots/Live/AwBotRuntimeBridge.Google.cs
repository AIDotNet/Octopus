using Octopus.App.Localization;
using Octopus.Core.Bots;
using Octopus.Remote.Protocol;

namespace Octopus.App.Bots.Live;

public sealed partial class AwBotRuntimeBridge
{
    internal async Task<AppLangResourceKind> ConnectGoogleAsync(
        BotDefinition bot, string clientId, string clientSecret, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        var remote = AwBotUiHelpers.IsRemote(bot);
        var host = bot.HostDeviceKey;
        var id = bot.Id;
        var client = remote ? ResolveRemoteClient(host) : null;
        if (remote && client is null) return AppLangResourceKind.BotGoogleOffline;
        if (!remote && !_bots.ConnectorRuntime.IsSecretStoreAvailable) return AppLangResourceKind.BotConnectorStoreUnavailable;

        var result = await _bots.ConnectorRuntime.GoogleWorkspace.AuthorizeAsync(clientId, clientSecret, cancellationToken).ConfigureAwait(false);
        if (result.Cancelled) return AppLangResourceKind.BotConnectorOAuthCancelled;
        if (result.Error == "client") return AppLangResourceKind.BotGoogleSetup;
        if (result.Error == "permissions") return AppLangResourceKind.BotGooglePermissions;
        if (!result.Succeeded || result.Credential is not { } grant) return AppLangResourceKind.BotConnectorSetupFailed;

        cancellationToken.ThrowIfCancellationRequested();
        // Use the same refreshable secret representation as a local MCP sign-in. Never put credentials in bot settings.
        var credential = grant.Serialize();
        if (remote && client is not null)
        {
            lock (_gate)
            {
                if (FindRemoteBotLocked(id, NormalizeRemoteHostId(host))?.HostDeviceKey != host)
                {
                    return AppLangResourceKind.BotConnectorSetupFailed;
                }
            }

            if (!ReferenceEquals(client, ResolveRemoteClient(host))) return AppLangResourceKind.BotGoogleOffline;
            var updated = await client.ConfigureBotConnectorAsync(new ConfigureBotConnectorMessage
            {
                BotId = id,
                AppId = "google",
                Url = BotCatalog.GoogleWorkspaceUrl,
                BearerToken = credential,
            }, cancellationToken).ConfigureAwait(false);
            await ReloadHostBotsAsync(bot).ConfigureAwait(false);
            if (updated.Id != id || !updated.Connectors.Any(c => c.AppId == "google" && c.HasSecret && c.Enabled))
            {
                return AppLangResourceKind.BotConnectorSetupFailed;
            }
        }
        else
        {
            var binding = await _bots.AddConnectorWithConfigAsync(id, "google", bearerToken: credential,
                urlOverride: BotCatalog.GoogleWorkspaceUrl, ct: cancellationToken).ConfigureAwait(false);
            if (binding?.HasSecret != true) return AppLangResourceKind.BotConnectorSetupFailed;
            _botStore.Flush();
            DispatchSync();
        }

        return AppLangResourceKind.BotConnectorOAuthSuccess;
    }
}

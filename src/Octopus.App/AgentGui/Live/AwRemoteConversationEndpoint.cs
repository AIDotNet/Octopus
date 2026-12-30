using Octopus.App.Localization;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;

namespace Octopus.App.AgentGui.Live;

/// <summary>A conversation that runs on a paired device or cloud machine, reached through its <see cref="RemoteHostClient"/>.</summary>
/// <param name="reset">Clears the conversation; how depends on what owns it (a bot chat clears its stored session too).</param>
public sealed class AwRemoteConversationEndpoint(
    RemoteHostClient client,
    string itemId,
    Func<CancellationToken, Task> reconnect,
    Func<CancellationToken, Task> reset) : IAwConversationEndpoint
{
    // The host names attachments by file name only, so a prompt sent again finds its files here.
    private readonly Dictionary<string, string> _uploadedPaths = new(StringComparer.Ordinal);

    public string ItemId => itemId;

    public async Task SendPromptAsync(AwComposerSendPayload payload, bool immediate, CancellationToken cancellationToken)
    {
        var attachments = await UploadAttachmentsAsync(payload.Attachments, cancellationToken).ConfigureAwait(false);
        var text = payload.Text.Trim();
        List<AcpMentionMessage>? mentions = null;
        if (client.SupportsAcpMentions)
        {
            mentions = [.. (payload.Mentions ?? [])
                .Where(m => text.Contains(m.DisplayLabel, StringComparison.Ordinal))
                .Select(static m => new AcpMentionMessage
                {
                    Kind = m.Kind,
                    TargetId = m.TargetId,
                    Text = m.DisplayLabel,
                    AgentId = m.AgentId,
                })];
        }

        await client.SendPromptAsync(itemId, text, attachments, mentions, immediate, cancellationToken).ConfigureAwait(false);
    }

    public Task CancelTurnAsync(CancellationToken cancellationToken) => client.CancelTurnAsync(itemId, cancellationToken);

    public Task ReconnectAsync(bool clearResumeSession, CancellationToken cancellationToken) => reconnect(cancellationToken);

    public Task ResetAsync(CancellationToken cancellationToken) => reset(cancellationToken);

    public Task RespondAsync(AcpRespondMessage answer, CancellationToken cancellationToken) => client.RespondAsync(answer, cancellationToken);

    public Task SetOptionAsync(AcpSetOptionMessage option, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(option);
        return client.SetConversationOptionAsync(itemId, option.Kind, option.Value, option.ConfigId, cancellationToken);
    }

    public Task ManageQueueAsync(AcpQueueActionMessage action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        return client.ManageQueueAsync(itemId, action.Action, action.PromptId, cancellationToken);
    }

    public Task StopSubagentAsync(string subagentId, CancellationToken cancellationToken) =>
        client.StopSubagentAsync(itemId, subagentId, cancellationToken);

    public Task RetryTurnAsync(string entryId, CancellationToken cancellationToken) => client.SupportsAcpRetryTurn
        ? client.RetryTurnAsync(itemId, entryId, cancellationToken)
        : throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AgentGuiRemoteRetryUnsupported));

    /// <summary>Sends the files of <paramref name="chips"/> to the host and returns where it put them.</summary>
    public async Task<List<string>> UploadAttachmentsAsync(IReadOnlyList<AwAttachmentChip> chips, CancellationToken cancellationToken)
    {
        await AwPastedImages.WhenSavedAsync(chips, cancellationToken).ConfigureAwait(false);
        var paths = new List<string>(chips.Count);
        foreach (var chip in chips)
        {
            if (string.IsNullOrWhiteSpace(chip.FullPath))
            {
                continue;
            }

            if (!Path.IsPathRooted(chip.FullPath) || !File.Exists(chip.FullPath))
            {
                paths.Add(_uploadedPaths.TryGetValue(chip.FullPath, out var uploaded)
                    ? uploaded
                    : throw new IOException(AppLangResources.Format(AppLangResourceKind.AgentGuiRemoteAttachmentMissing, chip.Label)));
                continue;
            }

            if (!client.SupportsUpload)
            {
                throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AgentGuiRemoteUploadUnsupported));
            }

            var name = Path.GetFileName(chip.FullPath);
            var file = File.OpenRead(chip.FullPath);
            await using (file.ConfigureAwait(false))
            {
                var path = await client.UploadAsync(itemId, name, file, file.Length, progress: null, cancellationToken).ConfigureAwait(false);
                paths.Add(path);
                // The host may run another OS, so its separator is not this one's.
                _uploadedPaths[path[(path.LastIndexOfAny(['/', '\\']) + 1)..]] = path;
            }
        }

        return paths;
    }
}

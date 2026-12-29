using Octopus.Core.Bots;

namespace Octopus.App.Bots.Groups;

public sealed partial class BotGroupService
{
    // A retry needs exactly the finished batch, including results that no longer fit in incremental chat history.
    private static string ReviewRetryContext(IEnumerable<BotGroupMessage> priorHistory, BotGroupMessage review)
    {
        var results = priorHistory
            .Where(m => m.EffectiveRootRequestId == review.EffectiveRootRequestId && m.IsMentionHandoff)
            .Reverse()
            .TakeWhile(m => !m.IsCoordinatorSummary && !m.Turns.Any(t => t.OperationId == review.HandoffSourceOperationId))
            .Reverse()
            .ToList();
        return BotGroupContextBuilder.BuildReviewContextJson(results);
    }

    // A review closes a batch, not the entire owner request. Only a new explicit assignment starts another batch.
    private async Task TryReviewResultsAsync(string groupId, BotGroupMessage completed)
    {
        var rootId = completed.EffectiveRootRequestId;
        var threadId = completed.ThreadId;
        var gate = GateFor(groupId);
        string summaryId;
        string operationId;
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (FindGroup(groupId) is not { CollabMode: BotGroupCollabMode.OrchestratorLed } group) return;
            var room = _store.ReadRoom(groupId);
            var chain = room.Messages.Where(m => m.ThreadId == threadId && m.EffectiveRootRequestId == rootId).ToList();
            var owner = chain.FirstOrDefault(m => m.IsOwner && m.Id == rootId);
            if (owner is null || owner.Turns.Count(t => t.RetryOfOperationId is null) != 1 || chain.Any(m => m.PausedByHopLimit))
            {
                return;
            }

            // The owner can address a worker who invites the actual planner. Return results to the issuer,
            // and never count the previous review (or a previous failed attempt) as a new result.
            var previous = chain.LastOrDefault(m => m.IsCoordinatorSummary) ?? owner;
            var batch = chain.Where(m => m.Sequence > previous.Sequence && m.IsMentionHandoff).ToList();
            if (batch.Count == 0 || batch.Any(m => m.Turns.LastOrDefault() is not
                { Status: BotGroupTurnStatus.Completed, HandedOff: not null }))
            {
                return;
            }

            var issuers = batch.Where(m => m.IsExplicitAssignment)
                .Select(m => m.HandoffSourceOperationId).OfType<string>().ToHashSet(StringComparer.Ordinal);
            if (issuers.Count == 0) return;
            // An issuer who was subsequently assigned work has already been called back as a worker.
            var leadMessage = chain.AsEnumerable().Reverse()
                .TakeWhile(m => m.Sequence >= previous.Sequence)
                .Where(m => m.Turns.Count > 0)
                .DistinctBy(m => m.Turns[^1].BotId, StringComparer.Ordinal)
                .LastOrDefault(m => issuers.Contains(m.Turns[^1].OperationId));
            if (leadMessage is null) return;
            var lead = leadMessage.Turns[^1];
            summaryId = $"summary:{lead.OperationId}";
            if (room.Messages.Any(m => m.Id == summaryId)) return;
            var members = group.GetRoomMembers(threadId);
            if (!IsMemberActiveForRoot(members, lead.BotId, owner.Sequence, lead.ChatId)
                || ResolveMemberBot(members.First(m => m.BotId == lead.BotId)) is not { IsPaused: false })
            {
                return;
            }

            var results = batch.Where(m => m.Sequence > leadMessage.Sequence).ToList();
            if (results.Count == 0) return;
            var turns = ReserveTurns(members, [], [lead.BotId], out _, owner.WorkItemId);
            if (turns.Count != 1) return;
            operationId = turns[0].OperationId;
            var context = BotGroupContextBuilder.BuildReviewContextJson(results);
            var now = _time.GetUtcNow();
            UpdateRoomTracked(groupId, doc =>
            {
                doc.Messages.Add(new BotGroupMessage
                {
                    Id = summaryId,
                    GroupId = groupId,
                    ThreadId = threadId,
                    Sequence = doc.NextSequence++,
                    IsOwner = false,
                    IsMentionHandoff = true,
                    IsCoordinatorSummary = true,
                    HandoffSourceOperationId = lead.OperationId,
                    HopDepth = results.Max(m => m.HopDepth),
                    RootRequestId = rootId,
                    RootSequence = owner.Sequence,
                    WorkItemId = owner.WorkItemId,
                    HandoffContent = owner.Text,
                    Turns = turns,
                    CreatedAt = now,
                });
                doc.PendingDeliveries.Add(new BotGroupPendingDelivery
                {
                    OperationId = operationId,
                    GroupId = groupId,
                    ThreadId = threadId,
                    MessageId = summaryId,
                    ContextJson = context,
                    CreatedAt = now,
                });
            });
        }
        finally
        {
            gate.Release();
        }

        Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Messages, groupId, threadId));
        await DeliverTurnAsync(groupId, summaryId, operationId, CancellationToken.None).ConfigureAwait(false);
    }
}

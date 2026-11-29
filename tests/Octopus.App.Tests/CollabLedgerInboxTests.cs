using Octopus.App.Collab;
using Octopus.App.Collab.Ledger;
using Octopus.Platform;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// The durable inbox half of the ledger: v1 documents still load unchanged, v2 round-trips owner-scoped events with
/// stable ids and a monotonic sequence, idempotency keys are scoped to caller + tool, and unknown future versions are
/// ignored instead of being half-read. Everything goes through the production <see cref="CollabStateStore"/>.
/// </summary>
public sealed class CollabLedgerInboxTests
{
    private sealed class TempPaths(string root) : IAppPaths, IDisposable
    {
        public string DataDirectory { get; set; } = Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");

        public void Dispose()
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static TempPaths NewPaths() =>
        new(Directory.CreateTempSubdirectory("octopus-0c-ledger-").FullName);

    private const string RealV1Document = """
        {
          "version": 1,
          "id_seq": 12,
          "event_seq": 9,
          "tasks": [
            {
              "task_id": "task_7_abcd",
              "caller": "parent-item",
              "target": "worker-item",
              "agent": "codex",
              "title": "Check the ledger",
              "goal": "Check the ledger",
              "isolation": "shared",
              "thread_id": "thr_3_efgh",
              "status": "Completed",
              "activity": "Agreed & completed",
              "result": "It round-trips.",
              "created": "2026-11-28T10:00:00+00:00",
              "completed": "2026-11-28T10:01:00+00:00",
              "seq": 8
            }
          ],
          "threads": [
            {
              "thread_id": "thr_3_efgh",
              "title": "Ledger",
              "initiator": "parent-item",
              "participants": ["parent-item", "worker-item"],
              "hops": 1,
              "max_hops": 6,
              "status": "agreed",
              "updated": "2026-11-28T10:01:00+00:00",
              "seq": 9,
              "messages": [
                {
                  "id": "msg_4_ijkl",
                  "from": "worker-item",
                  "from_label": "Worker",
                  "from_agent": "codex",
                  "to": "parent-item",
                  "to_label": "Parent",
                  "round": 1,
                  "text": "It round-trips.",
                  "status": "agreed",
                  "user": false,
                  "at": "2026-11-28T10:01:00+00:00"
                }
              ]
            }
          ],
          "seen": { "parent-item": { "task_7_abcd": 8, "thr_3_efgh": 9 } }
        }
        """;

    private static void WriteDocument(CollabStateStore store, string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
        File.WriteAllText(store.FilePath, json);
    }

    [Fact]
    public void A_real_v1_document_loads_unchanged_and_is_upgraded_on_the_next_write()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        WriteDocument(store, RealV1Document);

        using var ledger = new CollabLedger(store);
        ledger.Restore();

        Assert.Equal("Check the ledger", ledger.Tasks["task_7_abcd"].Goal);
        Assert.Equal(CollabTaskStatus.Completed, ledger.Tasks["task_7_abcd"].Status);
        Assert.True(ledger.Threads.ContainsKey("thr_3_efgh"));
        Assert.Equal(9L, ledger.Seen["parent-item"]["thr_3_efgh"]);
        Assert.Empty(ledger.Inbox);
        Assert.Equal(9L, ledger.LatestEventSeq);

        CollabInboxEvent added;
        lock (ledger.Gate)
        {
            added = ledger.AppendEvent(
                "parent-item", "worker-item", "report", "thr_3_efgh", "task_7_abcd", null, "delivered",
                """{"message":"A new report"}""", "reply_thread", "worker-run-1");
        }
        Assert.True(added.Seq > 9);
        Assert.True(ledger.Flush());

        var saved = File.ReadAllText(store.FilePath);
        Assert.Contains("\"version\":2", saved, StringComparison.Ordinal);
        Assert.Contains("\"inbox\"", saved, StringComparison.Ordinal);
        Assert.Contains(added.EventId, saved, StringComparison.Ordinal);
    }

    [Fact]
    public void V2_round_trips_events_with_stable_ids_and_owner_scoped_reads()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        string firstA, secondA, onlyB;
        long cursorA;

        using (var writer = new CollabLedger(store))
        {
            lock (writer.Gate)
            {
                firstA = writer.AppendEvent("owner-a", "worker", "report", "t1", null, null, "recorded", """{"message":"one"}""").EventId;
                secondA = writer.AppendEvent("owner-a", "worker", "report", "t2", null, null, "delivered", """{"message":"two"}""").EventId;
                onlyB = writer.AppendEvent("owner-b", "worker", "report", "t3", null, null, "recorded", """{"message":"three"}""").EventId;
            }
            Assert.True(writer.Flush());
        }

        using var reader = new CollabLedger(store);
        reader.Restore();

        List<CollabInboxEvent> eventsA;
        List<CollabInboxEvent> eventsB;
        List<CollabInboxEvent> afterCursor;
        List<CollabInboxEvent> otherOwner;
        lock (reader.Gate)
        {
            eventsA = reader.ReadEventsAfter("owner-a", 0, 100);
            eventsB = reader.ReadEventsAfter("owner-b", 0, 100);
            cursorA = eventsA[^1].Seq;
            afterCursor = reader.ReadEventsAfter("owner-a", cursorA, 100);
            otherOwner = reader.ReadEventsAfter("owner-c", 0, 100);
        }

        Assert.Equal(new[] { firstA, secondA }, eventsA.Select(e => e.EventId));
        Assert.True(eventsA[0].Seq < eventsA[1].Seq);
        Assert.Equal(onlyB, Assert.Single(eventsB).EventId);
        Assert.Empty(otherOwner);
        Assert.Empty(afterCursor);
        Assert.Equal("""{"message":"two"}""", eventsA[1].Payload);
    }

    [Fact]
    public void An_unrecognized_future_document_is_not_half_read_and_can_be_replaced()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        WriteDocument(store, """{"version":3,"id_seq":4,"event_seq":4,"tasks":[{"task_id":"future","caller":"a","target":"b","agent":"codex","goal":"g"}],"threads":[],"seen":{}}""");

        using var ledger = new CollabLedger(store);
        ledger.Restore();

        Assert.Empty(ledger.Tasks);
        Assert.Empty(ledger.Threads);
        Assert.Empty(ledger.Inbox);
        Assert.Equal(0L, ledger.LatestEventSeq);
    }

    [Fact]
    public void An_idempotency_key_is_scoped_to_the_caller_and_the_tool()
    {
        using var ledger = new CollabLedger(store: null);
        lock (ledger.Gate)
        {
            var first = ledger.AppendEvent("owner", "caller", "report", "t1", null, null, "recorded", null, "reply_thread", "run-1");
            var again = ledger.AppendEvent("owner", "caller", "report", "t1", null, null, "recorded", null, "reply_thread", "run-1");
            var otherTool = ledger.AppendEvent("owner", "caller", "report", "t1", null, null, "recorded", null, "send_message", "run-1");
            var otherCaller = ledger.AppendEvent("owner", "caller-2", "report", "t1", null, null, "recorded", null, "reply_thread", "run-1");

            Assert.Same(first, again);
            Assert.Equal(3, ledger.Inbox.Count);
            Assert.NotEqual(first.EventId, otherTool.EventId);
            Assert.NotEqual(first.EventId, otherCaller.EventId);
            Assert.Same(first, ledger.FindIdempotentEvent("caller", "reply_thread", "run-1"));
        }

        lock (ledger.Gate)
        {
            Assert.True(ledger.RemoveEvent(ledger.Inbox[0].EventId));
        }
        Assert.Null(ledger.FindIdempotentEvent("caller", "reply_thread", "run-1"));
    }

    [Fact]
    public void A_failed_store_write_reports_false_and_a_retry_after_recovery_succeeds()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);

        using var ledger = new CollabLedger(store);
        lock (ledger.Gate)
        {
            ledger.AppendEvent("owner", "caller", "report", null, null, null, "recorded", """{"message":"x"}""");
        }

        // A file where the collab directory should be makes the production atomic writer fail.
        var blocked = Path.Combine(paths.DataDirectory, "blocked");
        Directory.CreateDirectory(blocked);
        File.WriteAllText(Path.Combine(blocked, "collab"), "not a directory");
        paths.DataDirectory = blocked;
        Assert.False(ledger.Flush());

        paths.DataDirectory = Path.Combine(Path.GetDirectoryName(paths.CacheDirectory)!, "data-again");
        Assert.True(ledger.Flush());
        Assert.True(File.Exists(store.FilePath));

        using var reader = new CollabLedger(store);
        reader.Restore();
        Assert.Single(reader.Inbox);
    }
}

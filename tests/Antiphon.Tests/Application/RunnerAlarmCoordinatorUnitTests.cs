using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0726 runner alarm state machine over an in-memory <see cref="IRunnerAlarmStore"/> (CARD-1729 Phase 9). The flap,
/// down-since and later-runner-failure cases moved here from RunnerAlarmCoordinatorTests: they read only pinned tasks
/// the fake hands back. The open-status, specialist and repository filters stay on PostgreSQL there and in
/// Phase9RunnerAlarmStoreTests.
/// </summary>
[Category("Unit")]
public sealed class RunnerAlarmCoordinatorUnitTests
{
    private static readonly DateTimeOffset T0 = new(2026, 9, 26, 1, 2, 3, TimeSpan.Zero);

    [Test]
    public async Task a_flap_inside_the_grace_leaves_no_trace()
    {
        var source = Down("server2", "transport_abort");
        var state = new RunnerAlarmState();
        var notifier = new RecordingNotifier();
        var logger = new ListLogger<RunnerAlarmCoordinator>();
        var store = new Store();
        var coordinator = Build(store, source, state, notifier, logger: logger);

        await coordinator.EvaluateRunnersAsync(T0, CancellationToken.None);
        source.Rows[0] = source.Rows[0] with { Eligible = true, DisconnectReason = null };
        await coordinator.EvaluateRunnersAsync(T0.AddSeconds(60), CancellationToken.None);

        state.Current.Episodes.ShouldBeEmpty();
        notifier.Notes.ShouldBeEmpty();
        logger.Entries.ShouldNotContain(entry => entry.Level > LogLevel.Debug
            && entry.Message.Contains("server2", StringComparison.Ordinal));
        store.PinnedReads.ShouldBe(0, "nothing was raised, so nothing was counted");
    }

    [Test]
    public async Task down_since_uses_the_last_disconnect_after_the_last_resolution()
    {
        var source = new FakeEligibilitySource();
        source.Rows.Add(Row("server2", true, true, null));
        var state = new RunnerAlarmState();
        var coordinator = Build(new Store(), source, state, new RecordingNotifier());

        await coordinator.EvaluateRunnersAsync(T0, CancellationToken.None);
        state.Current.Episodes.ShouldBeEmpty();

        source.Rows[0] = Row("server2", true, false, "transport_abort", T0.AddSeconds(10));
        await coordinator.EvaluateRunnersAsync(T0.AddSeconds(100), CancellationToken.None);
        state.Current.Episodes.ShouldHaveSingleItem().DownSince.ShouldBe(T0.AddSeconds(10));
        await coordinator.EvaluateRunnersAsync(T0.AddSeconds(189), CancellationToken.None);
        state.Current.Episodes.ShouldHaveSingleItem().RaisedAt.ShouldBeNull();
        await coordinator.EvaluateRunnersAsync(T0.AddSeconds(190), CancellationToken.None);
        state.Current.Episodes.ShouldHaveSingleItem().RaisedAt.ShouldBe(T0.AddSeconds(190));

        source.Rows[0] = source.Rows[0] with { Eligible = true, DisconnectReason = null };
        await coordinator.EvaluateRunnersAsync(T0.AddSeconds(300), CancellationToken.None);
        source.Rows[0] = Row("server2", true, false, "transport_abort", T0.AddSeconds(10));
        await coordinator.EvaluateRunnersAsync(T0.AddSeconds(400), CancellationToken.None);
        state.Current.Episodes.ShouldHaveSingleItem().DownSince.ShouldBe(T0.AddSeconds(400));
    }

    [Test]
    public async Task a_later_runner_failure_does_not_resend_notes_already_sent()
    {
        var pa = Guid.NewGuid();
        var pb = Guid.NewGuid();
        var store = new Store();
        store.Pin("a", pa);
        store.Pin("b", pb);
        store.Live["a"] = 1;
        store.Live["b"] = 1;
        var source = new FakeEligibilitySource();
        source.Rows.Add(Row("a", true, false, "transport_abort"));
        source.Rows.Add(Row("b", true, false, "socket_closed"));
        var state = new RunnerAlarmState();
        var notifier = new RecordingNotifier();
        var exclusion = new FakeExclusion();
        var coordinator = Build(store, source, state, notifier, exclusion);

        await coordinator.EvaluateRunnersAsync(T0, CancellationToken.None);
        exclusion.ThrowFor = "b";
        await Should.ThrowAsync<InvalidOperationException>(() =>
            coordinator.EvaluateRunnersAsync(T0.AddSeconds(180), CancellationToken.None));

        var raised = state.Current.Episodes.Single(episode => episode.RunnerId == "a");
        raised.RaisedAt.ShouldBe(T0.AddSeconds(180));
        raised.NotifiedSessionIds.ShouldBe([pa]);
        raised.LiveSessions.ShouldBe(1);
        notifier.Notes.Count(note => note.SessionId == pa).ShouldBe(1);

        exclusion.ThrowFor = null;
        await coordinator.EvaluateRunnersAsync(T0.AddSeconds(181), CancellationToken.None);
        notifier.Notes.Count(note => note.SessionId == pa).ShouldBe(1);
    }

    [Test]
    public async Task pending_recovery_rows_are_dropped_when_gone_or_sent_and_rehinted_only_while_unattempted()
    {
        var store = new Store();
        var gone = Note(Guid.NewGuid());
        var sent = Note(Guid.NewGuid());
        var tried = Note(Guid.NewGuid());
        var waiting = Note(Guid.NewGuid());
        store.Messages[sent.RowId!.Value] = new RunnerAlarmQueuedMessage(QueuedMessageStatus.Sent, 1);
        store.Messages[tried.RowId!.Value] = new RunnerAlarmQueuedMessage(QueuedMessageStatus.Pending, 2);
        store.Messages[waiting.RowId!.Value] = new RunnerAlarmQueuedMessage(QueuedMessageStatus.Pending, 0);
        store.Sessions[waiting.RowId!.Value] = waiting.SessionId;
        var state = new RunnerAlarmState();
        state.Publish(state.Current with { PendingRecoveries = [gone, sent, tried, waiting] });
        var flushes = new DropNthFlushQueue(dropAt: 0);
        var coordinator = Build(store, new FakeEligibilitySource(), state, new RecordingNotifier(), flushes: flushes);

        await coordinator.EvaluateRunnersAsync(T0, CancellationToken.None);

        state.Current.PendingRecoveries.ShouldBe([tried, waiting]);
        store.RehintAsked.ShouldHaveSingleItem().ShouldBe([waiting.RowId!.Value]);
        flushes.Calls.ShouldBe([waiting.SessionId]);
    }

    [Test]
    public async Task registered_repositories_are_the_store_paths_without_case_insensitive_duplicates_in_read_order()
    {
        var store = new Store { Paths = { "C:/repo/a", "C:/Repo/A", "C:/repo/b", "c:/repo/b", "C:/repo/c" } };
        var coordinator = Build(store, new FakeEligibilitySource(), new RunnerAlarmState(), new RecordingNotifier());

        (await coordinator.RegisteredRepositoriesAsync(CancellationToken.None)).ShouldBe(["C:/repo/a", "C:/repo/b", "C:/repo/c"]);
    }

    private static PendingRecoveryNote Note(Guid rowId) =>
        new("server2", Guid.NewGuid(), rowId, "[runner server2 recovered]", "body");

    private static RunnerAlarmCoordinator Build(
        Store store, FakeEligibilitySource source, RunnerAlarmState state, RecordingNotifier notifier,
        FakeExclusion? exclusion = null, ListLogger<RunnerAlarmCoordinator>? logger = null,
        CompletionNoteFlushQueue? flushes = null) =>
        new(source, exclusion ?? new FakeExclusion(), state, new RepositoryChildJournalInspector(new LandingGit()), store, notifier,
            flushes ?? new CompletionNoteFlushQueue(), Options.Create(new AlarmSettings()),
            logger ?? new ListLogger<RunnerAlarmCoordinator>());

    private static FakeEligibilitySource Down(string id, string reason)
    {
        var source = new FakeEligibilitySource();
        source.Rows.Add(Row(id, true, false, reason));
        return source;
    }

    private static RunnerEligibilitySnapshot Row(string id, bool enabled, bool eligible, string? reason,
        DateTimeOffset? disconnected = null) =>
        new(id, id, enabled, eligible, reason, disconnected, 0);

    private sealed class Store : IRunnerAlarmStore
    {
        public List<string> Paths { get; } = [];
        public Dictionary<string, List<RunnerAlarmPinnedTask>> Pinned { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> Live { get; } = new(StringComparer.Ordinal);
        public Dictionary<Guid, RunnerAlarmQueuedMessage> Messages { get; } = [];
        public Dictionary<Guid, Guid> Sessions { get; } = [];
        public List<Guid[]> RehintAsked { get; } = [];
        public int PinnedReads { get; private set; }

        public void Pin(string runnerId, Guid parent) =>
            (Pinned.TryGetValue(runnerId, out var list) ? list : Pinned[runnerId] = [])
                .Add(new RunnerAlarmPinnedTask(Guid.NewGuid(), parent, AgentTaskReplyTo.Session));

        public Task<List<string>> ListRepositoryPathsAsync(CancellationToken ct) => Task.FromResult(Paths.ToList());

        public Task<RunnerAlarmQueuedMessage?> FindQueuedMessageAsync(Guid messageId, CancellationToken ct) =>
            Task.FromResult(Messages.GetValueOrDefault(messageId));

        public Task<List<Guid>> ListUnattemptedPendingSessionsAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken ct)
        {
            RehintAsked.Add([.. messageIds]);
            return Task.FromResult(messageIds
                .Where(id => Messages.TryGetValue(id, out var row) && row is { Status: QueuedMessageStatus.Pending, DeliveryAttempts: 0 })
                .Select(id => Sessions[id]).Distinct().ToList());
        }

        public Task<List<RunnerAlarmPinnedTask>> ListPinnedTasksAsync(string runnerId, CancellationToken ct)
        {
            PinnedReads++;
            return Task.FromResult(Pinned.GetValueOrDefault(runnerId)?.ToList() ?? []);
        }

        public Task<int> CountLiveSessionsAsync(string runnerId, CancellationToken ct) => Task.FromResult(Live.GetValueOrDefault(runnerId));
    }
}

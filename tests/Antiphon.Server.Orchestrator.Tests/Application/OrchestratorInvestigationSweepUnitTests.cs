using System.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="OrchestratorInvestigationSweepService"/> over an in-memory <see cref="IOrchestratorInvestigationSweepStore"/>
/// (CARD-1729 Phase 9): the candidate union, one save per new incident, the watermark, and the known run's message
/// update. OrchestratorInvestigationSweepTests keeps the PostgreSQL scenarios; Phase9OrchestratorInvestigationSweepStoreTests
/// covers the queries.
/// </summary>
[Category("Unit")]
public sealed class OrchestratorInvestigationSweepUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task A_cold_run_raises_one_incident_on_the_owner_saves_once_and_a_second_pass_reads_past_the_watermark()
    {
        var world = new World();
        var sessionId = Guid.NewGuid();
        var owner = Guid.NewGuid();
        world.Owners.Owner = owner;
        world.Store.SeedColdRun(sessionId);

        (await world.SweepSessionAsync(sessionId)).ShouldBe(1);
        var incident = world.Store.Incidents.ShouldHaveSingleItem();
        incident.AgentId.ShouldBe(owner);
        incident.SessionId.ShouldBe(sessionId);
        incident.Kind.ShouldBe(AgentIncidentKind.OrchestratorInvestigation);
        incident.Severity.ShouldBe(AlertSeverity.Warning);
        incident.FailureReason.ShouldStartWith("runStartSeq=");
        incident.CreatedAt.ShouldBe(Now.UtcDateTime);
        world.Work.Saves.ShouldBe(1);
        world.Store.EntryReads.ShouldBe([(sessionId, 0L)]);

        (await world.SweepSessionAsync(sessionId)).ShouldBe(0);
        world.Store.EntryReads.Last().ShouldBe((sessionId, world.Store.LastSequence));
        world.Store.LookbackReads.ShouldBe(0, "no new entries, so no lookback");
        world.Work.Saves.ShouldBe(1);
    }

    [Test]
    public async Task A_known_run_updates_its_tracked_message_only_when_the_text_changed()
    {
        var world = new World();
        var sessionId = Guid.NewGuid();
        world.Store.SeedColdRun(sessionId);
        (await world.SweepSessionAsync(sessionId)).ShouldBe(1);
        var incident = world.Store.Incidents.Single();
        var message = incident.Message;

        // A fresh instance has no watermark, so it re-reads the run and finds its key.
        var fresh = new World(world.Store);
        (await fresh.SweepSessionAsync(sessionId)).ShouldBe(0);
        fresh.Work.Saves.ShouldBe(0, "same message, nothing to save");

        incident.Message = "stale";
        var third = new World(world.Store);
        (await third.SweepSessionAsync(sessionId)).ShouldBe(0);
        incident.Message.ShouldBe(message);
        third.Work.Saves.ShouldBe(1);
        world.Store.Incidents.Count.ShouldBe(1);
    }

    [Test]
    public void The_store_bundle_literal_is_the_orchestrator_bundle_key() =>
        Antiphon.Server.Infrastructure.Data.OrchestratorInvestigationSweepStore.OrchestratorBundleKey
            .ShouldBe(InstructionBundles.Orchestrator);

    [Test]
    public async Task An_empty_session_reads_nothing_after_its_entries()
    {
        var world = new World();
        var sessionId = Guid.NewGuid();
        (await world.SweepSessionAsync(sessionId)).ShouldBe(0);
        world.Store.DispatchReads.ShouldBe(0, "a session with no entries and no watermark stops before the dispatch read");
        world.Work.Saves.ShouldBe(0);
    }

    [Test]
    public async Task SweepAsync_is_off_when_disabled_and_otherwise_sweeps_the_distinct_union_of_candidates()
    {
        var off = new World(enabled: false);
        (await off.Service.SweepAsync(default)).ShouldBe(0);
        off.Store.CandidateReads.ShouldBe(0);

        var world = new World();
        var cold = Guid.NewGuid();
        var other = Guid.NewGuid();
        world.Store.SeedColdRun(cold);
        world.Store.Dispatching = [cold, other];
        world.Store.BundleSessionTexts = ["not-a-guid", other.ToString("D")];
        world.Store.OrchestratorTaskSessions = [cold];

        (await world.Service.SweepAsync(default)).ShouldBe(1);
        world.Store.CandidateReads.ShouldBe(1);
        world.Store.Cutoffs.ShouldAllBe(c => c == Now.UtcDateTime - OrchestratorInvestigationSweepService.BehaviourLookback);
        world.Store.EntryReads.Select(r => r.SessionId).ShouldBe([cold, other]);
    }

    [Test]
    public async Task The_dispatch_and_report_history_is_read_only_for_a_new_source_read()
    {
        var world = new World();
        var session = Guid.NewGuid();
        world.Store.SeedColdRun(session);
        (await world.SweepSessionAsync(session)).ShouldBe(1);
        (world.Store.DispatchReads, world.Store.ReportReads).ShouldBe((1, 1));

        (await world.SweepSessionAsync(session)).ShouldBe(0);
        (world.Store.DispatchReads, world.Store.ReportReads).ShouldBe((1, 1), "no new entry");

        var quiet = Guid.NewGuid();
        world.Store.Append(quiet, TranscriptKinds.UserPrompt, null, null, "Please look into why launches fail");
        world.Store.Append(quiet, TranscriptKinds.ToolCall, "Bash", """{"command":"git status --short"}""", null);
        (await world.SweepSessionAsync(quiet)).ShouldBe(0);
        (world.Store.DispatchReads, world.Store.ReportReads).ShouldBe((1, 1), "no source read");

        world.Store.Append(quiet, TranscriptKinds.ToolCall, "Read",
            """{"file_path":"C:\\src\\Antiphon\\server\\Application\\Services\\Foo.cs"}""", null);
        (await world.SweepSessionAsync(quiet)).ShouldBe(0);
        (world.Store.DispatchReads, world.Store.ReportReads).ShouldBe((2, 2));
        world.Store.EntryReads[^1].Watermark.ShouldBe(2, "the quiet pass moved the watermark");
    }

    /// <summary>mutation: look for a dispatch's place among the dispatches as well. red: the fresh one gets the old one's place.</summary>
    [Test]
    [Arguments(false, 1)]
    [Arguments(true, 0)]
    public async Task A_dispatch_just_before_the_reads_counts_although_there_is_an_older_one(bool fresh, int raised)
    {
        var world = new World();
        var session = Guid.NewGuid();
        world.Store.SeedColdRun(session);
        world.Store.DispatchTimes.Add(Now.UtcDateTime.AddHours(-2));
        if (fresh)
            world.Store.DispatchTimes.Add(Now.UtcDateTime.AddMinutes(-9.5));

        (await world.SweepSessionAsync(session)).ShouldBe(raised);
    }

    private sealed class World
    {
        public FakeStore Store { get; }
        public FakeOwners Owners { get; } = new();
        public CountingWork Work { get; } = new();
        public OrchestratorInvestigationSweepService Service { get; }

        public World(FakeStore? store = null, bool enabled = true)
        {
            Store = store ?? new FakeStore();
            var settings = new SupervisionSettings();
            settings.OrchestratorInvestigation.Enabled = enabled;
            var services = new ServiceCollection();
            services.AddSingleton<IOrchestratorInvestigationSweepStore>(Store);
            services.AddSingleton<ISessionOwnerLookupStore>(Owners);
            services.AddSingleton<IUnitOfWork>(Work);
            Service = new OrchestratorInvestigationSweepService(
                services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                Options.Create(settings), new FakeTimeProvider(Now),
                NullLogger<OrchestratorInvestigationSweepService>.Instance);
        }

        public Task<int> SweepSessionAsync(Guid sessionId) =>
            Service.SweepSessionAsync(Store, Owners, Work, sessionId, default);
    }

    private sealed class FakeStore : IOrchestratorInvestigationSweepStore
    {
        private readonly Dictionary<Guid, List<OrchestratorInvestigationEntry>> _entries = [];

        public List<Guid> Dispatching { get; set; } = [];
        public List<string> BundleSessionTexts { get; set; } = [];
        public List<Guid> OrchestratorTaskSessions { get; set; } = [];
        public List<AgentIncident> Incidents { get; } = [];
        public List<(Guid SessionId, long Watermark)> EntryReads { get; } = [];
        public List<DateTime> Cutoffs { get; } = [];
        public List<DateTime> DispatchTimes { get; } = [];
        public int LookbackReads { get; private set; }
        public int DispatchReads { get; private set; }
        public int ReportReads { get; private set; }
        public int CandidateReads { get; private set; }
        public long LastSequence { get; private set; }

        public void SeedColdRun(Guid sessionId)
        {
            var rows = new List<OrchestratorInvestigationEntry>();
            long seq = 0;
            void Add(string kind, string? tool, string? input, string? text, int minutesAgo) => rows.Add(new(
                ++seq, kind, Now.UtcDateTime.AddMinutes(-minutesAgo), tool, input, null, text));
            for (var i = 0; i < 15; i++)
                Add(TranscriptKinds.ToolCall, "Bash", """{"command":"git status --short"}""", null, 40 - i);
            Add(TranscriptKinds.UserPrompt, null, null, "Please look into why launches fail", 10);
            Add(TranscriptKinds.ToolCall, "Read", """{"file_path":"C:\\src\\Antiphon\\server\\Application\\Services\\Foo.cs"}""", null, 9);
            Add(TranscriptKinds.ToolCall, "Read", """{"file_path":"C:\\src\\Antiphon\\server\\Application\\Services\\Bar.cs"}""", null, 8);
            Add(TranscriptKinds.ToolCall, "Read", """{"file_path":"C:\\src\\Antiphon\\server\\Application\\Services\\Baz.cs"}""", null, 7);
            _entries[sessionId] = rows;
            LastSequence = seq;
        }

        public Task<List<Guid>> ListDispatchingSessionIdsAsync(DateTime cutoff, CancellationToken ct)
        {
            CandidateReads++;
            Cutoffs.Add(cutoff);
            return Task.FromResult(Dispatching);
        }

        public Task<List<string>> ListOrchestratorBundleSessionTextsAsync(CancellationToken ct) =>
            Task.FromResult(BundleSessionTexts);

        public Task<List<Guid>> ListOrchestratorTaskSessionIdsAsync(DateTime cutoff, CancellationToken ct)
        {
            Cutoffs.Add(cutoff);
            return Task.FromResult(OrchestratorTaskSessions);
        }

        public Task<List<OrchestratorInvestigationEntry>> ListEntriesAfterAsync(
            Guid sessionId, long watermark, CancellationToken ct)
        {
            EntryReads.Add((sessionId, watermark));
            return Task.FromResult(_entries.GetValueOrDefault(sessionId, []).Where(e => e.Sequence > watermark).ToList());
        }

        public Task<List<OrchestratorInvestigationEntry>> ListLookbackEntriesAsync(
            Guid sessionId, long watermark, CancellationToken ct)
        {
            LookbackReads++;
            return Task.FromResult(_entries.GetValueOrDefault(sessionId, [])
                .Where(e => e.Sequence <= watermark && e.Sequence > watermark - 256).ToList());
        }

        public Task<List<DateTime>> ListDispatchTimesAsync(Guid sessionId, CancellationToken ct)
        {
            DispatchReads++;
            return Task.FromResult(DispatchTimes);
        }

        public Task<List<(string Body, DateTime SentAt)>> ListSentReportsAsync(Guid sessionId, CancellationToken ct)
        {
            ReportReads++;
            return Task.FromResult(new List<(string Body, DateTime SentAt)>());
        }

        public void Append(Guid sessionId, string kind, string? tool, string? input, string? text)
        {
            if (!_entries.TryGetValue(sessionId, out var rows))
                _entries[sessionId] = rows = [];
            rows.Add(new(rows.Count + 1, kind, Now.UtcDateTime, tool, input, null, text));
        }

        public Task<List<string?>> ListInvestigationReasonsAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(Incidents.Where(i => i.SessionId == sessionId).Select(i => i.FailureReason).ToList());

        public Task<AgentIncident?> FindRunIncidentAsync(Guid sessionId, string runStartKey, CancellationToken ct) =>
            Task.FromResult(Incidents.FirstOrDefault(i => i.SessionId == sessionId && i.FailureReason == runStartKey));

        public void AddIncident(AgentIncident incident) => Incidents.Add(incident);
    }

    private sealed class FakeOwners : ISessionOwnerLookupStore
    {
        public Guid? Owner { get; set; }

        public Task<Guid?> FindStandingOwnerAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(Owner);

        public Task<Guid?> FindNewestExistingTaskAgentAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<Guid?>(null);
    }

    private sealed class CountingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;

        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true) =>
            throw new NotSupportedException();

        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            return Task.CompletedTask;
        }

        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new NotSupportedException();

        public void Discard() => throw new NotSupportedException();
    }
}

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
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="BootReplyWatchdogService"/> over an in-memory <see cref="IBootReplyWatchdogStore"/> and unit of work, resolved
/// from the sweep scope (CARD-1729 Phase 9): an overdue armed session that no always-on agent owns gets one generic diagnostic
/// naming the queued prompt and the rows since, is disarmed and saved once; an episode already on record adds and saves
/// nothing; a session owned by an active delegate task is left to the dispatcher. Phase9BootReplyWatchdogStoreTests covers the
/// queries; BootReplyWatchdogTests and the standing fixtures cover the sweep against PostgreSQL.
/// </summary>
[Category("Unit")]
public sealed class BootReplyWatchdogServiceUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task An_overdue_unowned_session_gets_one_diagnostic_and_is_disarmed_in_one_save()
    {
        var session = Armed();
        var store = new FakeStore(session) { Prompt = new BootReplyPromptRow { At = Now.AddMinutes(-12), Kind = TranscriptKinds.QueuedUserPrompt } };
        store.Kinds.Add($"{TranscriptKinds.ToolCall}@6");
        var work = new CountingWork();

        (await SweepAsync(store, work)).ShouldBe(1);

        var incident = store.Added.ShouldHaveSingleItem();
        (incident.SessionId, incident.FailureReason, incident.Kind).ShouldBe((session.Id, "bootSeq=5", AgentIncidentKind.LivenessProbeFailed));
        incident.Message.ShouldStartWith("Boot queued prompt record at sequence 5");
        incident.Message.ShouldContain($"rows since: {TranscriptKinds.ToolCall}@6");
        (session.BootPromptSequence, session.BootReplyDueAt).ShouldBe((null, null));
        work.Saves.ShouldBe(1);
        store.Calls.Where(c => !c.StartsWith("keys ", StringComparison.Ordinal)).ShouldBe(["live", "rows 5", "owners", "task-owner", "exists bootSeq=5", "prompt 5", "kinds 5"]);
    }

    [Test]
    public async Task An_episode_on_record_or_a_delegate_owned_session_adds_and_saves_nothing()
    {
        var recorded = new FakeStore(Armed()) { Exists = true };
        var recordedWork = new CountingWork();
        (await SweepAsync(recorded, recordedWork)).ShouldBe(0);
        recorded.Added.ShouldBeEmpty();
        recordedWork.Saves.ShouldBe(0);

        var delegated = new FakeStore(Armed()) { TaskOwner = StandingBootTaskOwner.Working };
        var delegatedWork = new CountingWork();
        (await SweepAsync(delegated, delegatedWork)).ShouldBe(0);
        delegated.Added.ShouldBeEmpty();
        delegated.Calls.ShouldNotContain(c => c.StartsWith("exists", StringComparison.Ordinal));
        delegatedWork.Saves.ShouldBe(0);
    }

    private static AgentSession Armed() => new()
    {
        Id = Guid.NewGuid(), Status = SessionStatus.Running, StartedAt = Now.AddMinutes(-20), CreatedAt = Now.AddMinutes(-20),
        BootPromptSequence = 5, BootReplyDueAt = Now.AddMinutes(-1),
    };

    private static async Task<int> SweepAsync(FakeStore store, CountingWork work)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IBootReplyWatchdogStore>(store);
        services.AddSingleton<IUnitOfWork>(work);
        await using var provider = services.BuildServiceProvider();
        var sweep = new BootReplyWatchdogService(
            provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new DelegationSettings()), new FixedClock(Now),
            NullLogger<BootReplyWatchdogService>.Instance);
        return await sweep.SweepAsync(default);
    }

    private sealed class FixedClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now, TimeSpan.Zero);
    }

    private sealed class FakeStore(AgentSession session) : IBootReplyWatchdogStore, ISessionOwnerLookupStore, ISessionContextUsageStore
    {
        public List<string> Calls { get; } = [];
        public List<AgentIncident> Added { get; } = [];
        public List<string> Kinds { get; } = [];
        public BootReplyPromptRow? Prompt { get; init; }
        public bool Exists { get; init; }
        public StandingBootTaskOwner TaskOwner { get; init; } = StandingBootTaskOwner.None;

        public IBootReplyStore Replies => throw new NotSupportedException("no reply predicate expected for an armed session");
        public ISessionOwnerLookupStore Owners => this;
        public ISessionContextUsageStore ContextUsage => this;

        public Task<List<AgentSession>> ListLiveAsync(CancellationToken ct) { Calls.Add("live"); return Task.FromResult(new List<AgentSession> { session }); }
        public Task<IReadOnlyList<StandingBootOwner>> ReadOwnersAsync(Guid sessionId, CancellationToken ct) { Calls.Add("owners"); return Task.FromResult<IReadOnlyList<StandingBootOwner>>([]); }
        public Task<StandingBootTaskOwner> ReadTaskOwnerAsync(Guid sessionId, CancellationToken ct) { Calls.Add("task-owner"); return Task.FromResult(TaskOwner); }
        public Task<List<string?>> ReadIncidentKeysAsync(AgentSession s, string prefix, CancellationToken ct) { Calls.Add($"keys {prefix}"); return Task.FromResult(new List<string?>()); }
        public Task<List<BootReplyRow>> ReadRowsAfterAsync(AgentSession s, long sequence, CancellationToken ct) { Calls.Add($"rows {sequence}"); return Task.FromResult(new List<BootReplyRow>()); }
        public Task<bool> IncidentExistsAsync(AgentSession s, string key, CancellationToken ct) { Calls.Add($"exists {key}"); return Task.FromResult(Exists); }
        public Task<BootReplyPromptRow?> ReadPromptAsync(AgentSession s, long sequence, CancellationToken ct) { Calls.Add($"prompt {sequence}"); return Task.FromResult(Prompt); }
        public Task<List<string>> ReadKindsAfterAsync(AgentSession s, long sequence, CancellationToken ct) { Calls.Add($"kinds {sequence}"); return Task.FromResult(Kinds); }
        public void AddIncident(AgentIncident incident) => Added.Add(incident);
        public IStandingBootWarningStore OpenWarningStore(BootPromptReader readBootPrompt) => throw new NotSupportedException("no standing receipt expected");

        public Task<Guid?> FindStandingOwnerAsync(Guid sessionId, CancellationToken ct) => Task.FromResult<Guid?>(null);
        public Task<Guid?> FindNewestExistingTaskAgentAsync(Guid sessionId, CancellationToken ct) => Task.FromResult<Guid?>(null);
        public Task<List<TranscriptContextRow>?> LoadDiagnosticRowsAsync(ContextDiagnosticSession s, bool usesTurnSums, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<List<(Guid SessionId, TranscriptContextRow Row)>> LoadFullnessRowsAsync(List<Guid> sessionIds, CancellationToken ct) =>
            Task.FromResult(new List<(Guid SessionId, TranscriptContextRow Row)>());
    }

    private sealed class CountingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true) =>
            throw new InvalidOperationException("no transaction expected");
        public Task SaveAsync(CancellationToken ct) { Saves++; return Task.CompletedTask; }
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new InvalidOperationException("no TrySave expected");
        public void Discard() { }
    }
}

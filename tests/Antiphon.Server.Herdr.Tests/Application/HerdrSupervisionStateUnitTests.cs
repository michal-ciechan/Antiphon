using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class HerdrSupervisionStateUnitTests
{
    [Test]
    [Arguments(1, true)]
    [Arguments(10, false)]
    public async Task A_limit_of_one_holds_on_the_first_qualifying_attempt(int limit, bool held)
    {
        var state = await ObserveAsync(HerdrSupervisionFailureKind.PaneClosed, limit: limit);
        (state.HerdrFailureHeldAt is not null).ShouldBe(held);
    }

    [Test]
    public async Task Null_evidence_neither_counts_nor_resets()
    {
        var state = await ObserveAsync(null, streak: 2);
        state.HerdrConsecutiveFailures.ShouldBe(2);
    }

    [Test]
    [Arguments(SessionBackend.PtyHost, false)]
    [Arguments(SessionBackend.Herdr, true)]
    public async Task PtyHost_and_pool_sessions_never_move_the_herdr_streak(SessionBackend backend, bool pool)
    {
        var state = await ObserveAsync(HerdrSupervisionFailureKind.PaneClosed, backend: backend, pool: pool);
        state.HerdrConsecutiveFailures.ShouldBe(0);
    }

    [Test]
    public async Task C2941_an_observation_that_finds_nothing_new_changes_nothing()
    {
        var written = DateTime.UnixEpoch.AddDays(1);
        (await ObserveAsync(null, updatedAt: written)).UpdatedAt.ShouldBe(written);
        (await ObserveAsync(HerdrSupervisionFailureKind.PaneClosed, updatedAt: written)).UpdatedAt.ShouldBeGreaterThan(written);
    }

    private static async Task<AgentSupervisionState> ObserveAsync(HerdrSupervisionFailureKind? evidence,
        int limit = 3, int streak = 0, SessionBackend backend = SessionBackend.Herdr, bool pool = false,
        DateTime updatedAt = default)
    {
        var unitOfWork = new InMemoryDatabase().OpenUnitOfWork();
        var store = new InMemoryHerdrSupervisionStateStore(unitOfWork);
        var agentId = Guid.NewGuid();
        var session = new AgentSession
        {
            Id = Guid.NewGuid(), StartedAt = DateTime.UnixEpoch, SessionBackend = backend,
            Status = SessionStatus.Failed, HerdrSupervisionFailureKind = evidence,
        };
        store.Agents.Insert(new Agent
        {
            Id = agentId, Name = "standing", AlwaysOn = true, IsPoolDelegate = pool,
            PersistentSessionId = session.Id.ToString("D"),
        });
        store.Sessions.Insert(session);
        store.States.Insert(new AgentSupervisionState { AgentId = agentId, HerdrConsecutiveFailures = streak, UpdatedAt = updatedAt });
        var service = new HerdrSupervisionStateService(store, unitOfWork, new InMemoryRowLocks(unitOfWork),
            Options.Create(new SupervisionSettings { HerdrFailureLimit = limit }), TimeProvider.System, new UnownedLaunches());
        await service.ObserveAsync(agentId, false, false, default);
        return store.States.Snapshot().ShouldHaveSingleItem();
    }
}

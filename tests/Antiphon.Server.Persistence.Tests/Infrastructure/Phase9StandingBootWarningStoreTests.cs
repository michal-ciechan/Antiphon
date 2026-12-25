using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9StandingBootWarningStoreTests
{
    [Test]
    public async Task Contended_session_is_skipped_and_uncommitted_warning_is_discarded()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var blocker = new AppDbContext(options);
        var now = DateTime.UtcNow;
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
        blocker.AgentSessions.Add(session);
        await blocker.SaveChangesAsync();

        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = budget.Token;
        await using var held = await new EfUnitOfWork(blocker).BeginAsync(ct);
        (await new EfRowLocks(blocker).LockAsync<AgentSession>(session.Id, ct)).ShouldBeTrue();

        await using var store = new StandingBootWarningStore(new AppDbContext(options),
            (_, _, _, _) => throw new InvalidOperationException("This test does not read prompts."));
        const string prefix = "StandingBoot ";
        const string key = prefix + "phase9";
        await using (await store.UnitOfWork.BeginAsync(ct, joinExisting: false))
        {
            (await store.TryLockSessionAsync(session.Id, ct)).ShouldBeNull();
            await held.CommitAsync(ct);
            (await store.TryLockSessionAsync(session.Id, ct)).ShouldNotBeNull().Id.ShouldBe(session.Id);

            store.AddWarning(new AgentIncident
            {
                Id = Guid.NewGuid(), SessionId = session.Id, Kind = AgentIncidentKind.LivenessProbeFailed,
                Severity = AlertSeverity.Warning, FailureReason = key, CreatedAt = now,
            });
            await store.UnitOfWork.SaveAsync(ct);
            (await store.ReadWarningKeysAsync(session.Id, prefix, ct)).ShouldHaveSingleItem().ShouldBe(key);
        }
        (await store.ReadWarningKeysAsync(session.Id, prefix, ct)).ShouldBeEmpty();
    }
}

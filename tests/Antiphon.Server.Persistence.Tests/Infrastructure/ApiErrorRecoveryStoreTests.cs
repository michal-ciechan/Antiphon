using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class ApiErrorRecoveryStoreTests
{
    [Test]
    public async Task Adoption_queries_keep_turn_end_order_and_only_load_older_unresolved_rows()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var store = new ApiErrorRecoveryStore(db);
        var unitOfWork = new EfUnitOfWork(db);
        var now = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
        db.AgentSessions.Add(session);

        TranscriptEntry Entry(long sequence, string kind, bool isError, DateTime createdAt) => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = sequence, Uuid = "stub",
            Kind = kind, IsApiError = isError, CreatedAt = createdAt, Text = $"entry-{sequence}",
        };

        db.TranscriptEntries.AddRange(
            Entry(4, TranscriptKinds.TurnEnd, true, now),
            Entry(3, TranscriptKinds.AssistantText, true, now),
            Entry(2, TranscriptKinds.TurnEnd, true, now),
            Entry(1, TranscriptKinds.AssistantText, true, now),
            Entry(5, TranscriptKinds.TurnEnd, false, now),
            Entry(6, TranscriptKinds.TurnEnd, true, now.AddHours(-2)));
        await unitOfWork.SaveAsync(default);

        var stubs = await store.LoadRecentStubsAsync(now.AddHours(-1), default);
        stubs.Select(s => s.Sequence).ShouldBe([2L, 4L]);
        var siblings = await store.LoadSiblingsAsync([(session.Id, "stub")], default);
        siblings[(session.Id, "stub")].ShouldBe("entry-1");

        ApiErrorRecovery Recovery(long sequence, DateTime? resolvedAt = null) => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, StubSequence = sequence,
            DetectedAt = now, ResolvedAt = resolvedAt, Classification = ApiErrorClassification.Transient,
        };

        var older = Recovery(2);
        store.Add(older);
        store.Add(Recovery(1, now));
        store.Add(Recovery(5));
        await unitOfWork.SaveAsync(default);
        unitOfWork.Discard();

        await using var tx = await unitOfWork.BeginAsync(default, joinExisting: false);
        var tracked = (await store.LoadOlderUnresolvedAsync(session.Id, 4, default)).ShouldHaveSingleItem();
        tracked.Id.ShouldBe(older.Id);
        tracked.ResolvedAt = now;
        store.Add(Recovery(4));
        await unitOfWork.SaveAsync(default);
        await tx.RollbackAsync(default);

        await using var verify = new AppDbContext(options);
        (await verify.ApiErrorRecoveries.SingleAsync(r => r.Id == older.Id)).ResolvedAt.ShouldBeNull();
        (await verify.ApiErrorRecoveries.AnyAsync(r => r.AgentSessionId == session.Id && r.StubSequence == 4)).ShouldBeFalse();
    }
}

using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9SubscriptionUsageMonitorStoreTests
{
    [Test]
    public async Task Sweep_reads_find_eligible_sessions_claims_newest_samples_and_one_save_adds_a_sample()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var at = DateTime.UnixEpoch.AddDays(1);
        var codex = Phase9Rows.Session(AgentKind.Codex, SessionStatus.Running, at);
        var stopped = Phase9Rows.Session(AgentKind.Codex, SessionStatus.Stopped, at);
        var raw = Phase9Rows.Session(AgentKind.Raw, SessionStatus.Running, at);
        var owner = new Agent
        {
            Id = Guid.NewGuid(), Name = "usage" + Guid.NewGuid().ToString("N")[..6], Slug = "usage" + Guid.NewGuid().ToString("N")[..6],
            PersistentSessionId = codex.Id.ToString("D"),
        };
        await using (var seed = new AppDbContext(options))
        {
            seed.AgentSessions.AddRange(codex, stopped, raw);
            seed.Agents.Add(owner);
            seed.SubscriptionUsageSamples.AddRange(Sample(codex.Id, at), Sample(codex.Id, at.AddMinutes(5)));
            seed.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = codex.Id, Body = "pending", Status = QueuedMessageStatus.Pending,
            });
            await seed.SaveChangesAsync();
        }

        await using var db = new AppDbContext(options);
        var store = new SubscriptionUsageMonitorStore(db);
        (await store.ListEligibleSessionsAsync([AgentKind.Codex], default)).ShouldBe([(codex.Id, AgentKind.Codex)],
            "Running sessions of an eligible kind only");
        (await store.ListClaimingAgentsAsync([codex.Id.ToString("D"), raw.Id.ToString("D")], default))
            .ShouldHaveSingleItem().Id.ShouldBe(owner.Id);
        (await store.NewestSampleAtAsync([codex.Id, raw.Id], default))
            .ShouldBe(new Dictionary<Guid, DateTime> { [codex.Id] = at.AddMinutes(5) });
        (await store.IsRunningAsync(codex.Id, default)).ShouldBeTrue();
        (await store.IsRunningAsync(stopped.Id, default)).ShouldBeFalse();
        (await store.HasPendingMessagesAsync(codex.Id, default)).ShouldBeTrue();
        (await store.HasPendingMessagesAsync(raw.Id, default)).ShouldBeFalse();
        (await store.IsWorkingAsync(raw.Id, default)).ShouldBeFalse("an empty transcript is idle");
        db.ChangeTracker.Entries().ShouldBeEmpty("the sweep reads are untracked");

        store.AddSample(Sample(raw.Id, at.AddMinutes(9)));
        await new EfUnitOfWork(db).SaveAsync(default);
        await using var verify = new AppDbContext(options);
        (await new SubscriptionUsageMonitorStore(verify).NewestSampleAtAsync([raw.Id], default))[raw.Id]
            .ShouldBe(at.AddMinutes(9));
    }

    private static SubscriptionUsageSample Sample(Guid sessionId, DateTime observedAt) => new()
    {
        Id = Guid.NewGuid(), Provider = AgentKind.Codex, SubscriptionKey = "phase9", ObservedAt = observedAt,
        AgentSessionId = sessionId, SourceCommand = "/status", ParseStatus = SubscriptionUsageParseStatus.Parsed,
        RawExcerpt = "seeded",
    };
}

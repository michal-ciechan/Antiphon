using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9StandingSeatAndOperatorDeliveryStoreTests
{
    [Test]
    public async Task Seat_store_selects_owners_and_stages_a_candidate_under_the_owner_lock()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var now = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);
        var owner = new Agent
        {
            Id = Guid.NewGuid(), Name = "Primary", Slug = "compatibility-primary",
            WorkingDirectory = "repo", CreatedAt = now, UpdatedAt = now,
        };
        var alternate = new Agent
        {
            Id = Guid.NewGuid(), Name = "Alternate", Slug = "alternate",
            StandingSpecialistOwnerId = owner.Id, StandingSpecialistRole = AgentTaskRole.Check,
            WorkingDirectory = "repo", CreatedAt = now, UpdatedAt = now,
        };
        db.AddRange(owner, alternate);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new StandingSpecialistSeatStore(db);
        (await store.ReadOwnersAsync(owner.Slug!, default)).ShouldHaveSingleItem().Id.ShouldBe(owner.Id);
        (await store.ReadAlternatesAsync(default)).ShouldHaveSingleItem().Id.ShouldBe(alternate.Id);

        var unit = new EfUnitOfWork(db);
        await using var tx = await unit.BeginAsync(default);
        (await new EfRowLocks(db).LockAsync<Agent>(owner.Id, default)).ShouldBeTrue();
        var tracked = await store.ReadTrackedOwnerAsync(owner.Id, default);
        tracked.StandingSpecialistOwnerId = owner.Id;
        tracked.StandingSpecialistRole = AgentTaskRole.Check;
        store.AddCandidate(new StandingSpecialistCandidateState
        {
            Id = Guid.NewGuid(), AgentId = owner.Id, PhysicalAgentId = alternate.Id,
            AgentKind = AgentKind.ClaudeCode, ModelLevel = AgentModelLevel.Medium,
            Enabled = true, DeclaredAt = now, UpdatedAt = now,
        });
        await unit.SaveAsync(default);

        await using var observer = new AppDbContext(options);
        (await observer.StandingSpecialistCandidateStates.AnyAsync()).ShouldBeFalse();
        await tx.CommitAsync(default);
        (await observer.StandingSpecialistCandidateStates.SingleAsync()).PhysicalAgentId.ShouldBe(alternate.Id);
        (await observer.Agents.SingleAsync(a => a.Id == owner.Id)).StandingSpecialistOwnerId.ShouldBe(owner.Id);
    }

    [Test]
    public async Task Operator_delivery_store_reads_due_rows_and_stages_the_audit_on_their_card()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var (board, card) = await Phase9Rows.BoardWithCardAsync(db, "CARD-1729");
        var now = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);
        var channel = new ChatChannel
        {
            Id = Guid.NewGuid(), Enabled = true, Provider = "telegram", ExternalId = "fixture-operator",
            CreatedAt = now, UpdatedAt = now,
        };
        var audit = new CardComment { Id = Guid.NewGuid(), CardId = card, Body = "original", Author = "test", CreatedAt = now };
        db.AddRange(channel, audit);
        await db.SaveChangesAsync();

        var store = new ExpectationOperatorDeliveryStore(db);
        var directive = new ExpectationDirectiveSettings { Id = "fixture-operator", BoardId = board, AuditCardId = card, OperatorChannelId = channel.Id };
        var timing = new ExpectationTimingSettings();
        var digest = await store.ResolveDigestAsync(directive, timing, default);
        digest.ShouldBe(ExpectationDirectiveDigest.Compute(directive, timing, "telegram\u001ffixture-operator"));
        var episode = new ExpectationEpisode
        {
            Id = Guid.NewGuid(), DirectiveId = directive.Id, ConfigDigest = digest, SubjectKey = "fixture",
            FirstObservedAt = now, LastObservedAt = now,
        };
        var due = Nudge(1, ExpectationOperatorOutboxState.Due, null);
        var repeat = Nudge(2, ExpectationOperatorOutboxState.Published, now.AddMinutes(-timing.RepeatMinutes));
        var recent = Nudge(3, ExpectationOperatorOutboxState.Published, now.AddMinutes(-1));
        db.AddRange(episode, due, repeat, recent);
        await db.SaveChangesAsync();

        (await store.ReadDueIdsAsync(directive.Id, digest, now, timing.RepeatMinutes, default)).ShouldBe([due.Id, repeat.Id]);
        (await store.FindEnabledChannelAsync(channel.Id, default)).ShouldNotBeNull().ExternalId.ShouldBe(channel.ExternalId);
        (await store.FindRouteAsync(channel.Id, default)).ShouldNotBeNull().Enabled.ShouldBeTrue();
        (await store.HasOpenEpisodeAsync([episode.Id], digest, default)).ShouldBeTrue();
        (await store.ReadNudgeAsync(due.Id, default)).ShouldNotBeSameAs(due);
        await store.AddNudgeAuditAsync(due.Id, "page accepted", "test", TimeProvider.System, default);
        await using var observer = new AppDbContext(options);
        (await observer.CardComments.CountAsync()).ShouldBe(1);
        await new EfUnitOfWork(db).SaveAsync(default);
        (await observer.CardComments.SingleAsync(c => c.Body == "page accepted")).CardId.ShouldBe(card);

        ExpectationNudge Nudge(int ordinal, ExpectationOperatorOutboxState state, DateTime? publishedAt) => new()
        {
            Id = Guid.NewGuid(), DirectiveId = directive.Id, ConfigDigest = digest, Ordinal = ordinal,
            OperatorOutboxState = state, OperatorPublishedAt = publishedAt,
            OperatorNextAttemptAt = now.AddMinutes(ordinal), CreatedAt = now,
            AuditCommentId = audit.Id, Body = "prompt", BodyDigest = ExpectationDirectiveDigest.HashUtf8("prompt"),
        };
    }
}

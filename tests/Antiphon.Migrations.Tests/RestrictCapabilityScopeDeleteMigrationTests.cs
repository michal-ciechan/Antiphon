using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Migrations.Tests;

/// <summary>
/// CARD-2315: the migration revokes every live grant whose board or project scope an earlier delete already cleared
/// (the audit trail records a scope the row no longer has) or whose issued scope cannot be read (no Issued event, or a
/// detail at the 4000-character cap that may have lost its tail), never silently keeping a widened grant live. A grant
/// issued unscoped stays live. Both scope foreign keys become ON DELETE RESTRICT; Down restores SET NULL and never
/// un-revokes.
/// </summary>
[Category("Integration")]
[MigrationTarget(Target, needsPredecessor: true)]
public sealed class RestrictCapabilityScopeDeleteMigrationTests
{
    private const string Target = "20261219170741_RestrictCapabilityScopeDelete";
    private const string BoardFk = "FK_DelegationCapabilities_Boards_BoardId";
    private const string ProjectFk = "FK_DelegationCapabilities_Projects_ProjectId";
    private static readonly DateTime At = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime R0 = new(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task C2315_Up_revokes_widened_and_unknown_grants_and_restricts_both_foreign_keys(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        var seed = await SeedAsync(db, ct);
        (await DeleteRuleAsync(db, BoardFk, ct)).ShouldBe('n');
        var before = await db.Database.SqlQuery<DateTime>($"""SELECT now() AS "Value" """).SingleAsync(ct);

        await db.Database.MigrateAsync(Target, ct);

        await using var read = MigrationDatabase.Open(schema.ConnectionString);
        var rows = await read.DelegationCapabilities.AsNoTracking().ToDictionaryAsync(c => c.Id, ct);
        foreach (var revoked in new[] { seed.BoardWidened, seed.ProjectWidened, seed.NoHistory, seed.Truncated, seed.TruncatedAstral })
        {
            var row = rows[revoked];
            var revokedAt = row.RevokedAt.ShouldNotBeNull($"{row.Name} must be revoked");
            revokedAt.ShouldBeGreaterThanOrEqualTo(before);
            var added = await RevokedEventsAsync(read, revoked, ct);
            var single = added.ShouldHaveSingleItem($"{row.Name} gets exactly one Revoked event");
            single.Detail.ShouldBe($"name={row.Name}; reason=scope-deleted-before-card-2315");
            single.At.ShouldBe(revokedAt);
        }

        foreach (var kept in new[] { seed.Intact, seed.Unscoped })
        {
            rows[kept].RevokedAt.ShouldBeNull($"{rows[kept].Name} stays live");
            (await RevokedEventsAsync(read, kept, ct)).ShouldBeEmpty();
        }

        rows[seed.AlreadyRevoked].RevokedAt.ShouldBe(R0);
        (await RevokedEventsAsync(read, seed.AlreadyRevoked, ct)).ShouldHaveSingleItem().At.ShouldBe(R0);
        rows.Values.Select(c => (c.Id, c.BoardId, c.ProjectId)).Order()
            .ShouldBe(seed.Scopes.Order(), "the migration never changes a scope column");
        (await DeleteRuleAsync(read, BoardFk, ct)).ShouldBe('r');
        (await DeleteRuleAsync(read, ProjectFk, ct)).ShouldBe('r');
    }

    [Test]
    public async Task C2315_Down_restores_set_null_and_keeps_the_revocations(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        await SeedAsync(db, ct);
        var predecessor = (await db.Database.GetAppliedMigrationsAsync(ct)).Last();
        await db.Database.MigrateAsync(Target, ct);
        var afterUp = await StateAsync(db, ct);
        afterUp.Count(s => s.RevokedAt is not null).ShouldBe(6, "five repaired plus the already revoked grant");

        await db.Database.MigrateAsync(predecessor, ct);

        await using var read = MigrationDatabase.Open(schema.ConnectionString);
        (await DeleteRuleAsync(read, BoardFk, ct)).ShouldBe('n');
        (await DeleteRuleAsync(read, ProjectFk, ct)).ShouldBe('n');
        (await StateAsync(read, ct)).ShouldBe(afterUp, "Down never un-revokes");
    }

    private sealed record Seed(
        Guid Intact, Guid BoardWidened, Guid ProjectWidened, Guid Unscoped, Guid NoHistory, Guid Truncated,
        Guid AlreadyRevoked, Guid TruncatedAstral, List<(Guid, Guid?, Guid?)> Scopes);

    private static async Task<Seed> SeedAsync(AppDbContext db, CancellationToken ct)
    {
        var project = new Project
        {
            Id = Guid.NewGuid(), Name = $"c2315-{Guid.NewGuid():N}", GitRepositoryUrl = "https://example.test/c2315.git",
            CreatedAt = At, UpdatedAt = At,
        };
        var board = new Board
        {
            Id = Guid.NewGuid(), ProjectId = project.Id, Name = "c2315 board", MaxConcurrentSessions = 1,
            CreatedAt = At, UpdatedAt = At,
        };
        var b0 = board.Id.ToString();
        var deletedBoard = Guid.NewGuid().ToString();
        var deletedProject = Guid.NewGuid().ToString();
        List<object> rows = [project, board];
        List<(Guid, Guid?, Guid?)> scopes = [];

        Guid Grant(string name, Guid? boardId, Guid? projectId, string? issuedTail, DateTime? revokedAt = null,
            int padTo = 0, string padChar = "x")
        {
            var capability = new DelegationCapability
            {
                Id = Guid.NewGuid(), Name = name, TokenHash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                RootsJson = """["/r"]""", BoardId = boardId, ProjectId = projectId, CreatedAt = At, RevokedAt = revokedAt,
            };
            rows.Add(capability);
            scopes.Add((capability.Id, boardId, projectId));
            if (issuedTail is not null)
            {
                var detail = $"name={name}; roots=/r; {issuedTail}";
                if (padTo > 0)
                {
                    // Whole padChar units only (never a lone surrogate), then ASCII x up to exactly padTo UTF-16 units.
                    var room = padTo - detail.Length;
                    var pad = string.Concat(Enumerable.Repeat(padChar, room / padChar.Length));
                    detail = $"name={name}; roots=/r{pad}{new string('x', room - pad.Length)}; {issuedTail}";
                }
                rows.Add(Event(capability.Id, DelegationCapabilityEventType.Issued, detail, At));
            }

            if (revokedAt is { } r)
                rows.Add(Event(capability.Id, DelegationCapabilityEventType.Revoked, $"name={name}; roots=/r; {issuedTail}", r));
            return capability.Id;
        }

        var seed = new Seed(
            Intact: Grant("c2315-i-intact", board.Id, null, $"boardId={b0}; projectId="),
            BoardWidened: Grant("c2315-ii-board-widened", null, null, $"boardId={deletedBoard}; projectId="),
            ProjectWidened: Grant("c2315-iii-project-widened", board.Id, null, $"boardId={b0}; projectId={deletedProject}"),
            Unscoped: Grant("c2315-iv-unscoped", null, null, "boardId=; projectId="),
            NoHistory: Grant("c2315-v-no-history", null, project.Id, null),
            Truncated: Grant("c2315-vi-truncated", board.Id, null, $"boardId={b0}; projectId=",
                padTo: DelegationCapabilityEvent.DetailMaxLength),
            AlreadyRevoked: Grant("c2315-vii-revoked", null, null, $"boardId={deletedBoard}; projectId=", revokedAt: R0),
            // CARD-2633: the C# writer caps UTF-16 units; each U+1F600 is two units but one code point, so SQL length()
            // reads this capped detail as shorter than the cap. A cut exactly after projectId= on a grant whose project
            // SET NULL cleared then reads as intact and issued without a project.
            TruncatedAstral: Grant("c2315-viii-truncated-astral", board.Id, null, $"boardId={b0}; projectId=",
                padTo: DelegationCapabilityEvent.DetailMaxLength, padChar: "\U0001F600"),
            Scopes: scopes);
        await MigrationDatabase.InsertAsync(db, ct, [.. rows]);

        var truncated = await db.DelegationCapabilityEvents.AsNoTracking()
            .SingleAsync(e => e.CapabilityId == seed.Truncated, ct);
        truncated.Detail.Length.ShouldBe(DelegationCapabilityEvent.DetailMaxLength);
        truncated.Detail.ShouldEndWith($"; boardId={b0}; projectId=");
        var astral = await db.DelegationCapabilityEvents.AsNoTracking()
            .SingleAsync(e => e.CapabilityId == seed.TruncatedAstral, ct);
        astral.Detail.Length.ShouldBe(DelegationCapabilityEvent.DetailMaxLength);
        astral.Detail.ShouldEndWith($"; boardId={b0}; projectId=");
        astral.Detail.ShouldContain("\U0001F600");
        var codePoints = await db.Database.SqlQuery<int>($"""
            SELECT length("Detail") AS "Value" FROM "DelegationCapabilityEvents" WHERE "CapabilityId" = {seed.TruncatedAstral}
            """).SingleAsync(ct);
        codePoints.ShouldBeLessThan(DelegationCapabilityEvent.DetailMaxLength,
            "non-vacuity: SQL length() reads the capped astral detail as below the cap");
        return seed;
    }

    private static DelegationCapabilityEvent Event(Guid capabilityId, DelegationCapabilityEventType type, string detail, DateTime at) =>
        new() { Id = Guid.NewGuid(), CapabilityId = capabilityId, Type = type, Detail = detail, At = at };

    private static Task<List<DelegationCapabilityEvent>> RevokedEventsAsync(AppDbContext db, Guid capabilityId, CancellationToken ct) =>
        db.DelegationCapabilityEvents.AsNoTracking()
            .Where(e => e.CapabilityId == capabilityId && e.Type == DelegationCapabilityEventType.Revoked)
            .ToListAsync(ct);

    private static async Task<List<(Guid Id, DateTime? RevokedAt, int Events)>> StateAsync(AppDbContext db, CancellationToken ct) =>
        (await db.DelegationCapabilities.AsNoTracking()
            .Select(c => new { c.Id, c.RevokedAt, Events = c.Events.Count })
            .ToListAsync(ct))
        .Select(s => (s.Id, s.RevokedAt, s.Events)).Order().ToList();

    private static async Task<char> DeleteRuleAsync(AppDbContext db, string constraint, CancellationToken ct) =>
        (await db.Database.SqlQuery<string>($"""
            SELECT confdeltype::text AS "Value" FROM pg_constraint
            WHERE conname = {constraint} AND connamespace = current_schema()::regnamespace
            """).SingleAsync(ct))[0];
}

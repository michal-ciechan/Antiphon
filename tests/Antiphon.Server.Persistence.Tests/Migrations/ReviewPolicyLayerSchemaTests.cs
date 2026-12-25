using System.Text.Json.Nodes;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #160: after the migration the policy layer tables and the run's <c>PolicyHash</c> and <c>EffectivePolicy</c> columns
/// exist; a layer's writes and its delete round-trip through the store as revisions (who, when, why, tombstone), and a run's
/// policy stamp round-trips through jsonb and can be queried there.
/// </summary>
[Category("Integration")]
public sealed class ReviewPolicyLayerSchemaTests
{
    [Test]
    public async Task Migrated_policy_layer_tables_and_run_stamp_round_trip()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261206220000_AddReviewPolicyLayers");

        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT table_name || ':' || column_name || ':' || data_type || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema()
              AND (table_name IN ('ReviewPolicyLayers', 'ReviewPolicyLayerRevisions')
                OR (table_name = 'ReviewRuns' AND column_name IN ('PolicyHash', 'EffectivePolicy')))
            """).ToListAsync();
        columns.ShouldContain("ReviewPolicyLayers:PolicyJson:jsonb:NO");
        columns.ShouldContain("ReviewPolicyLayers:Scope:character varying:NO");
        columns.ShouldContain("ReviewPolicyLayerRevisions:Reason:character varying:YES");
        columns.ShouldContain("ReviewPolicyLayerRevisions:Deleted:boolean:NO");
        columns.ShouldContain("ReviewRuns:PolicyHash:character varying:YES");
        columns.ShouldContain("ReviewRuns:EffectivePolicy:jsonb:YES");
        var indexes = await db.Database.SqlQueryRaw<string>("""
            SELECT indexname AS "Value" FROM pg_indexes WHERE schemaname = current_schema() AND tablename LIKE 'ReviewPolicyLayer%'
            """).ToListAsync();
        indexes.ShouldContain("IX_ReviewPolicyLayers_Scope_Key");
        indexes.ShouldContain("PK_ReviewPolicyLayerRevisions");

        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var store = new ReviewPolicyStore(db);
        await store.WriteAsync("team", "acme/payments", """{ "post": [{ "round": 1, "minConfidence": 0.6 }] }""", "alice", "stricter round 1", now,
            CancellationToken.None);
        await store.WriteAsync("team", "acme/payments", """{ "post": [{ "round": 1, "minConfidence": 0.7 }] }""", "bob", "stricter still", now.AddHours(1),
            CancellationToken.None);
        await store.WriteAsync("graph", "pr-review", """{ "showCost": "footer" }""", "alice", null, now, CancellationToken.None);
        (await store.WriteAsync("graph", "pr-review", null, "alice", "back to the instance", now.AddHours(2), CancellationToken.None))!.Deleted.ShouldBeTrue();
        (await store.WriteAsync("graph", "missing", null, "alice", null, now, CancellationToken.None)).ShouldBeNull();

        db.ChangeTracker.Clear();
        (await store.ListAsync(CancellationToken.None)).Select(l => (l.Scope, l.Key, l.Revision, l.UpdatedBy)).ShouldBe([("team", "acme/payments", 2, "bob")]);
        var team = await store.RevisionsAsync("team", "acme/payments", CancellationToken.None);
        team.Select(r => (r.Revision, r.UpdatedBy, r.Reason, r.Deleted)).ShouldBe([(2, "bob", "stricter still", false), (1, "alice", "stricter round 1", false)]);
        JsonNode.Parse(team[1].PolicyJson)!["post"]![0]!["minConfidence"]!.GetValue<double>().ShouldBe(0.6);
        (await store.RevisionsAsync("graph", "pr-review", CancellationToken.None)).Select(r => (r.Revision, r.Deleted)).ShouldBe([(2, true), (1, false)]);

        // The stamp the resolver writes on a run (ReviewPolicyLayering.StampOf): hash, tree, value sources, layers and warnings.
        const string stampJson = """
            {"hash":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef","policy":{"post":[{"round":1,"minConfidence":0.7}]},
             "values":[{"path":"post[round=1].minConfidence","source":"team","detail":"team acme/payments r2"}],
             "layers":[{"layer":"team","key":"acme/payments","revision":2,"applied":true}],"warnings":[],"source":"instance + team acme/payments r2"}
            """;
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = "acme/payments", CreatedAt = now }, StartedAt = now, UpdatedAt = now,
            PolicyHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", EffectivePolicy = stampJson,
        };
        db.ReviewRuns.Add(run);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var stored = await db.ReviewRuns.AsNoTracking().SingleAsync(r => r.Id == run.Id);
        stored.PolicyHash.ShouldBe(run.PolicyHash);
        var stamp = JsonNode.Parse(stored.EffectivePolicy!)!.AsObject();
        stamp["policy"]!["post"]![0]!["minConfidence"]!.GetValue<double>().ShouldBe(0.7);
        stamp["values"]![0]!["source"]!.GetValue<string>().ShouldBe("team");
        stamp["layers"]![0]!["revision"]!.GetValue<int>().ShouldBe(2);
        (await db.Database.SqlQuery<string>($"""
            SELECT "EffectivePolicy" -> 'policy' -> 'post' -> 0 ->> 'minConfidence' AS "Value" FROM "ReviewRuns" WHERE "Id" = {run.Id}
            """).SingleAsync()).ShouldBe("0.7");
    }
}

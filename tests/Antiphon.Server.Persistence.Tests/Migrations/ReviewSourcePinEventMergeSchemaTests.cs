using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #68 (layer overrides): after the migration a source decision records the layer re-merge it took (<c>MergeMethod</c>, <c>MergeModel</c>,
/// <c>MergeConfidence</c>, <c>OldHash</c>, <c>NewHash</c>, <c>PullRequestUrl</c>, all nullable), a row without one reads nulls, and a row with
/// one round-trips through the context and the pin store.
/// </summary>
[Category("Integration")]
public sealed class ReviewSourcePinEventMergeSchemaTests
{
    [Test]
    public async Task Migrated_merge_columns_round_trip_through_app_db_context()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261207160000_AddReviewSourcePinEventMerges");
        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT column_name || ':' || data_type || ':' || is_nullable || ':' || coalesce(character_maximum_length::text, '') AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'ReviewSourcePinEvents'
              AND column_name IN ('MergeMethod', 'MergeModel', 'MergeConfidence', 'OldHash', 'NewHash', 'PullRequestUrl')
            ORDER BY column_name
            """).ToListAsync();
        columns.ShouldBe([
            "MergeConfidence:double precision:YES:",
            "MergeMethod:character varying:YES:32",
            "MergeModel:character varying:YES:200",
            "NewHash:character varying:YES:64",
            "OldHash:character varying:YES:64",
            "PullRequestUrl:character varying:YES:500",
        ]);

        var at = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        ReviewSourcePinEvent Row(string actor) => new()
        {
            Id = Guid.NewGuid(), SourceName = "layer-team-acme-payments-from-org", ConfigSha = new string('a', 40), FromSha = new string('a', 40),
            ToSha = new string('b', 40), Action = "Accepted", Actor = actor, At = at,
        };
        var plain = Row("octocat");
        var merge = Row("antiphon:agent-remerge");
        (merge.MergeMethod, merge.MergeModel, merge.MergeConfidence, merge.OldHash, merge.NewHash, merge.PullRequestUrl) =
            ("agent", "claude-top-tier", 0.93, new string('c', 64), new string('d', 64), "https://github.com/acme/payments-review/pull/12");
        var store = new ReviewSourcePinStore(db);
        await store.AddAsync(plain, CancellationToken.None);
        await store.AddAsync(merge, CancellationToken.None);
        db.ChangeTracker.Clear();

        var read = (await new ReviewSourcePinStore(db).HistoryAsync("layer-team-acme-payments-from-org", CancellationToken.None)).ToDictionary(e => e.Id);
        read[plain.Id].MergeMethod.ShouldBeNull();
        read[plain.Id].MergeConfidence.ShouldBeNull();
        var stored = read[merge.Id];
        (stored.MergeMethod, stored.MergeModel, stored.MergeConfidence, stored.OldHash, stored.NewHash, stored.PullRequestUrl)
            .ShouldBe(("agent", "claude-top-tier", 0.93, new string('c', 64), new string('d', 64), "https://github.com/acme/payments-review/pull/12"));
    }
}

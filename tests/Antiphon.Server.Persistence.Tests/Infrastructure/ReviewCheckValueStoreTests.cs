using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// GitHub #358: <see cref="ReviewCheckValueStore"/> against PostgreSQL. It reads each round's latest select output (the candidates), the
/// group step's groups (with check ids; the fan-out's own group records, which have none, are skipped), the reviewer calls keyed by group,
/// the verifier's drops by check, and the findings with their placement, state and whether the run ended (imported threads left out).
/// </summary>
[Category("Integration")]
public sealed class ReviewCheckValueStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task C358_reads_selections_groups_calls_drops_and_findings_per_round()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var run = Run(ReviewRunStatus.Merged);
        var other = Run(ReviewRunStatus.Running);
        db.ReviewRuns.AddRange(run, other);
        db.ReviewNodeExecutions.AddRange(
            // An earlier select of round 1 is superseded by the later one.
            Node(run.Id, 1, "select", 1, """{"sources":"x","problems":[],"candidates":[{"id":"OLD","title":"Old","selected":true}]}"""),
            Node(run.Id, 1, "select", 2, """{"sources":"x","problems":[],"candidates":[{"id":"SIMPLE","title":"Simple","selected":true},{"id":"AUTH","title":"Auth","selected":false,"shadow":true,"shadowSelected":true}]}"""),
            Node(run.Id, 1, "group", 3, """{"groups":[{"key":"simple","checkIds":["SIMPLE"],"bypass":false,"tier":"standard","tokens":10,"own":true},{"key":"shadow-auth","checkIds":["AUTH"],"bypass":false,"tier":"standard","tokens":10,"shadow":true},{"key":"simple-replica-1","checkIds":["SIMPLE"],"bypass":false,"tier":"standard","tokens":10,"own":true,"originalGroupKey":"simple"}]}"""),
            Node(run.Id, 1, "review", 4, """{"groups":[{"key":"simple","checks":1,"costUsd":0.5,"status":"Succeeded"}]}"""),
            Node(run.Id, 1, "reviewer", 5, null, ReviewNodeKind.Agent, item: "simple", cost: 0.40m),
            Node(run.Id, 1, "reviewer", 6, null, ReviewNodeKind.Agent, item: "shadow-auth", cost: 0.25m),
            Node(run.Id, 1, "reviewer", 7, null, ReviewNodeKind.Agent, item: "simple-replica-1", cost: 0.10m),
            Node(run.Id, 1, "verify", 8, """{"kept":[],"dropped":[{"group":"simple","check":"SIMPLE","file":"a.cs","anchor":"x","reason":"no"}],"verified":1}"""));
        db.ReviewFindings.AddRange(
            Finding(run.Id, "SIMPLE", "inline", ReviewFindingStatus.Fixed),
            Finding(run.Id, "SIMPLE", "below-bar", ReviewFindingStatus.Open),
            Finding(run.Id, "external:coderabbit", "summary", ReviewFindingStatus.Open, external: true),
            Finding(other.Id, "SIMPLE", "inline", ReviewFindingStatus.Open));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var data = await new ReviewCheckValueStore(db).LoadAsync([run.Id], CancellationToken.None);

        data.Selections.Select(s => $"{s.Iteration} {s.CheckId} selected={s.Selected} shadow={s.Shadow}/{s.ShadowSelected}").Order().ShouldBe(
            ["1 AUTH selected=False shadow=True/True", "1 SIMPLE selected=True shadow=False/False"], Case.Sensitive, "the round's latest select only");
        data.Groups.Select(g => $"{g.Key}>{g.SettingsKey} [{string.Join(",", g.CheckIds)}] own={g.Own} shadow={g.Shadow}").Order().ShouldBe(
            ["shadow-auth>shadow-auth [AUTH] own=False shadow=True", "simple-replica-1>simple [SIMPLE] own=True shadow=False",
             "simple>simple [SIMPLE] own=True shadow=False"], Case.Sensitive, "the fan-out's group records carry no check ids");
        data.Calls.Select(c => $"{c.GroupKey} {c.CostUsd:0.00}").Order().ShouldBe(["shadow-auth 0.25", "simple 0.40", "simple-replica-1 0.10"]);
        data.Drops.Select(d => d.CheckId).ShouldBe(["SIMPLE"]);
        data.Findings.Select(f => $"{f.CheckId} {f.Placement} {f.Status} ended={f.RunEnded}").Order().ShouldBe(
            ["SIMPLE below-bar Open ended=True", "SIMPLE inline Fixed ended=True"], Case.Sensitive,
            "an imported thread and another run's finding are left out");
        (await new ReviewCheckValueStore(db).LoadAsync([], CancellationToken.None)).Selections.ShouldBeEmpty();
    }

    private static ReviewRun Run(ReviewRunStatus status) => new()
    {
        Id = Guid.NewGuid(),
        Subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/widgets", ProviderRepositoryKey = "github|1", PrNumber = 12, Title = "Change",
            AuthorLogin = "dana", CreatedAt = Now,
        },
        Status = status,
        StartedAt = Now,
        UpdatedAt = Now,
    };

    private static ReviewNodeExecution Node(Guid runId, int iteration, string node, int sequence, string? output,
        ReviewNodeKind kind = ReviewNodeKind.Code, string? item = null, decimal cost = 0m) => new()
    {
        Id = Guid.NewGuid(), RunId = runId, NodeId = node, Iteration = iteration, Kind = kind, Status = ReviewNodeStatus.Succeeded,
        Sequence = sequence, OutputJson = output, ItemKey = item, CostUsd = cost,
    };

    private static ReviewFinding Finding(Guid runId, string check, string placement, ReviewFindingStatus status, bool external = false) => new()
    {
        Id = Guid.NewGuid(), RunId = runId, Key = Guid.NewGuid().ToString("N")[..8], CheckId = check, Placement = placement, Status = status,
        FilePath = "src/A.cs", Title = check, CreatedAt = Now, UpdatedAt = Now, Flags = external ? ["external"] : [],
    };
}

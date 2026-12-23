using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

[Category("Integration")]
public sealed class ReviewTriggerStoreTests
{
    [Test]
    public async Task Phase_three_migration_preserves_enrollment_and_round_trips_metadata_file_and_budget()
    {
        const string previous = "20261206005022_AddReviewTriggerOverrides";
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString).ShareMigrationModels());
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(previous);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO review_repository (repository_id, host, full_name, owner, enrolled, enrolled_by, pr_events_7d)
            VALUES ('repo', 'GitHub', 'acme/widget', 'acme', true, 'ada', 0)
            """);
        await migrator.MigrateAsync();
        var store = new ReviewTriggerStore(db, Options.Create(new ReviewKafkaEventSettings()));
        var repo = (await store.RepositoriesAsync(default)).ShouldHaveSingleItem();
        repo.EnrolledBy.ShouldBe("ada");
        await store.SetSelectorEnrollmentAsync(repo with { Enrolled = false, EnrolledBy = null }, default);
        await store.ObserveRepositoryAsync(repo with
        {
            Metadata = new(["review"], new Dictionary<string, string[]> { ["tier"] = ["gold"] }),
        }, default);
        var now = DateTimeOffset.UnixEpoch;
        await store.SaveRepoFileAsync(repo, new(now, "head", "blob", new() { Start = ReviewStartMode.Label }, null, [], "blob"), default);
        repo = (await store.RepositoriesAsync(default)).ShouldHaveSingleItem();
        repo.Enrolled.ShouldBeTrue();
        repo.Metadata!.Topics.ShouldBe(["review"]);
        repo.Metadata.CustomProperties!["tier"].ShouldBe(["gold"]);
        repo.RepoFile!.Triggers!.Start.ShouldBe(ReviewStartMode.Label);
        var budget = new ReviewTriggerBudget("Repo", repo.RepositoryId, 1, new(ReviewTriggerScope.Repo, repo.RepositoryId, "database"));
        var day = DateOnly.FromDateTime(now.UtcDateTime);
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            (await store.ReserveRunAsync([budget], day, default)).ShouldBeNull();
            await tx.CommitAsync();
        }
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            (await store.ReserveRunAsync([budget], day, default)).ShouldBe(budget);
            (await store.ReserveRunAsync([budget], day.AddDays(1), default)).ShouldBeNull();
            await tx.RollbackAsync();
        }
        (await store.RunsTodayAsync("Repo", repo.RepositoryId, day, default)).ShouldBe(1);
        (await store.RunsTodayAsync("Repo", repo.RepositoryId, day.AddDays(1), default)).ShouldBe(0);

        await migrator.MigrateAsync(previous);
        await migrator.MigrateAsync();
        repo = (await store.RepositoriesAsync(default)).ShouldHaveSingleItem();
        repo.EnrolledBy.ShouldBe("ada");
        repo.Metadata.ShouldBeNull();
        repo.RepoFile.ShouldBeNull();
        (await store.RunsTodayAsync("Repo", repo.RepositoryId, day, default)).ShouldBe(0);
    }

    [Test]
    public async Task C273_rounds_count_once_per_head_and_spend_sums_todays_cost_per_scope()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString).ShareMigrationModels());
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261214162535_AddSettingOverrides");
        await migrator.MigrateAsync();
        var store = new ReviewTriggerStore(db, Options.Create(new ReviewKafkaEventSettings()));
        var origin = new ReviewRuleOrigin(ReviewTriggerScope.Repo, "repo-key", "database");
        var repo = new ReviewTriggerBudget("Repo", "repo-key", null, origin) { RoundLimit = 3 };
        var team = new ReviewTriggerBudget("Team", "acme/payments", null, origin with { Scope = ReviewTriggerScope.Team, Key = "acme/payments" })
        {
            UsdLimit = 2m,
        };
        var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        var day = DateOnly.FromDateTime(now.UtcDateTime);
        var runId = Guid.NewGuid();

        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            (await store.ReserveRunAsync([repo], day, default)).ShouldBeNull();
            (await store.ReserveRoundAsync([repo], day, runId, "head-2", now, default)).ShouldBeNull();
            (await store.ReserveRoundAsync([repo], day, runId, "head-2", now, default)).ShouldBeNull();
            (await store.ReserveRoundAsync([repo], day, runId, "head-3", now, default)).ShouldBeNull();
            var reached = (await store.ReserveRoundAsync([repo], day, runId, "head-4", now, default)).ShouldNotBeNull();
            reached.ReachedBy.ShouldBe("rounds");
            await tx.CommitAsync();
        }
        (await store.RunsTodayAsync("Repo", "repo-key", day, default)).ShouldBe(1);
        (await store.RoundsTodayAsync("Repo", "repo-key", day, default)).ShouldBe(3);

        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "Acme/Payments-Api", ProviderRepositoryKey = "repo-key", PrNumber = 7,
            Title = "t", AuthorLogin = "octocat", OpenedByLogin = "octocat", BaseRef = "main", HeadRef = "feat",
            BaseSha = new string('a', 40), HeadSha = new string('b', 40), CreatedAt = now.UtcDateTime,
        };
        var run = new ReviewRun
        {
            Id = runId, SubjectId = subject.Id, Subject = subject, Status = ReviewRunStatus.Running, Stage = ReviewStage.Review,
            StartedAt = now.UtcDateTime, UpdatedAt = now.UtcDateTime,
        };
        db.ReviewSubjects.Add(subject);
        db.ReviewRuns.Add(run);
        db.ReviewNodeExecutions.AddRange(
            Node(runId, "reviewer-a", 1.25m, now.UtcDateTime, now.UtcDateTime),
            Node(runId, "reviewer-b", 0.5m, now.UtcDateTime, null),
            Node(runId, "yesterday", 9m, now.UtcDateTime.AddDays(-1), now.UtcDateTime.AddDays(-1)));
        await db.SaveChangesAsync();

        (await store.SpentTodayAsync("Repo", "repo-key", day, default)).ShouldBe(1.75m);
        (await store.SpentTodayAsync("Org", "acme", day, default)).ShouldBe(1.75m);
        (await store.SpentTodayAsync("Team", "acme/payments", day, default)).ShouldBe(0m);
        await store.LinkRunBudgetsAsync(runId, [repo, team], now, default);
        await store.LinkRunBudgetsAsync(runId, [team], now, default);
        (await store.SpentTodayAsync("Team", "acme/payments", day, default)).ShouldBe(1.75m);
        (await store.SpentTodayAsync("Repo", "repo-key", day.AddDays(-1), default)).ShouldBe(9m);
        (await store.BudgetReachedAsync(team, day, run: true, default)).ShouldBeNull();

        db.ReviewNodeExecutions.Add(Node(runId, "reviewer-c", 0.25m, now.UtcDateTime, now.UtcDateTime));
        await db.SaveChangesAsync();
        var spent = (await store.BudgetReachedAsync(team, day, run: true, default)).ShouldNotBeNull();
        spent.ReachedBy.ShouldBe("spend");
        spent.Spent.ShouldBe(2m);
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            (await store.ReserveRunAsync([team], day, default)).ShouldNotBeNull().ReachedBy.ShouldBe("spend");
            await tx.RollbackAsync();
        }

        (await store.PruneAsync(now.AddDays(1), default)).ShouldBe(0);
        (await store.SpentTodayAsync("Team", "acme/payments", day, default)).ShouldBe(0m);
        (await store.RoundsTodayAsync("Repo", "repo-key", day, default)).ShouldBe(0);
        await migrator.MigrateAsync("20261214162535_AddSettingOverrides");
        await migrator.MigrateAsync();
    }

    private static int _sequence;

    private static ReviewNodeExecution Node(Guid runId, string node, decimal cost, DateTime started, DateTime? completed) => new()
    {
        Id = Guid.NewGuid(), RunId = runId, NodeId = node, Iteration = 1, Sequence = Interlocked.Increment(ref _sequence),
        Kind = ReviewNodeKind.Code, Status = completed is null ? ReviewNodeStatus.Running : ReviewNodeStatus.Succeeded,
        CostUsd = cost, StartedAt = started, CompletedAt = completed,
    };

    [Test]
    public async Task Migration_enrollment_rule_history_and_deduplicated_decisions_round_trip()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString).ShareMigrationModels());
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261205210601_AddReviewTriggerCoverageNotes");
        await migrator.MigrateAsync();
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain(id => id.EndsWith("_AddReviewTriggerPolicy"));

        var store = new ReviewTriggerStore(db, Options.Create(new ReviewKafkaEventSettings { Enabled = true }));
        var now = new DateTimeOffset(2026, 12, 5, 13, 0, 0, TimeSpan.Zero);
        const string repoId = "https://github.example/api/v3/|404";
        var repo = new ReviewTriggerRepository(ReviewHost.GitHub, repoId, "acme/docs", "acme", true, "ada", now);
        await store.SetEnrollmentAsync(repo, default);
        (await store.RepositoriesAsync(default)).ShouldHaveSingleItem().ShouldBe(repo);
        await store.SetEnrollmentAsync(repo with { FullName = "acme/renamed", Enrolled = false }, default);
        (await store.RepositoriesAsync(default)).ShouldHaveSingleItem().FullName.ShouldBe("acme/renamed");

        var rule = await store.WriteRuleAsync(ReviewTriggerScope.Repo, repoId, new() { Start = ReviewStartMode.Label }, "ada", now, default);
        var settings = new ReviewTriggerRuleSettings { Start = ReviewStartMode.Off };
        var changed = await store.WriteRuleAsync(ReviewTriggerScope.Repo, repoId, settings, "bob", now, default);
        changed!.Id.ShouldBe(rule!.Id);
        (await store.RulesAsync(default)).ShouldHaveSingleItem().Settings.ShouldBe(settings);
        await store.WriteRuleAsync(ReviewTriggerScope.Repo, repoId, null, "ada", now, default);
        (await store.RulesAsync(default)).ShouldBeEmpty();
        var revisions = await store.RevisionsAsync(ReviewTriggerScope.Repo, repoId, default);
        revisions.Select(r => r.Origin.Revision).ShouldBe([3, 2, 1]);
        revisions[0].Deleted.ShouldBeTrue();
        revisions[1].UpdatedBy.ShouldBe("bob");
        revisions[2].Settings.Start.ShouldBe(ReviewStartMode.Label);

        db.ReviewRuns.AddRange(
            Run(1, ReviewRunStatus.Queued, now),
            Run(2, ReviewRunStatus.Closed, now, "review-run-finish"),
            Run(3, ReviewRunStatus.Closed, now.AddDays(-31), "intake"),
            Run(4, ReviewRunStatus.Closed, now, "review-run-close"),
            Run(5, ReviewRunStatus.Merged, now, "review-run-finish"));
        await db.SaveChangesAsync();
        var tracked = await store.TrackedAsync(now.AddDays(-30), default);
        tracked.OrderBy(r => r.Pr).Select(r => (r.RepositoryId, r.Pr, r.State)).ShouldBe([
            (repoId, 1, ReviewTrackedState.Open),
            (repoId, 2, ReviewTrackedState.ClosedWithPr),
        ]);

        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain(id => id.EndsWith("_AddReviewBehindAndSeenRepositories"));
        var behind = await db.ReviewRuns.SingleAsync(r => r.GitHubPrNumber == 1);
        behind.BehindHeadSha.ShouldBeNull();
        behind.BehindSince.ShouldBeNull();
        behind.BehindHeadSha = "new-head";
        behind.BehindSince = now.UtcDateTime;
        await db.SaveChangesAsync();
        await db.Entry(behind).ReloadAsync();
        (behind.BehindHeadSha, behind.BehindSince).ShouldBe(((string?)"new-head", (DateTime?)now.UtcDateTime));

        var seenId = "https://github.example/api/v3/|405";
        await store.FlushSeenAsync([new(seenId, "acme/seen", "acme", now, now, 3)], now.AddDays(-7), default);
        var seen = (await store.RepositoriesAsync(default)).Single(row => row.RepositoryId == seenId);
        (seen.Enrolled, seen.LastEventAt, seen.PrEvents7d).ShouldBe((false, (DateTimeOffset?)now, 3));
        await store.FlushSeenAsync([], now.AddDays(1), default);
        (await store.RepositoriesAsync(default)).Single(row => row.RepositoryId == seenId).PrEvents7d.ShouldBe(0);

        ReviewRun Run(int pr, ReviewRunStatus status, DateTimeOffset when, string? node = null)
        {
            var run = new ReviewRun
            {
                Id = Guid.NewGuid(), GitHubRepositoryKey = repoId, GitHubPrNumber = pr, Status = status,
                StartedAt = when.UtcDateTime, UpdatedAt = when.UtcDateTime,
                Subject = new ReviewSubject
                {
                    Id = Guid.NewGuid(), Host = repo.Host, Repo = repo.FullName, ProviderRepositoryKey = repoId,
                    PrNumber = pr, CreatedAt = when.UtcDateTime,
                },
            };
            if (node is not null)
            {
                run.Nodes.Add(new ReviewNodeExecution
                {
                    Id = Guid.NewGuid(), NodeId = node, Outcome = "closed", Status = ReviewNodeStatus.Succeeded,
                });
            }
            return run;
        }

        var outcome = new ReviewTriggerOutcome(ReviewTriggerResult.Ignore, "Not reviewed: start is off", changed.Origin,
            settings, new Dictionary<string, ReviewRuleOrigin> { ["start"] = changed.Origin }, [changed]);
        var decision = new ReviewTriggerDecision(Guid.NewGuid(), now, repo.Host, repoId, repo.FullName, 14, "sha",
            ReviewTriggerEvent.Opened, outcome);
        await store.RecordAsync(decision, default);
        await store.RecordAsync(decision with { Id = Guid.NewGuid() }, default);
        var events = await db.ReviewOutboxEvents.Where(e => e.Type == "review.trigger.decided").ToListAsync();
        events.ShouldHaveSingleItem().Data.ShouldContain("Not reviewed: start is off");
        (await store.PruneAsync(now.AddDays(-30), default)).ShouldBe(0);
        (await store.PruneAsync(now.AddDays(1), default)).ShouldBe(1);
        (await store.PruneAsync(now.AddDays(1), default)).ShouldBe(0);

        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain(id => id.EndsWith("_AddReviewTriggerOverrides"));
        await store.SetLayerTeamAsync(repo, "acme/payments", "ada", default);
        var layer = (await store.RepositoriesAsync(default)).Single(item => item.RepositoryId == repoId);
        (layer.LayerTeam, layer.LayerTeamSource).ShouldBe(("acme/payments", "explicit"));
        layer.Enrolled.ShouldBeFalse();

        var team = await store.WriteRuleAsync(ReviewTriggerScope.Team, "acme/payments",
            new() { AllowSkipLabel = false, LockedFields = ["allowSkipLabel"] }, "ada", now, default);
        var item = new ReviewTriggerOverride(Guid.NewGuid(), repoId, repo.FullName, 1, null, team!.Origin,
            ["allowSkipLabel"], "reviewed in pairing", "bob", now);
        (await store.ChangePrOverrideAsync(repoId, 1, item.Fields[0], item, "bob", now, default)).ShouldBeEmpty();
        var active = (await store.ActiveOverridesAsync(repoId, 1, default)).ShouldHaveSingleItem();
        active.Id.ShouldBe(item.Id);
        active.Fields.ShouldBe(item.Fields);
        active.Rule.ShouldBe(team.Origin);
        await store.RecordAsync(decision with { Id = Guid.NewGuid(), Pr = 1, Event = ReviewTriggerEvent.Skip,
            Outcome = outcome with { Overrides = [active] } }, default);
        await db.Entry(behind).ReloadAsync();
        behind.TriggerPolicyReason.ShouldBe("Review skipped by bob: reviewed in pairing");

        var removed = (await store.ChangePrOverrideAsync(repoId, 1, item.Fields[0], null, "ada", now.AddMinutes(1), default))
            .ShouldHaveSingleItem();
        (await store.ActiveOverridesAsync(repoId, 1, default)).ShouldBeEmpty();
        var audit = (await store.OverridesAsync(ReviewTriggerScope.Team, "acme/payments", default)).ShouldHaveSingleItem();
        (audit.Id, audit.RemovedAt, audit.RemovedBy).ShouldBe((item.Id, (DateTimeOffset?)now.AddMinutes(1), "ada"));
        await store.RecordAsync(decision with { Id = Guid.NewGuid(), Pr = 1, Event = ReviewTriggerEvent.Unskip,
            Outcome = outcome with { Overrides = [removed] } }, default);
        var decisions = await store.DecisionsAsync(ReviewRunScope.Instance, repoId, 1, null, 10, default);
        decisions.Count.ShouldBe(2);
        decisions.ShouldContain(value => value.Overrides!.Single().RemovedBy == "ada");
        await db.Entry(behind).ReloadAsync();
        behind.TriggerPolicyReason.ShouldBeNull();
    }
}

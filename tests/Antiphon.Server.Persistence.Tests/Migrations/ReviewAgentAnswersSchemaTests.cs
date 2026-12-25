using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #330: after AddReviewAgentAnswers a reviewer answer is saved under its handle, replaced when saved again, read back, pruned
/// after a week (when another answer is saved) and deleted with its run.
/// </summary>
[Category("Integration")]
public sealed class ReviewAgentAnswersSchemaTests
{
    [Test]
    public async Task C330_a_saved_answer_round_trips_is_replaced_pruned_after_a_week_and_goes_with_its_run()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(isolated.ConnectionString);
        await using var db = new AppDbContext(options);
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain(m => m.EndsWith("_AddReviewAgentAnswers", StringComparison.Ordinal));

        var now = new DateTime(2026, 12, 16, 18, 33, 25, DateTimeKind.Utc);
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Status = ReviewRunStatus.Running, Stage = ReviewStage.Review, WorkflowName = "pr-review", WorkflowHash = "h",
            StartedAt = now, UpdatedAt = now,
            Subject = new ReviewSubject
            {
                Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 7, Title = "t", AuthorLogin = "dana",
                OpenedByLogin = "dana", BaseRef = "main", HeadRef = "fix", BaseSha = new string('a', 40), HeadSha = new string('b', 40), CreatedAt = now,
            },
        };
        db.ReviewRuns.Add(run);
        await db.SaveChangesAsync();

        var services = new ServiceCollection();
        services.AddScoped(_ => new AppDbContext(options));
        await using var provider = services.BuildServiceProvider();
        var store = new ReviewAgentAnswerStore(provider.GetRequiredService<IServiceScopeFactory>(), new At(now));
        ReviewAgentAnswer Answer(string handle, string text, DateTime at) => new()
        {
            Handle = handle, RunId = run.Id, NodeExecutionId = Guid.NewGuid(), GroupKey = "data-loss", Text = text,
            UsageJson = """{"inputTokens":1816382,"costUsd":3.87}""", CapJson = null, CreatedAt = at,
        };

        await store.SaveAsync(Answer("cli:old", "stale", now.AddDays(-8)), default);
        (await store.FindAsync("cli:old", default)).ShouldBeNull("an answer older than a week goes when one is saved");
        await store.SaveAsync(Answer("cli:a", "first", now), default);
        var capped = Answer("cli:a", "second", now);
        capped.CapJson = """{"limit":"MaxTurns"}""";
        await store.SaveAsync(capped, default);
        var saved = (await store.FindAsync("cli:a", default)).ShouldNotBeNull();
        (saved.RunId, saved.GroupKey, saved.Text, saved.UsageJson, saved.CapJson, saved.CreatedAt)
            .ShouldBe((run.Id, "data-loss", "second", """{"inputTokens":1816382,"costUsd":3.87}""", """{"limit":"MaxTurns"}""", now));
        (await store.FindAsync("cli:unknown", default)).ShouldBeNull();

        db.ChangeTracker.Clear();
        db.ReviewRuns.Remove(await db.ReviewRuns.SingleAsync(r => r.Id == run.Id));
        await db.SaveChangesAsync();
        (await store.FindAsync("cli:a", default)).ShouldBeNull("the answer goes with its run");
    }

    private sealed class At(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now);
    }
}

using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// CARD-2474 (GitHub #269): when the save does not track the run's rounds, the finding events look the round's head commit up in
/// the store: raised and posted give the head of the round that raised the finding, status_changed the head of the run's round.
/// </summary>
[Category("Integration")]
public sealed class ReviewFindingEventHeadTests
{
    [Test]
    public async Task C2474_Finding_events_look_up_the_rounds_head_in_the_store()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString))
            .AddInterceptors(new ReviewOutboxCapture()).Options;
        var run = new ReviewRun { Id = Guid.NewGuid(), Round = 2, Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = "test/heads" } };
        var findingId = Guid.NewGuid();
        await using (var seed = new AppDbContext(options))
        {
            seed.ReviewRuns.Add(run);
            seed.ReviewIterations.AddRange(
                new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, Round = 1, HeadSha = "aaa1", Trigger = "opened" },
                new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 2, Round = 2, HeadSha = "bbb2", Trigger = "push" },
                new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 3, Round = 2, Trigger = "push" });
            await seed.SaveChangesAsync();
        }

        await using (var db = new AppDbContext(options))
        {
            db.ReviewFindings.Add(new ReviewFinding
            {
                Id = findingId, RunId = run.Id, Key = "F5", Title = "Null check missing", FilePath = "src/Foo.cs",
                LineStart = 42, LineEnd = 44, RoundRaised = 1, Posted = true, Status = ReviewFindingStatus.Open,
            });
            await db.SaveChangesAsync();
        }

        await using (var db = new AppDbContext(options))
        {
            var finding = await db.ReviewFindings.SingleAsync(f => f.Id == findingId);
            finding.Status = ReviewFindingStatus.Fixed;
            await db.SaveChangesAsync();
        }

        await using var reader = new AppDbContext(options);
        var events = await reader.ReviewOutboxEvents.AsNoTracking()
            .Where(row => row.RunId == run.Id && row.Type.StartsWith("review.finding."))
            .OrderBy(row => row.Sequence).ToListAsync();
        events.Select(row => row.Type).ShouldBe(["review.finding.raised", "review.finding.posted", "review.finding.status_changed"]);
        var heads = events.Select(row => JsonDocument.Parse(row.Data).RootElement.GetProperty("headSha").GetString()).ToList();
        heads.ShouldBe(["aaa1", "aaa1", "bbb2"]);
        foreach (var row in events)
        {
            var data = JsonDocument.Parse(row.Data).RootElement;
            data.GetProperty("title").GetString().ShouldBe("Null check missing");
            data.GetProperty("filePath").GetString().ShouldBe("src/Foo.cs");
            data.GetProperty("lineStart").GetInt32().ShouldBe(42);
            data.GetProperty("lineEnd").GetInt32().ShouldBe(44);
        }
    }
}

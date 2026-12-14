using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2474 (GitHub #269): the finding events (raised, posted, status_changed) carry the finding's title, file path and line range,
/// and the head commit of the round that raised it (status_changed: of the round that changed it), from the rounds tracked in the save.
/// </summary>
[Category("Unit")]
public sealed class ReviewFindingEventFieldsTests
{
    [Test]
    public void C2474_Raised_and_posted_carry_title_location_and_the_raising_rounds_head()
    {
        using var db = CreateContext();
        var run = new ReviewRun { Id = Guid.NewGuid(), Round = 2, Status = ReviewRunStatus.Running };
        db.Attach(run);
        db.Attach(new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, Round = 1, HeadSha = "aaa1" });
        db.Attach(new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 2, Round = 2, HeadSha = "bbb2" });
        db.Add(new ReviewFinding
        {
            Id = Guid.NewGuid(), RunId = run.Id, Key = "F5", CheckId = "ticket.001", Severity = ReviewSeverity.Major,
            Title = "Null check missing", FilePath = "src/Foo.cs", LineStart = 42, LineEnd = 44, RoundRaised = 1, Posted = true,
            Body = "secret body",
        });

        new ReviewOutboxCapture().Capture(db);

        var events = db.ReviewOutboxEvents.Local.ToDictionary(row => row.Type);
        foreach (var type in new[] { "review.finding.raised", "review.finding.posted" })
        {
            using var payload = JsonDocument.Parse(events[type].Data);
            var data = payload.RootElement;
            data.GetProperty("title").GetString().ShouldBe("Null check missing");
            data.GetProperty("filePath").GetString().ShouldBe("src/Foo.cs");
            data.GetProperty("lineStart").GetInt32().ShouldBe(42);
            data.GetProperty("lineEnd").GetInt32().ShouldBe(44);
            data.GetProperty("headSha").GetString().ShouldBe("aaa1");
            data.GetProperty("body").ValueKind.ShouldBe(JsonValueKind.Null);
        }
    }

    [Test]
    public void C2474_Status_changed_carries_the_head_of_the_runs_current_round()
    {
        using var db = CreateContext();
        var run = new ReviewRun { Id = Guid.NewGuid(), Round = 3, Status = ReviewRunStatus.Running };
        var finding = new ReviewFinding
        {
            Id = Guid.NewGuid(), RunId = run.Id, Key = "F1", Title = "Leak", FilePath = "a.cs", LineStart = 7,
            RoundRaised = 1, Status = ReviewFindingStatus.Open,
        };
        db.Attach(run);
        db.Attach(new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, Round = 1, HeadSha = "aaa1" });
        db.Attach(new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 4, Round = 3, HeadSha = "ccc3" });
        db.Attach(new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 5, Round = 3 });
        db.Attach(finding);
        finding.Status = ReviewFindingStatus.Fixed;

        new ReviewOutboxCapture().Capture(db);

        var row = db.ReviewOutboxEvents.Local.ShouldHaveSingleItem();
        row.Type.ShouldBe("review.finding.status_changed");
        using var payload = JsonDocument.Parse(row.Data);
        payload.RootElement.GetProperty("status").GetString().ShouldBe("Fixed");
        payload.RootElement.GetProperty("title").GetString().ShouldBe("Leak");
        payload.RootElement.GetProperty("filePath").GetString().ShouldBe("a.cs");
        payload.RootElement.GetProperty("lineStart").GetInt32().ShouldBe(7);
        payload.RootElement.GetProperty("lineEnd").ValueKind.ShouldBe(JsonValueKind.Null);
        payload.RootElement.GetProperty("headSha").GetString().ShouldBe("ccc3");
    }

    [Test]
    public void C2474_An_unknown_head_and_a_whole_file_finding_give_nulls_and_a_long_title_is_capped()
    {
        using var db = CreateContext();
        db.Add(new ReviewFinding { Id = Guid.NewGuid(), RunId = Guid.NewGuid(), Key = "F2", Title = new string('t', 5000) });

        new ReviewOutboxCapture().Capture(db);

        using var payload = JsonDocument.Parse(db.ReviewOutboxEvents.Local.ShouldHaveSingleItem().Data);
        payload.RootElement.GetProperty("title").GetString()!.Length.ShouldBe(4096);
        payload.RootElement.GetProperty("filePath").ValueKind.ShouldBe(JsonValueKind.Null);
        payload.RootElement.GetProperty("lineStart").ValueKind.ShouldBe(JsonValueKind.Null);
        payload.RootElement.GetProperty("headSha").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    private static AppDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql().Options);
}

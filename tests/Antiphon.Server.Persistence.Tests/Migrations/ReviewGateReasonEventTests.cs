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
/// GitHub #227: <c>review.gate.opened</c> and the later gate events carry the gate's structured reasons (kind, text, and a check
/// reason's id, title and severity) as stored on the gate, so a chat consumer can print the title; a gate stored before #227 gives its
/// text reasons.
/// </summary>
[Category("Integration")]
public sealed class ReviewGateReasonEventTests
{
    [Test]
    public async Task C227_Gate_events_carry_the_structured_reasons_with_check_id_title_and_severity()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString))
            .AddInterceptors(new ReviewOutboxCapture()).Options;
        await using var db = new AppDbContext(options);
        var run = new ReviewRun { Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = "test/gate-reasons" } };
        var gate = new ReviewGate
        {
            Id = Guid.NewGuid(), RunId = run.Id, Kind = ReviewGateKind.ApprovalGate, NodeId = "human-approve", Iteration = 3,
            Status = ReviewQueueItemStatus.Unassigned, OpenedAt = DateTime.UtcNow,
            Reasons = ["check SOME_CHECK requires a human"],
            ReasonDetailsJson = """[{"kind":"check-requires-human","text":"check SOME_CHECK requires a human","checkId":"SOME_CHECK","title":"The change rewires resources and needs a person","severity":"Major"}]""",
        };
        var legacy = new ReviewGate
        {
            Id = Guid.NewGuid(), RunId = run.Id, Kind = ReviewGateKind.MergeGate, NodeId = "merge", Iteration = 3,
            Status = ReviewQueueItemStatus.Unassigned, OpenedAt = DateTime.UtcNow, Reasons = ["approved: a person confirms the merge"],
        };
        db.ReviewRuns.Add(run);
        db.ReviewGates.AddRange(gate, legacy);
        await db.SaveChangesAsync();
        gate.AssigneeLogin = "lee";
        await db.SaveChangesAsync();

        var events = await db.ReviewOutboxEvents.AsNoTracking().Where(row => row.RunId == run.Id && row.Type.StartsWith("review.gate."))
            .OrderBy(row => row.Sequence).ToListAsync();
        var mine = events.Where(e => JsonDocument.Parse(e.Data).RootElement.GetProperty("id").GetGuid() == gate.Id).ToList();
        mine.Select(e => e.Type).ShouldBe(["review.gate.opened", "review.gate.assigned"]);
        foreach (var row in mine)
        {
            var reason = JsonDocument.Parse(row.Data).RootElement.GetProperty("reasons").EnumerateArray().ShouldHaveSingleItem();
            reason.GetProperty("kind").GetString().ShouldBe("check-requires-human");
            reason.GetProperty("checkId").GetString().ShouldBe("SOME_CHECK");
            reason.GetProperty("title").GetString().ShouldBe("The change rewires resources and needs a person");
            reason.GetProperty("severity").GetString().ShouldBe("Major");
        }

        var old = events.Single(e => JsonDocument.Parse(e.Data).RootElement.GetProperty("id").GetGuid() == legacy.Id);
        var text = JsonDocument.Parse(old.Data).RootElement.GetProperty("reasons").EnumerateArray().ShouldHaveSingleItem();
        text.GetProperty("kind").GetString().ShouldBe("text");
        text.GetProperty("text").GetString().ShouldBe("approved: a person confirms the merge");
    }
}

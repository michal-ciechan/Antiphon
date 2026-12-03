using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0272 S1: the Merge cost is attached in the caller’s persistence scope.
/// </summary>
[Category("Integration")]
public class StageOutcomeSummaryTests
{
    [Test]
    public async Task attach_merge_resolution_fills_the_rebase_finding()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var parentId = Guid.NewGuid();
        db.StageOutcomes.Add(Row(parentId, OrchestrationStage.Rebase, StageOutcomeKind.Found, DateTime.UtcNow.AddMinutes(-10)));
        await db.SaveChangesAsync();

        var merge = new AgentTask
        {
            Id = Guid.NewGuid(),
            RootTaskId = parentId,
            ParentTaskId = parentId,
            Title = "Resolve merge conflict",
            Goal = "Rebase.",
            Role = AgentTaskRole.Merge,
            WorkingDirectory = Path.GetTempPath(),
            CostUsd = 2.51m,
            CreatedAt = DateTime.UtcNow,
        };
        await new StageOutcomeService(new StageOutcomeStore(db), new EfUnitOfWork(db), new EfRowLocks(db)).AttachMergeResolutionAsync(merge, CancellationToken.None);
        await db.SaveChangesAsync();

        var finding = await db.StageOutcomes.SingleAsync(o => o.SubjectTaskId == parentId);
        finding.ResolutionTaskId.ShouldBe(merge.Id);
        finding.ResolutionCostUsd.ShouldBe(2.51m);
    }

    private static StageOutcome Row(
        Guid subject,
        OrchestrationStage stage,
        StageOutcomeKind outcome,
        DateTime at,
        StageOutcomeSource source = StageOutcomeSource.Server,
        decimal? cost = null,
        Guid? supersedes = null) => new()
    {
        Id = Guid.NewGuid(),
        Stage = stage,
        Outcome = outcome,
        Source = source,
        SubjectTaskId = subject,
        CostUsd = cost,
        DurationSeconds = 6,
        Detail = "",
        SupersedesId = supersedes,
        RecordedAt = DateTime.SpecifyKind(at, DateTimeKind.Utc),
    };

    private static AppDbContext CreateContext(IsolatedTestSchema schema) =>
        new(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
}

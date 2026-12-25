using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9CardThreadStoreTests
{
    [Test]
    public async Task Candidate_query_uses_case_insensitive_title_and_goal_matches_and_projects_checks()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var reader = new AppDbContext(options);
        var byTitle = MakeTask("card-0047 work", "work");
        var byGoal = MakeTask("work", "finish cArD-47");
        var longer = MakeTask("work", "see #471");
        var unrelated = MakeTask("work", "unrelated");
        writer.AddRange(byTitle, byGoal, longer, unrelated);
        var checkedAt = DateTime.UnixEpoch.AddDays(1);
        writer.AgentTaskEvents.Add(new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = byGoal.Id, Type = AgentTaskEventType.Check,
            Detail = "check result", At = checkedAt,
        });
        await writer.SaveChangesAsync();

        var store = new CardThreadStore(reader);
        var rows = await store.FindCandidatesAsync("%CARD-0047%", "%CARD-47%", "%#47%", default);
        rows.Select(row => row.Id).ShouldBe(new[] { byTitle.Id, byGoal.Id, longer.Id }, ignoreOrder: true);
        (await store.LoadFamilyAsync([byGoal.RootTaskId], default)).ShouldHaveSingleItem().Id.ShouldBe(byGoal.Id);
        var check = (await store.LoadChecksAsync([byTitle.Id, byGoal.Id], default)).ShouldHaveSingleItem();
        check.AgentTaskId.ShouldBe(byGoal.Id);
        check.Detail.ShouldBe("check result");
        check.At.ShouldBe(checkedAt);

        static AgentTask MakeTask(string title, string goal)
        {
            var id = Guid.NewGuid();
            return new AgentTask { Id = id, RootTaskId = id, Title = title, Goal = goal, CreatedAt = DateTime.UtcNow };
        }
    }
}

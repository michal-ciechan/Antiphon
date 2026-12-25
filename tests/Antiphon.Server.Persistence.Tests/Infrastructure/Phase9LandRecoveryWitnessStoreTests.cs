using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9LandRecoveryWitnessStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Other_requests_of_the_task_with_the_same_expected_sha_are_listed_untracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = Phase9Rows.Task(At);
        var other = Phase9Rows.Task(At);
        const string expected = "1111111111111111111111111111111111111111";
        AgentTaskLandRequest Request(Guid taskId, string? sha) => new()
        {
            Id = Guid.NewGuid(), TaskId = taskId, State = LandRequestState.Completed, ExpectedSourceSha = sha, IsPending = false,
            RequestedAt = At, LastEvaluatedAt = At, LastProgressAt = At,
        };
        var current = Request(task.Id, expected);
        var sibling = Request(task.Id, expected);
        var twin = Request(task.Id, expected);
        db.AddRange(task, other, current, sibling, twin, Request(task.Id, new string('9', 40)), Request(task.Id, null),
            Request(other.Id, expected));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var rows = await new LandRecoveryWitnessStore(db).ListOtherRequestsAsync(task.Id, current.Id, expected, default);

        rows.Select(r => r.Id).Order().ShouldBe(new[] { sibling.Id, twin.Id }.Order());
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}

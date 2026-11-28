using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Migrations.Tests;

[Category("Integration")]
[MigrationTarget(Target, needsPredecessor: true)]
public sealed class CallerReportSettlementReceiptMigrationTests
{
    private const string Target = "20261125151517_AddCallerReportSettlementReceipt";

    [Test]
    public async Task Authenticated_read_before_the_upgrade_still_closes_its_settlement()
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, default);

        // The previous version recorded an authenticated parent read as a timestamp and the
        // digest of the report it returned. No queue row survives: retention pruned it.
        var parent = Guid.NewGuid();
        var settled = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
        const string report = "Reviewed the owner.  \r\nNo blockers remain.\t\r\n\r\n";
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        async Task<Guid> SeedAsync(DateTime? polledAt, string? polledHash)
        {
            var id = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "AgentTasks" ("Id", "RootTaskId", "Depth", "Title", "Goal", "Kind", "Role", "ModelLevel",
                    "Attempt", "MaxAttempts", "Workspace", "WorkingDirectory", "Ephemeral", "Status", "ReplyTo",
                    "ConcurrencyToken", "CreatedAt", "TokensIn", "TokensOut", "CostUsd",
                    "ParentSessionId", "Result", "CompletedAt", "LastPolledResultAt", "LastPolledResultHash")
                VALUES ({id}, {id}, {0}, {"read before upgrade"}, {"review"}, {(int)AgentTaskKind.Worker},
                    {(int)AgentTaskRole.Review}, {0}, {1}, {2}, {1}, {"/tmp/caller-receipt-upgrade"}, {false},
                    {(int)AgentTaskStatus.Succeeded}, {(int)AgentTaskReplyTo.Session}, {Guid.NewGuid()},
                    {settled.AddHours(-1)}, {0L}, {0L}, {0m}, {parent}, {report}, {settled}, {polledAt}, {polledHash})
                """);
            return id;
        }
        var read = await SeedAsync(settled.AddMinutes(5), DelegationNoteDigest.Compute(report));
        var earlier = await SeedAsync(settled.AddMinutes(-5), DelegationNoteDigest.Compute(report));
        var other = await SeedAsync(settled.AddMinutes(5), DelegationNoteDigest.Compute("A different report."));
        var unread = await SeedAsync(null, null);

        await db.Database.MigrateAsync(Target);
        await using var after = MigrationDatabase.Open(schema.ConnectionString);
        Task<List<Guid>> OwedAsync() =>
            CallerWakeService.OwedReports(after, settled.AddDays(1), parent).Select(t => t.Id).ToListAsync();
        (await OwedAsync()).ShouldBe([earlier, other, unread], ignoreOrder: true,
            "only a read of this settlement's report, made after it settled, closes it across the upgrade");
        var receipt = await after.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == read);
        receipt.ReceivedReportCompletedAt.ShouldBe(settled);
        receipt.ReceivedReportSessionId.ShouldBe(parent);
        receipt.ReceivedReportPromptSequence.ShouldBeNull("a parent read has no submitted prompt");

        // A later settlement with identical text needs its own read.
        await after.AgentTasks.Where(t => t.Id == read).ExecuteUpdateAsync(setters => setters
            .SetProperty(t => t.CompletedAt, settled.AddHours(1)));
        (await OwedAsync()).ShouldContain(read, "the pre-upgrade read belongs to the earlier settlement");
    }

}

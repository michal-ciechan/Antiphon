using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public class WorktreeRetirementCrashWorkerModelTests
{
    [Test]
    public async Task CompiledModelMatchesAfterAnUnmappedQuery()
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        var rows = await db.Database.SqlQueryRaw<UnmappedRow>("SELECT 1 AS \"Value\"").ToListAsync();
        rows.Single().Value.ShouldBe(1);

        (await WorktreeRetirementCrashWorker.VerifyCompiledModelAsync()).ShouldBeTrue();
    }

    private sealed class UnmappedRow
    {
        public int Value { get; set; }
    }
}

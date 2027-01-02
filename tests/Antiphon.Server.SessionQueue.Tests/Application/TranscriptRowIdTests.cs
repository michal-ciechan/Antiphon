using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public class TranscriptRowIdTests
{
    /// <summary>
    /// CARD-2941: the primary key is the largest index that only an insert touches. With random ids nearly every line read another
    /// of its pages from disk. mutation: Guid.NewGuid() for the row. red: version 4.
    /// </summary>
    [Test]
    public async Task Transcript_rows_have_ids_in_the_order_of_time()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await BridgeQueueHarness.CreateAsync(new() { ConnectionString = schema.ConnectionString });
        foreach (var n in new[] { 1, 2, 3 })
        {
            await h.Runtime.PersistTranscriptAsync(h.SessionId, [new SessionRunnerTranscriptEvent(h.SessionId, n,
                TranscriptKinds.AssistantText, $"line-{n}", null, DateTimeOffset.UtcNow, "assistant", $"text {n}", null, null, null, null, null)]);
            await Task.Delay(3); // the ids count in milliseconds
        }

        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var rows = await db.TranscriptEntries.Where(t => t.AgentSessionId == h.SessionId).OrderBy(t => t.Id)
            .Select(t => new { t.Id, t.Text }).ToListAsync();
        rows.Select(r => r.Text).ShouldBe(["text 1", "text 2", "text 3"]);
        rows.ShouldAllBe(r => r.Id.Version == 7);
    }
}

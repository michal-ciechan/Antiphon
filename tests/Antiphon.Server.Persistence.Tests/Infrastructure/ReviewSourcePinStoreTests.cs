using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: the EF <see cref="ReviewSourcePinStore"/> against Postgres: an appended decision, the decisions
/// of named sources (ordinal names), and one source's history newest first.
/// </summary>
[Category("Integration")]
public sealed class ReviewSourcePinStoreTests
{
    [Test]
    public async Task Appends_and_reads_decisions()
    {
        var options = TestDbFixture.CreateDbContextOptions();
        var source = "phase9-" + Guid.NewGuid().ToString("N")[..8];
        var at = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        ReviewSourcePinEvent Decision(string name, string action, DateTime when) => new()
        {
            Id = Guid.NewGuid(), SourceName = name, ConfigSha = new string('a', 40), FromSha = new string('a', 40),
            ToSha = new string('b', 40), Action = action, Actor = "octocat", ChangedPaths = ["review/checks/sql.md"], At = when,
        };
        try
        {
            await using (var db = new AppDbContext(options))
            {
                var store = new ReviewSourcePinStore(db);
                await store.AddAsync(Decision(source, "Rejected", at), CancellationToken.None);
                await store.AddAsync(Decision(source, "Accepted", at.AddMinutes(5)), CancellationToken.None);
                await store.AddAsync(Decision(source + "-other", "Accepted", at), CancellationToken.None);
            }

            await using (var db = new AppDbContext(options))
            {
                var store = new ReviewSourcePinStore(db);
                (await store.HistoryAsync(source, CancellationToken.None)).Select(e => e.Action).ToArray()
                    .ShouldBe(new[] { "Accepted", "Rejected" });
                (await store.EventsForAsync([source, source.ToUpperInvariant()], CancellationToken.None)).Count.ShouldBe(2);
                (await store.EventsForAsync([source], CancellationToken.None)).First().ChangedPaths.ShouldBe(["review/checks/sql.md"]);
                db.ChangeTracker.Entries().ShouldBeEmpty("the reads are untracked");
            }
        }
        finally
        {
            await using var cleanup = new AppDbContext(options);
            await cleanup.ReviewSourcePinEvents.Where(e => e.SourceName.StartsWith(source)).ExecuteDeleteAsync();
        }
    }
}

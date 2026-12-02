using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: the EF <see cref="SubscriptionUsageSampleReader"/> against Postgres: only parsed samples with a
/// remaining percentage, and the newest one per provider and key.
/// </summary>
[Category("Integration")]
public sealed class SubscriptionUsageSampleReaderTests
{
    [Test]
    public async Task Reads_parsed_samples_and_the_latest_per_key()
    {
        // The parsed list is global, so the test owns an isolated clone.
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var at = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        SubscriptionUsageSample Sample(string key, DateTime observed, SubscriptionUsageParseStatus status, double? remaining) => new()
        {
            Id = Guid.NewGuid(), Provider = AgentKind.ClaudeCode, SubscriptionKey = key, RemainingPercent = remaining,
            ObservedAt = observed, AgentSessionId = Guid.NewGuid(), SourceCommand = "/usage", ParseStatus = status,
        };
        var older = Sample("max", at, SubscriptionUsageParseStatus.Parsed, 40);
        var newer = Sample("max", at.AddMinutes(5), SubscriptionUsageParseStatus.Parsed, 30);
        db.SubscriptionUsageSamples.AddRange(older, newer,
            Sample("max", at.AddMinutes(9), SubscriptionUsageParseStatus.Unparsed, 10),
            Sample("max", at.AddMinutes(9), SubscriptionUsageParseStatus.Parsed, null));
        await db.SaveChangesAsync();

        var reader = new SubscriptionUsageSampleReader(db);
        (await reader.ParsedAsync(CancellationToken.None)).Select(s => s.Id).Order().ToArray()
            .ShouldBe(new[] { older.Id, newer.Id }.Order().ToArray());
        (await reader.LatestParsedAsync(AgentKind.ClaudeCode, "max", CancellationToken.None)).ShouldNotBeNull().Id.ShouldBe(newer.Id);
        (await reader.LatestParsedAsync(AgentKind.ClaudeCode, "MAX", CancellationToken.None)).ShouldBeNull("ordinal key");
    }
}

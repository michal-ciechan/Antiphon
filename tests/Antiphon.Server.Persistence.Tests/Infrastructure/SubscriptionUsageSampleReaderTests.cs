using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
    private static readonly DateTime At = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private static SubscriptionUsageSample Sample(
        AgentKind provider, string key, DateTime observed, SubscriptionUsageParseStatus status, double? remaining) => new()
    {
        Id = Guid.NewGuid(), Provider = provider, SubscriptionKey = key, RemainingPercent = remaining,
        ObservedAt = observed, AgentSessionId = Guid.NewGuid(), SourceCommand = "/usage", ParseStatus = status,
    };

    private static SubscriptionUsageSample Parsed(AgentKind provider, string key, DateTime observed, double remaining = 50) =>
        Sample(provider, key, observed, SubscriptionUsageParseStatus.Parsed, remaining);

    [Test]
    public async Task Reads_parsed_samples_and_the_latest_per_key()
    {
        // The parsed list is global, so the test owns an isolated clone.
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var older = Sample(AgentKind.ClaudeCode, "max", At, SubscriptionUsageParseStatus.Parsed, 40);
        var newer = Sample(AgentKind.ClaudeCode, "max", At.AddMinutes(5), SubscriptionUsageParseStatus.Parsed, 30);
        db.SubscriptionUsageSamples.AddRange(older, newer,
            Sample(AgentKind.ClaudeCode, "max", At.AddMinutes(9), SubscriptionUsageParseStatus.Unparsed, 10),
            Sample(AgentKind.ClaudeCode, "max", At.AddMinutes(9), SubscriptionUsageParseStatus.Parsed, null));
        await db.SaveChangesAsync();

        var reader = new SubscriptionUsageSampleReader(db);
        (await reader.ParsedAsync(CancellationToken.None)).Select(s => s.Id).Order().ToArray()
            .ShouldBe(new[] { older.Id, newer.Id }.Order().ToArray());
        (await reader.LatestParsedAsync(AgentKind.ClaudeCode, "max", CancellationToken.None)).ShouldNotBeNull().Id.ShouldBe(newer.Id);
        (await reader.LatestParsedAsync(AgentKind.ClaudeCode, "MAX", CancellationToken.None)).ShouldBeNull("ordinal key");
    }

    /// <summary>
    /// CARD-2246 V-1: the latest-per-key read selects in the database. With 11 retained parsed samples over 3 keys,
    /// EF materializes exactly 3 rows; the pre-fix path loaded all 11 and grouped them in memory.
    /// </summary>
    [Test]
    public async Task C2246_Latest_per_key_materializes_one_row_per_key()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using (var seed = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
        {
            for (var i = 0; i < 6; i++) seed.SubscriptionUsageSamples.Add(Parsed(AgentKind.ClaudeCode, "max", At.AddMinutes(i)));
            for (var i = 0; i < 4; i++) seed.SubscriptionUsageSamples.Add(Parsed(AgentKind.Codex, "max", At.AddMinutes(i)));
            seed.SubscriptionUsageSamples.Add(Parsed(AgentKind.ClaudeCode, "MAX", At));
            await seed.SaveChangesAsync();
        }

        var counter = new SampleMaterializationCounter();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString, counter));

        var latest = await new SubscriptionUsageSampleReader(db).LatestParsedPerKeyAsync(CancellationToken.None);

        latest.Count.ShouldBe(3);
        counter.Count.ShouldBe(3, "only the newest sample per (provider, key) may leave the database");
    }

    /// <summary>
    /// CARD-2246 V-2: the database read returns what the pre-fix in-memory grouping returned, on an empty store and
    /// on a mixed store (two providers sharing a key, an ordinal case twin, newer unparsed and null-percent rows,
    /// a key with no parsed row, and a tie on the newest <c>ObservedAt</c>).
    /// </summary>
    [Test]
    public async Task C2246_Latest_per_key_matches_the_in_memory_grouping()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var reader = new SubscriptionUsageSampleReader(db);

        (await reader.LatestParsedPerKeyAsync(CancellationToken.None)).ShouldBeEmpty("empty store");

        var tieA = Parsed(AgentKind.Codex, "tie", At.AddMinutes(3), 20);
        var tieB = Parsed(AgentKind.Codex, "tie", At.AddMinutes(3), 21);
        var rows = new List<SubscriptionUsageSample>
        {
            Parsed(AgentKind.ClaudeCode, "max", At, 70),
            Parsed(AgentKind.ClaudeCode, "max", At.AddMinutes(7), 60),
            Parsed(AgentKind.ClaudeCode, "max", At.AddMinutes(2), 65),
            Sample(AgentKind.ClaudeCode, "max", At.AddMinutes(9), SubscriptionUsageParseStatus.Unparsed, 10),
            Sample(AgentKind.ClaudeCode, "max", At.AddMinutes(9), SubscriptionUsageParseStatus.Parsed, null),
            Parsed(AgentKind.Codex, "max", At.AddMinutes(1), 90),
            Parsed(AgentKind.Codex, "max", At.AddMinutes(4), 80),
            Parsed(AgentKind.ClaudeCode, "MAX", At.AddMinutes(8), 5),
            Sample(AgentKind.Codex, "unparsed-only", At.AddMinutes(9), SubscriptionUsageParseStatus.Unparsed, null),
            Parsed(AgentKind.Codex, "tie", At, 30),
            tieA,
            tieB,
        };
        db.SubscriptionUsageSamples.AddRange(rows);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var expected = rows
            .Where(s => s.ParseStatus == SubscriptionUsageParseStatus.Parsed && s.RemainingPercent != null)
            .GroupBy(s => (s.Provider, s.SubscriptionKey))
            .ToDictionary(g => g.Key, g => g.Max(s => s.ObservedAt));

        var latest = await reader.LatestParsedPerKeyAsync(CancellationToken.None);

        latest.Select(s => (s.Provider, s.SubscriptionKey)).Order().ToArray()
            .ShouldBe(expected.Keys.Order().ToArray(), "exactly one row per parsed (provider, ordinal key)");
        foreach (var s in latest)
            s.ObservedAt.ShouldBe(expected[(s.Provider, s.SubscriptionKey)], $"{s.Provider}/{s.SubscriptionKey} is the newest");
        var tie = latest.Single(s => s.SubscriptionKey == "tie");
        new[] { tieA.Id, tieB.Id }.ShouldContain(tie.Id, "a tie returns one of the tied newest samples");
        latest.Single(s => s is { Provider: AgentKind.ClaudeCode, SubscriptionKey: "max" }).RemainingPercent.ShouldBe(60);
        latest.Single(s => s is { Provider: AgentKind.Codex, SubscriptionKey: "max" }).RemainingPercent.ShouldBe(80);
        latest.Single(s => s.SubscriptionKey == "MAX").RemainingPercent.ShouldBe(5);
    }

    private sealed class SampleMaterializationCounter : IMaterializationInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
        {
            if (entity is SubscriptionUsageSample) Interlocked.Increment(ref _count);
            return entity;
        }
    }
}

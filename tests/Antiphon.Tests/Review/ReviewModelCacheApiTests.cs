using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Cache;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #136: <c>GET /api/review-runs/{id}/nodes/{executionId}/cache</c>. A miss is explained against the nearest of
/// the bounded earlier executions of the same node on the same repository and PR; a call with no earlier execution says
/// so; a hit names the run, node and date its entry was made by; an execution paired with another run's id is a 404.
/// Rows are seeded directly, as <see cref="ReviewExecutionArtifactApiTests"/> seeds them.
/// </summary>
[Category("Integration")]
[ClassDataSource<AntiphonWebAppFactory>(Shared = SharedType.PerClass)]
public sealed class ReviewModelCacheApiTests(AntiphonWebAppFactory factory)
{
    private static readonly DecisionRequest Ask = new("diff: +1 -1", [DecisionQuestion.Noul("external_contract", "Public contract?")]);

    [Test]
    public async Task A_miss_names_the_components_that_differ_from_the_nearest_bounded_earlier_entry_and_a_hit_names_its_origin()
    {
        var repo = $"acme/cache-{Guid.NewGuid():N}"[..24];
        var now = DateTime.UtcNow;

        // Seven older runs whose manifests differ in two components, then the nearest (one component), then the miss.
        var older = Enumerable.Range(0, 7)
            .Select(i => Run(repo, now.AddHours(-10 + i), Execution(Manifest("2.1.100", "other state"), ReviewModelCacheOutcome.Miss)))
            .ToList();
        var nearestKey = Key();
        var nearest = Run(repo, now.AddHours(-2), Execution(Manifest("2.1.327"), ReviewModelCacheOutcome.Miss, nearestKey));
        var missed = Run(repo, now.AddHours(-1), Execution(Manifest("2.1.330"), ReviewModelCacheOutcome.Miss));
        var other = Run("acme/elsewhere", now.AddMinutes(-90), Execution(Manifest("2.1.330"), ReviewModelCacheOutcome.Miss));

        // A hit served from an entry the nearest run's execution made.
        var hitKey = Key();
        var hit = Run(repo, now.AddMinutes(-30), Execution(Manifest("2.1.327"), ReviewModelCacheOutcome.Hit, hitKey, savedUsd: 0.0042m));
        var made = nearest.Nodes.Single();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ReviewRuns.AddRange(older.Append(nearest).Append(missed).Append(other).Append(hit));
            db.ReviewModelCacheEntries.Add(new ReviewModelCacheEntry
            {
                Id = Guid.NewGuid(), Key = hitKey, Kind = ReviewModelCacheKey.DecisionKind, Epoch = "1", SchemaVersion = ReviewModelCacheKey.SchemaVersion,
                Response = ReviewModelCacheRecord.Stamp("{\"answers\":{}}", Manifest("2.1.327"),
                    new ReviewModelCacheOrigin(nearest.Id, made.Id, made.NodeId, null, 1)),
                CreatedAt = now.AddHours(-2), LastUsedAt = now, Hits = 3, SizeBytes = 10,
            });
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        var miss = await GetJsonAsync(client, CacheUrl(missed));
        miss.GetProperty("status").GetString().ShouldBe("miss");
        miss.GetProperty("kind").GetString().ShouldBe("decision");
        miss.GetProperty("reason").GetString().ShouldBe("miss: cli.version 2.1.327 → 2.1.330; everything else equal");
        miss.GetProperty("manifest").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ShouldContain("cli.version");
        var differences = miss.GetProperty("differences").EnumerateArray().ToList();
        differences.Count.ShouldBe(1);
        differences[0].GetProperty("name").GetString().ShouldBe("cli.version");
        differences[0].GetProperty("from").GetString().ShouldBe("2.1.327");
        differences[0].GetProperty("to").GetString().ShouldBe("2.1.330");

        var candidates = miss.GetProperty("nearest").EnumerateArray().ToList();
        candidates.Count.ShouldBe(ReviewModelCacheExplainer.MaxPeers, "only the newest earlier executions are compared");
        var named = candidates.Single(c => c.GetProperty("nearest").GetBoolean());
        named.GetProperty("runId").GetGuid().ShouldBe(nearest.Id);
        named.GetProperty("key").GetString().ShouldBe(nearestKey);
        named.GetProperty("stored").GetBoolean().ShouldBeFalse("no entry is stored under that key");
        candidates.ShouldAllBe(c => c.GetProperty("runId").GetGuid() != other.Id, "another repository is another call");

        var first = await GetJsonAsync(client, CacheUrl(older[0]));
        first.GetProperty("reason").GetString().ShouldBe("miss: no prior entry for this call");
        first.GetProperty("nearest").GetArrayLength().ShouldBe(0);

        var served = await GetJsonAsync(client, CacheUrl(hit));
        served.GetProperty("status").GetString().ShouldBe("hit");
        served.GetProperty("savedUsd").GetDecimal().ShouldBe(0.0042m);
        served.GetProperty("reason").GetString()!.ShouldStartWith("hit: served from an entry cached ");
        var origin = served.GetProperty("origin");
        origin.GetProperty("runId").GetGuid().ShouldBe(nearest.Id);
        origin.GetProperty("executionId").GetGuid().ShouldBe(made.Id);
        origin.GetProperty("nodeId").GetString().ShouldBe("categorise");
        origin.GetProperty("hits").GetInt32().ShouldBe(3);
        origin.GetProperty("manifest").GetArrayLength().ShouldBeGreaterThan(0);

        // An execution id paired with another run's id is not found.
        await ShouldBeNotFoundAsync(client, $"/api/review-runs/{other.Id}/nodes/{missed.Nodes.Single().Id}/cache");
        await ShouldBeNotFoundAsync(client, $"/api/review-runs/{missed.Id}/nodes/{Guid.NewGuid()}/cache");
    }

    private static IReadOnlyList<ReviewModelCacheComponent> Manifest(string cliVersion, string state = "diff: +1 -1") =>
        ReviewModelCacheManifest.Build(ReviewModelCacheKey.Decision("1", "cli",
            new ReviewDecisionProvider { Dialect = ReviewDecisionSettings.ClaudeCliDialect, Model = "haiku" }, null, cliVersion, Ask with { State = state }));

    private static string Key() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    private static ReviewNodeExecution Execution(IReadOnlyList<ReviewModelCacheComponent> manifest, string status, string? key = null,
        decimal savedUsd = 0m)
    {
        key ??= Key();
        var lookup = new ReviewModelCacheLookup(ReviewModelCacheKey.DecisionKind, status, key, manifest);
        return new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), NodeId = "categorise", Iteration = 1, Kind = ReviewNodeKind.Decision, Status = ReviewNodeStatus.Succeeded,
            CacheStatus = status, CacheKey = key, CacheSavedUsd = savedUsd,
            OutputJson = ReviewModelCacheRecord.Attach("{\"changeKind\":\"feature\"}", ReviewModelCacheRecord.Create(status, [lookup], null, [])),
        };
    }

    private static ReviewRun Run(string repo, DateTime startedAt, ReviewNodeExecution node)
    {
        node.StartedAt = startedAt;
        node.CompletedAt = startedAt.AddMinutes(1);
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(),
            Subject = new ReviewSubject { Host = ReviewHost.Local, Repo = repo, CreatedAt = startedAt },
            Status = ReviewRunStatus.Closed,
            Stage = ReviewStage.Done,
            StartedAt = startedAt,
            UpdatedAt = startedAt,
            DryRun = true,
            Nodes = [node],
        };
        node.RunId = run.Id;
        return run;
    }

    private static string CacheUrl(ReviewRun run) => $"/api/review-runs/{run.Id}/nodes/{run.Nodes.Single().Id}/cache";

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, url + " " + await response.Content.ReadAsStringAsync());
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task ShouldBeNotFoundAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        response.StatusCode.ShouldBe(HttpStatusCode.NotFound, url);
    }
}

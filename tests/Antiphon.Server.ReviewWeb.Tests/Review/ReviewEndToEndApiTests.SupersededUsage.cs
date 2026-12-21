using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #279: a push while round 1's reviewer calls are still running supersedes them. Once the new iteration commits, each call is
    /// stopped and what it spent so far goes on its retired (superseded) execution and into the run's cost, which the run shows apart as
    /// superseded spend; round 2 then runs on.
    /// </summary>
    [Test]
    public async Task C279_a_push_stops_the_reviewer_calls_it_supersedes_and_keeps_what_they_spent()
    {
        const int number = 2790;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        // Round 1's calls stay in flight under their handles; the pushed head's calls answer at once.
        factory.Reviewer.Respond = request => request.PrNumber == number && request.HeadSha == HeadSha
            ? ReviewAgentResult.Pending(request.Handle ?? $"cli:held-{request.GroupKey}")
            : null;
        factory.Reviewer.Stop = handle => handle.StartsWith("cli:held-", StringComparison.Ordinal)
            ? new ReviewAgentUsage("claude-cli", "claude-held", ReviewTransport.OneShot, 12_000, 800, 0.12m, "actual", "claude-code", "2.1.0",
                ReviewModelPricing.PriceTable) { CacheReadTokens = 10_000, CacheWriteTokens = 0, UncachedInputTokens = 2_000 }
            : null;
        using var client = factory.CreateClient();
        try
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            var runId = Guid.Parse(id);
            var held = await HeldReviewersAsync(runId);

            pr.Push(FixedHeadSha, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

            var stopped = await RecordedSupersededAsync(runId, held.Count);
            factory.Reviewer.Stopped.Where(h => h.StartsWith("cli:held-", StringComparison.Ordinal))
                .ShouldBe(held.Select(n => $"cli:held-{n.ItemKey}"), ignoreOrder: true, "each superseded call was stopped once");
            stopped.ShouldAllBe(n => n.IsSuperseded, "the executions stay superseded");
            stopped.ShouldAllBe(n => n.InputTokens == 12_000 && n.OutputTokens == 800 && n.PromptCacheReadTokens == 10_000
                && n.UncachedInputTokens == 2_000 && n.CostUsd == 0.12m && n.CostSource == ReviewModelPricing.PriceTable && n.Model == "claude-held");

            var superseded = 0.12m * held.Count;
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            run.GetProperty("costSupersededUsd").GetDecimal().ShouldBe(superseded, "the run shows the superseded spend apart");
            run.GetProperty("costUsd").GetDecimal().ShouldBeGreaterThanOrEqualTo(superseded, "and its totals include it");
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                (await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewRuns.AsNoTracking()
                    .Where(r => r.Id == runId).Select(r => r.CostUsd).SingleAsync()).ShouldBeGreaterThanOrEqualTo(superseded);
            }

            await WaitForNodeAsync(client, id, 2, "publish");
        }
        finally
        {
            factory.Reviewer.Respond = null;
            factory.Reviewer.Stop = null;
        }
    }

    /// <summary>
    /// GitHub #279 follow-up, point 2: a stopped call whose tokens nothing priced (no price table, no earlier priced call of its model)
    /// records them at <c>Review:Agents:EstimatePricePerMillionUsd</c> ($3 a million by default), flagged as an estimate, never $0.
    /// </summary>
    [Test]
    public async Task C279_a_stopped_call_nothing_priced_records_the_estimate_rate_not_zero()
    {
        const int number = 2792;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Respond = request => request.PrNumber == number && request.HeadSha == HeadSha
            ? ReviewAgentResult.Pending(request.Handle ?? $"cli:held-{request.GroupKey}")
            : null;
        factory.Reviewer.Stop = handle => handle.StartsWith("cli:held-", StringComparison.Ordinal)
            ? new ReviewAgentUsage("claude-cli", "claude-never-priced-2792", ReviewTransport.OneShot, 12_000, 800, 0m, "actual")
                { CacheReadTokens = 10_000, CacheWriteTokens = 0, UncachedInputTokens = 2_000 }
            : null;
        using var client = factory.CreateClient();
        try
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            var runId = Guid.Parse(id);
            var held = await HeldReviewersAsync(runId);

            pr.Push(FixedHeadSha, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

            // 2,000 fresh + 0.1 x 10,000 read + 5 x 800 output = 7,000 units at $3 a million.
            (await RecordedSupersededAsync(runId, held.Count)).ShouldAllBe(n => n.CostUsd == 0.021m && n.CostSource == ReviewModelPricing.Estimate);
            await WaitForNodeAsync(client, id, 2, "publish");
        }
        finally
        {
            factory.Reviewer.Respond = null;
            factory.Reviewer.Stop = null;
        }
    }

    /// <summary>Round 1's reviewer items once every started call is parked under its handle.</summary>
    private async Task<List<ReviewNodeExecution>> HeldReviewersAsync(Guid runId)
    {
        var deadline = DateTime.UtcNow + StepTimeout;
        var settled = 0;
        while (true)
        {
            var started = factory.Reviewer.Requests.Count(r => r.RunId == runId && r.Handle is null);
            await using var scope = factory.Services.CreateAsyncScope();
            var waiting = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewNodeExecutions.AsNoTracking()
                .Where(n => n.RunId == runId && n.Iteration == 1 && n.Kind == ReviewNodeKind.Agent && n.ItemKey != null
                    && n.Status == ReviewNodeStatus.Waiting && n.OutputJson != null)
                .ToListAsync();
            // OutputJson is jsonb: match the parked handle here, not with a SQL LIKE.
            waiting = waiting.Where(n => n.OutputJson!.Contains("cli:held-", StringComparison.Ordinal)).ToList();
            settled = started > 0 && waiting.Count == started ? settled + 1 : 0;
            if (settled >= 3)
                return waiting;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Run {runId}: {waiting.Count} of {started} round 1 reviewers parked within {StepTimeout}");
            await Task.Delay(100);
        }
    }

    /// <summary>Round 1's reviewer items once <paramref name="count"/> of them have their stopped usage recorded.</summary>
    private async Task<List<ReviewNodeExecution>> RecordedSupersededAsync(Guid runId, int count)
    {
        var deadline = DateTime.UtcNow + StepTimeout;
        while (true)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var recorded = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewNodeExecutions.AsNoTracking()
                .Where(n => n.RunId == runId && n.Iteration == 1 && n.Kind == ReviewNodeKind.Agent && n.ItemKey != null && n.InputTokens > 0)
                .ToListAsync();
            if (recorded.Count >= count)
                return recorded;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Run {runId}: {recorded.Count} of {count} superseded reviewers recorded their usage within {StepTimeout}");
            await Task.Delay(100);
        }
    }
}

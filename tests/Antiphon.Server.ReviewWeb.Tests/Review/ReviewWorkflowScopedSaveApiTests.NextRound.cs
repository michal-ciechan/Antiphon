using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GH-62 S4 on the service side, with the executor off so nothing moves on its own: a NextRound save is refused for a
/// finished run or without a run; a failed run's same-round recheck keeps its graph and the pending revision; a push or a
/// requested round applies it.
/// </summary>
public sealed partial class ReviewWorkflowScopedSaveApiTests
{
    private const string NextRoundRepo = "acme/save-next";

    [Test]
    public async Task C62S4_a_failed_run_recheck_keeps_its_graph_and_a_push_applies_the_next_round_revision(CancellationToken ct)
    {
        const int number = 262040;
        using var client = factory.CreateClient();
        var id = (await IntakeAsync(client, NextRoundRepo, number, ct)).GetProperty("id").GetGuid();
        var pinned = Pin(await RunAsync(client, id, ct));
        var revision = await SaveNextRoundAsync(client, id, ct);

        // Failed and retried with no push: the same round, so the run keeps its graph and the revision stays pending.
        await FailAsync(id, ct);
        (await client.PostAsync($"/api/review-runs/{id}/refresh", null, ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var run = await RunAsync(client, id, ct);
        var recheck = Latest(run);
        (recheck.GetProperty("iteration").GetInt32(), recheck.GetProperty("round").GetInt32(), recheck.GetProperty("trigger").GetString())
            .ShouldBe((2, 1, "recheck"));
        Pin(run).ShouldBe(pinned, "a same-round recheck keeps the pinned graph");
        Pending(run).ShouldBe(revision, "the revision waits for the next round");

        // Failed again, then a push: a new head pins the revision. GitHub #291: round 1 reviewed nothing (the executor is off here, so no
        // step after intake ran), so the new head is reviewed as round 1 rather than round 2.
        await FailAsync(id, ct);
        factory.Host.Pr(number).Push(new string('c', 40), [], "");
        (await client.PostAsync($"/api/review-runs/{id}/refresh", null, ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        run = await RunAsync(client, id, ct);
        var push = Latest(run);
        (push.GetProperty("iteration").GetInt32(), push.GetProperty("round").GetInt32(), push.GetProperty("trigger").GetString())
            .ShouldBe((3, 1, "push"));
        Pin(run).ShouldBe(revision);
        Pending(run).ShouldBeNull();
    }

    [Test]
    public async Task C62S4_a_requested_round_on_a_failed_run_applies_the_next_round_revision(CancellationToken ct)
    {
        const int number = 262041;
        using var client = factory.CreateClient();
        var id = (await IntakeAsync(client, NextRoundRepo, number, ct)).GetProperty("id").GetGuid();
        var pinned = Pin(await RunAsync(client, id, ct));
        var revision = await SaveNextRoundAsync(client, id, ct);
        revision.ShouldNotBe(pinned);

        await FailAsync(id, ct);
        using var requested = await client.PostAsJsonAsync($"/api/review-runs/{id}/rounds", new { steerPrompt = (string?)null }, ct);
        requested.StatusCode.ShouldBe(HttpStatusCode.OK, await requested.Content.ReadAsStringAsync(ct));
        var run = await requested.Content.ReadFromJsonAsync<JsonElement>(ct);
        Latest(run).GetProperty("iteration").GetInt32().ShouldBe(2);
        Pin(run).ShouldBe(revision, "a requested round pins the revision saved for it");
        Pending(run).ShouldBeNull();
        Pin(await RunAsync(client, id, ct)).ShouldBe(revision);
    }

    [Test]
    public async Task C62S4_a_next_round_save_is_refused_for_a_finished_run_and_without_a_run(CancellationToken ct)
    {
        using var client = factory.CreateClient();
        var closed = (await IntakeAsync(client, NextRoundRepo, 262042, ct)).GetProperty("id").GetGuid();
        await SetStatusAsync(closed, ReviewRunStatus.Closed, ct);
        var merged = (await IntakeAsync(client, NextRoundRepo, 262043, ct)).GetProperty("id").GetGuid();
        await SetStatusAsync(merged, ReviewRunStatus.Merged, ct);
        var before = await CountRevisionsAsync(ct);
        var graph = await DraftAsync(client, "finished", ct);

        foreach (var run in new[] { closed, merged })
        {
            using var refused = await client.PostAsJsonAsync("/api/review-workflows/revisions",
                new { scope = "NextRound", runId = run, name = "next-round", note = "Too late.", graph }, ct);
            refused.StatusCode.ShouldBe(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync(ct));
            (await refused.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("code").GetString().ShouldBe("review_run_finished");
            Pending(await RunAsync(client, run, ct)).ShouldBeNull();
        }

        using var noRun = await client.PostAsJsonAsync("/api/review-workflows/revisions",
            new { scope = "NextRound", name = "next-round", note = "Which run?", graph }, ct);
        noRun.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, await noRun.Content.ReadAsStringAsync(ct));
        (await noRun.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("errors").TryGetProperty("runId", out _).ShouldBeTrue();

        (await CountRevisionsAsync(ct)).ShouldBe(before, "a refused save stores nothing");
    }

    private static async Task<Guid> SaveNextRoundAsync(HttpClient client, Guid runId, CancellationToken ct)
    {
        using var saved = await client.PostAsJsonAsync("/api/review-workflows/revisions",
            new { scope = "NextRound", runId, name = "next-round", note = "Try a tweak on this run.", graph = await DraftAsync(client, "next round", ct) }, ct);
        saved.StatusCode.ShouldBe(HttpStatusCode.Created, await saved.Content.ReadAsStringAsync(ct));
        var revision = (await saved.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetGuid();
        Pending(await RunAsync(client, runId, ct)).ShouldBe(revision);
        return revision;
    }

    private static Task<JsonElement> RunAsync(HttpClient client, Guid id, CancellationToken ct) =>
        client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}", ct);

    private static JsonElement Latest(JsonElement run) =>
        run.GetProperty("iterations").EnumerateArray().MaxBy(i => i.GetProperty("iteration").GetInt32());

    private static Guid? Pending(JsonElement run) =>
        run.GetProperty("pendingWorkflowRevisionId") is { ValueKind: JsonValueKind.String } pending ? pending.GetGuid() : null;

    /// <summary>The run as the executor leaves a failure: Failed, with the current iteration's latest top-level node Failed.</summary>
    private async Task FailAsync(Guid id, CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var run = await db.ReviewRuns.Include(r => r.Nodes).SingleAsync(r => r.Id == id, ct);
        var iteration = run.Nodes.Max(n => n.Iteration);
        var node = run.Nodes.Where(n => n.Iteration == iteration && n.ItemKey == null).MaxBy(n => n.Sequence)!;
        node.Status = ReviewNodeStatus.Failed;
        node.CompletedAt = DateTime.UtcNow;
        run.Status = ReviewRunStatus.Failed;
        await db.SaveChangesAsync(ct);
    }

    private async Task SetStatusAsync(Guid id, ReviewRunStatus status, CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewRuns.Where(r => r.Id == id)
            .ExecuteUpdateAsync(update => update.SetProperty(r => r.Status, status), ct);
    }

    private async Task<int> CountRevisionsAsync(CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewWorkflowRevisions.CountAsync(ct);
    }
}

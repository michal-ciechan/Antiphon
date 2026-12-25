using System.Net;
using System.Net.Http.Json;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewSignInApiTests
{
    /// <summary>GH-62 S2: a repository cookie saves only on its granted repository, never instance-wide.</summary>
    [Test]
    public async Task An_out_of_grant_workflow_save_is_refused_and_stores_nothing(CancellationToken ct)
    {
        using var dev = NewClient();
        await SignInAsync(dev, "dev-code", "/reviews");
        var before = await CountWorkflowRevisionsAsync(ct);
        var draft = await ReviewWorkflowScopedSaveApiTests.DraftAsync(dev, "dev edit", ct);

        using var granted = await ReviewWorkflowScopedSaveApiTests.PostSaveAsync(
            dev, "Repository", FixtureRepository(WritableRepo).Key, "granted repository", draft, ct);
        granted.StatusCode.ShouldBe(HttpStatusCode.Created, await granted.Content.ReadAsStringAsync(ct));

        using var outside = await ReviewWorkflowScopedSaveApiTests.PostSaveAsync(
            dev, "Repository", FixtureRepository("acme/private-workflows").Key, "outside the grant", draft, ct);
        outside.StatusCode.ShouldBeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.NotFound);
        using var instance = await ReviewWorkflowScopedSaveApiTests.PostSaveAsync(dev, "Instance", null, "instance-wide", draft, ct);
        instance.StatusCode.ShouldBeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.NotFound);

        (await CountWorkflowRevisionsAsync(ct)).ShouldBe(before + 1, "only the granted save is stored");
    }

    /// <summary>GH-62 S4: a next-round save for a run outside the viewer's write grant is refused and queues nothing.</summary>
    [Test]
    public async Task C62S4_a_next_round_save_for_a_run_outside_the_grant_is_refused_and_queues_nothing(CancellationToken ct)
    {
        using var boss = NewClient();
        await SignInAsync(boss, "boss-code", "/reviews");
        using var seeded = await SeedDemoAsync(boss);
        seeded.EnsureSuccessStatusCode();
        Guid outsideRun;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            outsideRun = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewRuns
                .Where(r => r.Subject.Repo == "acme/orders-service"
                    && r.Status != ReviewRunStatus.Closed && r.Status != ReviewRunStatus.Merged)
                .Select(r => r.Id).FirstAsync(ct);
        }

        using var dev = NewClient();
        await SignInAsync(dev, "dev-code", "/reviews");
        var before = await CountWorkflowRevisionsAsync(ct);
        var draft = await ReviewWorkflowScopedSaveApiTests.DraftAsync(dev, "dev next round", ct);
        using var outside = await dev.PostAsJsonAsync("/api/review-workflows/revisions",
            new { scope = "NextRound", runId = outsideRun, name = "next-round", note = "outside the grant", graph = draft }, ct);
        outside.StatusCode.ShouldBeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.NotFound);

        (await CountWorkflowRevisionsAsync(ct)).ShouldBe(before, "a refused save stores nothing");
        await using var check = factory.Services.CreateAsyncScope();
        (await check.ServiceProvider.GetRequiredService<AppDbContext>().ReviewRuns.AsNoTracking()
            .Where(r => r.Id == outsideRun).Select(r => r.PendingWorkflowRevisionId).SingleAsync(ct)).ShouldBeNull();
    }

    private async Task<int> CountWorkflowRevisionsAsync(CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewWorkflowRevisions.CountAsync(ct);
    }
}

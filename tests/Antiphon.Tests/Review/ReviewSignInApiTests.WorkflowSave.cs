using System.Net;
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

    private async Task<int> CountWorkflowRevisionsAsync(CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewWorkflowRevisions.CountAsync(ct);
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #116: <c>GET /api/review-runs</c> with <c>active=true</c> leaves finished runs (Merged, Closed, and Failed after
/// <c>Review:RunsList:FailedActiveDays</c>) out in the query and counts them; <c>status=</c> takes a list. Each test reads
/// only its own repo, so runs other tests leave in the shared database do not count.
/// </summary>
[Category("Integration")]
[ClassDataSource<AntiphonWebAppFactory>(Shared = SharedType.PerClass)]
public sealed class ReviewRunsListApiTests(AntiphonWebAppFactory factory)
{
    [Test]
    public async Task Active_view_hides_finished_runs_and_counts_them()
    {
        var repo = $"acme/runs-{Guid.NewGuid():N}";
        var now = DateTime.UtcNow;
        var queued = NewRun(repo, ReviewRunStatus.Queued, now);
        var atGate = NewRun(repo, ReviewRunStatus.AtGate, now.AddMinutes(-1));
        var awaitingMerge = NewRun(repo, ReviewRunStatus.AwaitingMerge, now.AddMinutes(-2));
        var failedRecently = NewRun(repo, ReviewRunStatus.Failed, now.AddDays(-1));
        var failedLongAgo = NewRun(repo, ReviewRunStatus.Failed, now.AddDays(-8));
        var merged = NewRun(repo, ReviewRunStatus.Merged, now.AddMinutes(-3));
        var closedDryRun = NewRun(repo, ReviewRunStatus.Closed, now.AddMinutes(-4));
        closedDryRun.DryRun = true;
        await SaveAsync(queued, atGate, awaitingMerge, failedRecently, failedLongAgo, merged, closedDryRun);
        using var client = factory.CreateClient();

        var active = await ListAsync(client, $"?repo={repo}&active=true");
        Ids(active).ShouldBe([queued.Id, atGate.Id, awaitingMerge.Id, failedRecently.Id]);
        active.GetProperty("total").GetInt32().ShouldBe(4);
        active.GetProperty("activeOnly").GetBoolean().ShouldBeTrue();
        active.GetProperty("finished").GetInt32().ShouldBe(3);
        active.GetProperty("finishedHidden").GetInt32().ShouldBe(3);
        active.GetProperty("failedActiveDays").GetInt32().ShouldBe(7);

        var all = await ListAsync(client, $"?repo={repo}");
        Ids(all).ShouldBe([queued.Id, atGate.Id, awaitingMerge.Id, merged.Id, closedDryRun.Id, failedRecently.Id, failedLongAgo.Id]);
        all.GetProperty("activeOnly").GetBoolean().ShouldBeFalse();
        all.GetProperty("finished").GetInt32().ShouldBe(3);
        all.GetProperty("finishedHidden").GetInt32().ShouldBe(0);

        var explicitFalse = await ListAsync(client, $"?repo={repo}&active=false");
        Ids(explicitFalse).Count.ShouldBe(7);
    }

    [Test]
    public async Task Status_list_is_comma_separated_or_repeated_and_combines_with_active()
    {
        var repo = $"acme/runs-{Guid.NewGuid():N}";
        var now = DateTime.UtcNow;
        var running = NewRun(repo, ReviewRunStatus.Running, now);
        var approved = NewRun(repo, ReviewRunStatus.Approved, now.AddMinutes(-1));
        var merged = NewRun(repo, ReviewRunStatus.Merged, now.AddMinutes(-2));
        var failedLongAgo = NewRun(repo, ReviewRunStatus.Failed, now.AddDays(-30));
        await SaveAsync(running, approved, merged, failedLongAgo);
        using var client = factory.CreateClient();

        Ids(await ListAsync(client, $"?repo={repo}&status=Running,merged")).ShouldBe([running.Id, merged.Id]);
        Ids(await ListAsync(client, $"?repo={repo}&status=Running&status=Approved")).ShouldBe([running.Id, approved.Id]);
        Ids(await ListAsync(client, $"?repo={repo}&status=Merged")).ShouldBe([merged.Id], "a single status keeps working");

        // The finished count follows the status filter: only the finished runs a status-filtered view would hide.
        var activeMergedOrFailed = await ListAsync(client, $"?repo={repo}&status=Merged,Failed,Running&active=true");
        Ids(activeMergedOrFailed).ShouldBe([running.Id]);
        activeMergedOrFailed.GetProperty("finishedHidden").GetInt32().ShouldBe(2);
    }

    [Test]
    [Arguments("status=Queued,Bogus", "status must be one of")]
    [Arguments("active=maybe", "active must be true or false")]
    public async Task Invalid_list_query_values_are_refused(string query, string message)
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/api/review-runs?{query}");

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync()).ShouldContain(message);
    }

    [Test]
    public void A_negative_failed_active_window_refuses_to_start()
    {
        var services = new ServiceCollection();
        services.AddOptions<ReviewSettings>().Configure(s => s.RunsList.FailedActiveDays = -1).ValidateOnStart();
        services.AddSingleton<IValidateOptions<ReviewSettings>, ReviewRunsListSettingsValidator>();
        using var provider = services.BuildServiceProvider();

        var failure = Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IOptions<ReviewSettings>>().Value);

        failure.Failures.Single().ShouldContain("Review:RunsList:FailedActiveDays is -1");
        new ReviewRunsListSettingsValidator().Validate(null, new ReviewSettings()).Succeeded.ShouldBeTrue("the default, 7 days");
        new ReviewRunsListSettingsValidator().Validate(null, new ReviewSettings { RunsList = { FailedActiveDays = 0 } })
            .Succeeded.ShouldBeTrue("0: a failed run is finished at once");
    }

    private static List<Guid> Ids(JsonElement list) =>
        list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToList();

    private static async Task<JsonElement> ListAsync(HttpClient client, string query)
    {
        using var response = await client.GetAsync($"/api/review-runs{query}");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, query);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task SaveAsync(params ReviewRun[] runs)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.ReviewRuns.AddRange(runs);
        await db.SaveChangesAsync();
    }

    private static ReviewRun NewRun(string repo, ReviewRunStatus status, DateTime updatedAt) => new()
    {
        Subject = new ReviewSubject { Host = ReviewHost.Local, Repo = repo, CreatedAt = updatedAt },
        Status = status,
        Stage = status is ReviewRunStatus.Merged or ReviewRunStatus.Closed ? ReviewStage.Done : ReviewStage.Review,
        StartedAt = updatedAt,
        UpdatedAt = updatedAt,
    };
}

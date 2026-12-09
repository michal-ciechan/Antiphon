using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GH-56 S2: one open run per GitHub pull request, keyed by the captured repository identity and PR
/// number (D-2, D-7). Repeated and concurrent intake return the open run; an explicit close lets the
/// next intake start a new run and keeps the old history; a caller without a grant changes nothing.
/// The executor is off, so a created run stays Queued.
/// </summary>
[Category("Integration")]
[NotInParallel("review-intake-api")]
[ParallelLimiter<ProcessSpawnLimit>]
[ClassDataSource<ReviewRunIntakeApiTests.Factory>(Shared = SharedType.PerClass)]
public sealed class ReviewRunIntakeApiTests(ReviewRunIntakeApiTests.Factory factory)
{
    private const string Repo = "acme/widgets";
    private static readonly CodeHostRepositoryIdentity Identity = new(new Uri("https://github.example/api/v3/"), 5601);

    [Test]
    public async Task Repeated_intake_returns_one_run(CancellationToken ct)
    {
        const int number = 209600;
        using var client = OpenPullRequest(number);
        var created = await IntakeAsync(client, number, HttpStatusCode.Created, ct);
        var existing = await IntakeAsync(client, number, HttpStatusCode.OK, ct);

        Id(existing).ShouldBe(Id(created));
        created.GetProperty("existing").GetBoolean().ShouldBeFalse();
        existing.GetProperty("existing").GetBoolean().ShouldBeTrue();
        await AssertStoredRunsAsync(number, 1, ct);
    }

    [Test]
    public async Task Parallel_intakes_save_one_run(CancellationToken ct)
    {
        const int number = 209640;
        factory.Race.Arm(number);
        using var client = OpenPullRequest(number);

        var first = client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = Repo, prNumber = number }, ct);
        var second = client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = Repo, prNumber = number }, ct);
        var responses = await Task.WhenAll(first, second);
        using var left = responses[0];
        using var right = responses[1];

        string.Join(",", responses.Select(r => (int)r.StatusCode).Order()).ShouldBe("200,201",
            $"{await left.Content.ReadAsStringAsync(ct)}\n{await right.Content.ReadAsStringAsync(ct)}");
        Id(await left.Content.ReadFromJsonAsync<JsonElement>(ct)).ShouldBe(Id(await right.Content.ReadFromJsonAsync<JsonElement>(ct)));
        await AssertStoredRunsAsync(number, 1, ct);
    }

    [Test]
    public async Task Close_then_intake_creates_one_new_run_and_keeps_history(CancellationToken ct)
    {
        const int number = 209630;
        using var client = OpenPullRequest(number);
        var created = await IntakeAsync(client, number, HttpStatusCode.Created, ct);
        var id = Id(created);

        using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "superseded by the author" }, ct);
        closed.StatusCode.ShouldBe(HttpStatusCode.OK, await closed.Content.ReadAsStringAsync(ct));

        // GitHub #209: the closed run is on the same head, so a new run there is an explicit choice (newRun).
        var refused = await IntakeAsync(client, number, HttpStatusCode.Conflict, ct);
        refused.GetProperty("code").GetString().ShouldBe("review_run_exists_for_head");
        refused.GetProperty("existingRunId").GetString().ShouldBe(id.ToString());
        var replacement = await IntakeAsync(client, number, HttpStatusCode.Created, ct, newRun: true);
        Id(replacement).ShouldNotBe(id);
        replacement.GetProperty("existing").GetBoolean().ShouldBeFalse();
        var again = await IntakeAsync(client, number, HttpStatusCode.OK, ct);
        Id(again).ShouldBe(Id(replacement), "the new run is now the PR's one open run");
        await AssertStoredRunsAsync(number, 2, ct);

        var old = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}", ct);
        old.GetProperty("status").GetString().ShouldBe("Closed");
        old.GetProperty("iterations").GetArrayLength().ShouldBe(1, "the closed run keeps its history");
        old.GetProperty("nodes").EnumerateArray().ShouldContain(node => node.GetProperty("nodeId").GetString() == "review-run-close");
    }

    [Test]
    public async Task Out_of_grant_intake_reads_and_writes_nothing(CancellationToken ct)
    {
        const int number = 209650;
        using var client = OpenPullRequest(number);
        var created = await IntakeAsync(client, number, HttpStatusCode.Created, ct);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var before = await db.ReviewRuns.AsNoTracking().SingleAsync(r => r.Id == Id(created), ct);
        var runs = await db.ReviewRuns.CountAsync(ct);
        var subjects = await db.ReviewSubjects.CountAsync(ct);

        // A signed-in viewer whose grants name another repository (GitHub sign-in mode).
        var signedIn = Options.Create(new ReviewSettings { Auth = { Mode = ReviewAuthModes.GitHub } });
        var reads = new ReviewReadScope(new ReviewStore(db), signedIn, scope.ServiceProvider.GetRequiredService<CodeHostRouter>());
        var viewer = new ReviewViewer("outsider", null, [], new HashSet<string>(StringComparer.Ordinal) { "https://github.example/api/v3/|1" });
        var service = ActivatorUtilities.CreateInstance<ReviewService>(scope.ServiceProvider, viewer, reads);
        var pullRequestReads = 0;
        factory.Host.BeforeGetPullRequest = (_, _) =>
        {
            Interlocked.Increment(ref pullRequestReads);
            return Task.CompletedTask;
        };
        try
        {
            var denied = await Should.ThrowAsync<ForbiddenException>(() =>
                service.CreateRunAsync(new CreateReviewRunRequest(ReviewHost.GitHub, Repo, number), ct));
            denied.StatusCode.ShouldBe(403);
        }
        finally
        {
            factory.Host.BeforeGetPullRequest = null;
        }

        pullRequestReads.ShouldBe(0, "the grant check runs before any pull request read or open-run lookup");
        (await db.ReviewRuns.CountAsync(ct)).ShouldBe(runs);
        (await db.ReviewSubjects.CountAsync(ct)).ShouldBe(subjects);
        var after = await db.ReviewRuns.AsNoTracking().SingleAsync(r => r.Id == before.Id, ct);
        (after.Status, after.UpdatedAt).ShouldBe((before.Status, before.UpdatedAt));
    }

    private HttpClient OpenPullRequest(int number)
    {
        factory.Host.Open(number, "Fix the lease", "author", new string('a', 40), new string('b', 40), [], "");
        return factory.CreateClient();
    }

    private async Task AssertStoredRunsAsync(int number, int total, CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var runs = db.ReviewRuns.Where(r => r.Subject.PrNumber == number);
        (await runs.CountAsync(ct)).ShouldBe(total);
        (await runs.CountAsync(r => r.Status != ReviewRunStatus.Closed, ct)).ShouldBe(1);
        (await db.ReviewSubjects.CountAsync(s => s.PrNumber == number, ct)).ShouldBe(total);
    }

    private static Guid Id(JsonElement run) => run.GetProperty("id").GetGuid();

    private static async Task<JsonElement> IntakeAsync(HttpClient client, int number, HttpStatusCode expected, CancellationToken ct, bool newRun = false)
    {
        using var response = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = Repo, prNumber = number, newRun }, ct);
        response.StatusCode.ShouldBe(expected, await response.Content.ReadAsStringAsync(ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    public sealed class Factory : AntiphonWebAppFactory
    {
        internal ScriptedCodeHost Host { get; } = new() { RepositoryIdentity = _ => Identity };
        internal IntakeRace Race { get; } = new();

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(Host);
            services.PostConfigure<ReviewExecutorSettings>(options => options.Enabled = false);
            services.PostConfigure<ReviewPollingSettings>(options => options.Enabled = false);
            services.PostConfigure<ReviewSettings>(options =>
            {
                options.AllowViewerHeader = true;
                options.DefaultViewerLogin = "ops";
            });
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(Race));
        }
    }

    // Both requests have passed the open-run lookup and are ready to insert in independent DbContexts.
    internal sealed class IntakeRace : SaveChangesInterceptor
    {
        private TaskCompletionSource _bothReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _number;
        private int _arrived;

        public void Arm(int number)
        {
            _bothReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _arrived = 0;
            Volatile.Write(ref _number, number);
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<ReviewRun>().Any(entry =>
                    entry.State == EntityState.Added && entry.Entity.Subject?.PrNumber == Volatile.Read(ref _number)))
            {
                if (Interlocked.Increment(ref _arrived) == 2)
                    _bothReady.TrySetResult();
                await _bothReady.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }

            return result;
        }
    }
}

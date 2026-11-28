using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Orchestration;
using Antiphon.Server.Infrastructure.Review;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Integration")]
[NotInParallel("review-intake-api")]
[ParallelLimiter<ProcessSpawnLimit>]
[ClassDataSource<ReviewRunIntakeApiTests.Factory>(Shared = SharedType.PerClass)]
public sealed class ReviewRunIntakeApiTests(ReviewRunIntakeApiTests.Factory factory)
{
    private const string Repo = "acme/widgets";
    private const string TransferredRepo = "transferred/widgets";
    private const string ClosedCommandRepo = "closed-history/widgets";

    [Test]
    public async Task Repeated_intake_returns_one_run(CancellationToken ct)
    {
        const int number = 209600;
        using var client = OpenPullRequest(number);
        var created = await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct);
        var existing = await IntakeAsync(client, Repo, number, HttpStatusCode.OK, ct);

        Id(existing).ShouldBe(Id(created));
        created.GetProperty("existing").GetBoolean().ShouldBeFalse();
        existing.GetProperty("existing").GetBoolean().ShouldBeTrue();
        await AssertStoredRunsAsync(number, 1, ct);
    }

    [Test]
    public async Task Every_non_closed_status_keeps_its_run(CancellationToken ct)
    {
        var cases = Enum.GetValues<ReviewRunStatus>().Where(status => status != ReviewRunStatus.Closed)
            .Select(status => (Status: status, Stage: ReviewStage.Intake))
            .Select(item => item.Status == ReviewRunStatus.Failed ? (item.Status, Stage: ReviewStage.Review) : item)
            .Append((Status: ReviewRunStatus.Failed, Stage: ReviewStage.Publish))
            .ToArray();

        for (var i = 0; i < cases.Length; i++)
        {
            var number = 209610 + i;
            var (status, stage) = cases[i];
            using var client = OpenPullRequest(number);
            var created = await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct);
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var run = await db.ReviewRuns.SingleAsync(r => r.Id == Id(created), ct);
                run.Status = status;
                run.Stage = stage;
                await db.SaveChangesAsync(ct);
            }

            var existing = await IntakeAsync(client, Repo, number, HttpStatusCode.OK, ct);
            Id(existing).ShouldBe(Id(created), $"{status} at {stage}");
            existing.GetProperty("status").GetString().ShouldBe(status.ToString());
            existing.GetProperty("stage").GetString().ShouldBe(stage.ToString());

            if (status == ReviewRunStatus.Failed)
            {
                using var refreshed = await client.PostAsync($"/api/review-runs/{Id(created)}/refresh", null, ct);
                refreshed.StatusCode.ShouldBe(HttpStatusCode.Accepted);
                var retried = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{Id(created)}", ct);
                Id(retried).ShouldBe(Id(created));
                retried.GetProperty("round").GetInt32().ShouldBe(1);
                retried.GetProperty("iterations").EnumerateArray().Last().GetProperty("trigger").GetString().ShouldBe("recheck");
            }

            await AssertStoredRunsAsync(number, 1, ct);
        }
    }

    [Test]
    public async Task Close_checks_token_preserves_audit_and_allows_a_new_run(CancellationToken ct)
    {
        const int number = 209630;
        using var client = OpenPullRequest(number);
        client.DefaultRequestHeaders.Add("X-Review-Viewer", "operator-alex");
        var created = await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct);
        var id = Id(created);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var run = await db.ReviewRuns.SingleAsync(r => r.Id == id, ct);
            run.Status = ReviewRunStatus.AtGate;
            run.Stage = ReviewStage.HumanGate;
            run.WaitingOn = ReviewWaitingOn.Humans;
            db.ReviewGates.Add(new ReviewGate
            {
                Id = Guid.NewGuid(), RunId = id, Kind = ReviewGateKind.ReviewGate, NodeId = "human-review",
                Iteration = 1, Status = ReviewQueueItemStatus.Unassigned, OpenedAt = DateTime.UtcNow,
            });
            db.ReviewNodeExecutions.Add(new ReviewNodeExecution
            {
                Id = Guid.NewGuid(), RunId = id, NodeId = "human-review", Iteration = 1, Sequence = 2,
                Kind = ReviewNodeKind.Gate, Status = ReviewNodeStatus.Waiting,
            });
            await db.SaveChangesAsync(ct);
        }

        var closeUri = $"/api/review-runs/{id}/close";
        var previousToken = created.TryGetProperty("concurrencyToken", out var token) ? token.GetUInt32() : uint.MaxValue;
        using var stale = await client.PostAsJsonAsync(closeUri, new { concurrencyToken = previousToken, reason = "stale" }, ct);
        stale.StatusCode.ShouldBe(HttpStatusCode.Conflict, await stale.Content.ReadAsStringAsync(ct));
        var atGate = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}", ct);
        var concurrencyToken = atGate.GetProperty("concurrencyToken").GetUInt32();
        var request = new { concurrencyToken, reason = "  superseded by the author  " };
        using var closed = await client.PostAsJsonAsync(closeUri, request, ct);
        closed.StatusCode.ShouldBe(HttpStatusCode.OK, await closed.Content.ReadAsStringAsync(ct));
        var detail = await closed.Content.ReadFromJsonAsync<JsonElement>(ct);
        detail.GetProperty("status").GetString().ShouldBe("Closed");
        detail.GetProperty("stage").GetString().ShouldBe("Done");
        var closure = detail.GetProperty("closure");
        closure.GetProperty("actor").GetString().ShouldBe("operator-alex");
        closure.GetProperty("reason").GetString().ShouldBe("superseded by the author");
        var gate = detail.GetProperty("gates").EnumerateArray().Single();
        gate.GetProperty("status").GetString().ShouldBe("Done");
        gate.GetProperty("reasons").EnumerateArray().Single().GetString().ShouldBe("closed: superseded by the author");
        var gateNode = detail.GetProperty("nodes").EnumerateArray().Single(node => node.GetProperty("nodeId").GetString() == "human-review");
        gateNode.GetProperty("status").GetString().ShouldBe("Skipped");

        using var repeated = await client.PostAsJsonAsync(closeUri, request with { reason = "another reason" }, ct);
        repeated.StatusCode.ShouldBe(HttpStatusCode.OK);
        var repeatedDetail = await repeated.Content.ReadFromJsonAsync<JsonElement>(ct);
        repeatedDetail.GetProperty("closure").ToString().ShouldBe(closure.ToString());
        repeatedDetail.GetProperty("concurrencyToken").GetUInt32().ShouldBe(detail.GetProperty("concurrencyToken").GetUInt32());

        var replacement = await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct);
        Id(replacement).ShouldNotBe(Id(created));
        await AssertStoredRunsAsync(number, 2, ct);
    }

    [Test]
    public async Task Reviewer_progress_obeys_close_lock_order(CancellationToken ct)
    {
        const int number = 209677;
        using var client = OpenPullRequest(number);
        var created = await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct);
        var runId = Id(created);
        var nodeId = Guid.NewGuid();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var run = await db.ReviewRuns.Include(r => r.Subject).Include(r => r.Iterations).SingleAsync(r => r.Id == runId, ct);
        var node = new ReviewNodeExecution
        {
            Id = nodeId, RunId = runId, NodeId = "reviewer", Kind = ReviewNodeKind.Agent,
            ItemKey = "concurrency", Iteration = 1, Sequence = 2, Status = ReviewNodeStatus.Running,
        };
        db.ReviewNodeExecutions.Add(node);
        await db.SaveChangesAsync(ct);
        await db.Database.OpenConnectionAsync(ct);
        var progressPid = ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
        var walk = new ReviewWalk(scope.ServiceProvider, db, run, run.Iterations.Single(),
            scope.ServiceProvider.GetRequiredService<ReviewWorkflowService>().Default, TimeProvider.System);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        var stop = budget.Token;
        await using var close = new NpgsqlConnection(db.Database.GetConnectionString());
        await close.OpenAsync(stop);
        await using var tx = await close.BeginTransactionAsync(stop);
        await using var runLock = new NpgsqlCommand("""
            SET LOCAL deadlock_timeout = '50ms';
            SELECT 1 FROM "ReviewRuns" WHERE "Id" = @id FOR NO KEY UPDATE;
            """, close, tx);
        runLock.Parameters.AddWithValue("id", runId);
        await runLock.ExecuteNonQueryAsync(stop);

        node.Status = ReviewNodeStatus.Waiting;
        var progress = ReviewReviewSteps.SaveReviewerProgressAsync(walk, stop);
        try
        {
            // Start the other half of Close only once the production progress save is waiting
            // for this transaction's run lock. Before the fix progress already owns the node.
            await using var blocked = new NpgsqlCommand("SELECT pg_backend_pid() = ANY(pg_blocking_pids(@waiter))", close, tx);
            blocked.Parameters.AddWithValue("waiter", progressPid);
            while (!(bool)(await blocked.ExecuteScalarAsync(stop))!)
            {
                if (progress.IsCompleted)
                {
                    await progress;
                    throw new InvalidOperationException("Progress completed without waiting for the held run lock.");
                }
                await Task.Delay(20, stop);
            }
            await using var nodeWrite = new NpgsqlCommand("""
                UPDATE "ReviewNodeExecutions" SET "Summary" = 'close-side write' WHERE "Id" = @id
                """, close, tx);
            nodeWrite.Parameters.AddWithValue("id", nodeId);
            (await nodeWrite.ExecuteNonQueryAsync(stop)).ShouldBe(1);
        }
        finally
        {
            await tx.RollbackAsync(CancellationToken.None);
            await progress;
        }

        (await db.ReviewNodeExecutions.AsNoTracking().SingleAsync(n => n.Id == nodeId, ct)).Status.ShouldBe(ReviewNodeStatus.Waiting);
    }

    [Test]
    public async Task Parallel_intakes_save_one_run_and_return_one_created_response(CancellationToken ct)
    {
        const int number = 209640;
        factory.Race.Arm(number);
        using var client = OpenPullRequest(number);

        var first = client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = Repo, prNumber = number }, ct);
        var second = client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = Repo, prNumber = number }, ct);
        var responses = await Task.WhenAll(first, second);
        using var left = responses[0];
        using var right = responses[1];

        responses.Select(r => r.StatusCode).Order().ShouldBe(new[] { HttpStatusCode.OK, HttpStatusCode.Created });
        Id(await left.Content.ReadFromJsonAsync<JsonElement>(ct)).ShouldBe(Id(await right.Content.ReadFromJsonAsync<JsonElement>(ct)));
        await AssertStoredRunsAsync(number, 1, ct);
    }

    [Test]
    public async Task Repo_case_and_pull_request_URL_resolve_to_the_same_run(CancellationToken ct)
    {
        const int number = 209650;
        using var client = OpenPullRequest(number);
        var created = await IntakeAsync(client, " Acme/Widgets ", number, HttpStatusCode.Created, ct);
        var byRepo = await IntakeAsync(client, Repo, number, HttpStatusCode.OK, ct);
        Id(byRepo).ShouldBe(Id(created));
        var byUrl = await IntakeAsync(client, $"https://GitHub.com/ACME/widgets/pull/{number}?tab=files", null, HttpStatusCode.OK, ct);
        Id(byUrl).ShouldBe(Id(created));
        var byPath = await IntakeAsync(client, $"ACME/widgets/{number}", null, HttpStatusCode.OK, ct);
        Id(byPath).ShouldBe(Id(created));

        using var mismatch = await client.PostAsJsonAsync("/api/review-runs",
            new { host = "GitHub", repo = $"https://github.com/acme/widgets/pull/{number}", prNumber = number + 1 }, ct);
        mismatch.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        await AssertStoredRunsAsync(number, 1, ct);
    }

    [Test]
    public async Task Repository_rename_preserves_the_open_run(CancellationToken ct)
    {
        const int number = 209660;
        using var client = OpenPullRequest(number);
        var original = await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct);

        var renamed = await IntakeAsync(client, "transferred/widgets", number, HttpStatusCode.OK, ct);

        Id(renamed).ShouldBe(Id(original));
        await AssertStoredRunsAsync(number, 1, ct);
    }

    [Test]
    public async Task Reused_slug_creates_a_run_for_the_new_repository(CancellationToken ct)
    {
        const int number = 209661;
        using var client = OpenPullRequest(number);
        var original = await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct);
        factory.Host.Pr(number).RepositoryId = 9876543210;

        var replacement = await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct);

        Id(replacement).ShouldNotBe(Id(original));
    }

    [Test]
    public async Task Rebinding_a_slug_to_another_GitHub_authority_keeps_runs_separate(CancellationToken ct)
    {
        const int number = 209662;
        const string repo = "acme/enterprise";
        using var client = OpenPullRequest(number);
        var original = await IntakeAsync(client, repo, number, HttpStatusCode.Created, ct);
        var options = factory.Services.GetRequiredService<IOptions<ReviewCodeHostSettings>>().Value;
        options.Hosts["intake-test-enterprise"].BaseUrl = "https://second.example/api/v3/";

        var replacement = await IntakeAsync(client, repo, number, HttpStatusCode.Created, ct);

        Id(replacement).ShouldNotBe(Id(original));
    }

    [Test]
    public async Task Demo_does_not_reserve_a_real_PR_slot(CancellationToken ct)
    {
        const int number = 812;
        using var client = OpenPullRequest(number);
        using var demo = await client.PostAsync("/api/review-runs/demo", null, ct);
        demo.StatusCode.ShouldBe(HttpStatusCode.OK);
        var examples = (await demo.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("items");
        var sample = examples.EnumerateArray().Single(example =>
            example.GetProperty("subject").GetProperty("repo").GetString() == "acme/orders-service"
            && example.GetProperty("subject").GetProperty("prNumber").GetInt32() == number);

        var real = await IntakeAsync(client, "acme/orders-service", number, HttpStatusCode.Created, ct);

        Id(real).ShouldNotBe(Id(sample));
    }

    [Test]
    public async Task Manual_intake_through_new_owner_reuses_the_open_legacy_run(CancellationToken ct)
    {
        const int number = 209684;
        using var client = OpenPullRequest(number);
        var legacy = Id(await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct));
        await MarkLegacyAsync(legacy, Repo, 1234, ct);

        var existing = await IntakeAsync(client, TransferredRepo, number, HttpStatusCode.OK, ct);

        Id(existing).ShouldBe(legacy);
        existing.GetProperty("existing").GetBoolean().ShouldBeTrue();
        existing.GetProperty("subject").GetProperty("repo").GetString().ShouldBe(TransferredRepo);
        await AssertStoredRunsAsync(number, 1, ct);
        await AssertRepositoryIdAsync(legacy, 1234, ct);
    }

    [Test]
    public async Task Polling_through_new_owner_reuses_the_open_legacy_run(CancellationToken ct)
    {
        const int number = 209694;
        using var client = OpenPullRequest(number);
        factory.Host.Pr(number).RepositoryId = number;
        var legacy = Id(await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct));
        await MarkLegacyAsync(legacy, Repo, number, ct);
        factory.Host.RepositoryIdForTarget = _ => number;
        try
        {
            var pass = await PollRepoAsync(TransferredRepo, ct, number);
            pass.Error.ShouldBeNull();
            (pass.RunsStarted, pass.RunsRefreshed).ShouldBe((0, 0));
            await AssertStoredRunsAsync(number, 1, ct);
            await AssertRepositoryIdAsync(legacy, number, ct);
        }
        finally
        {
            factory.Host.RepositoryIdForTarget = null;
        }
    }

    [Test]
    public async Task Automatic_polling_does_not_restart_closed_history_after_repository_transfer(CancellationToken ct)
    {
        const int number = 209720;
        using var client = OpenPullRequest(number);
        factory.Host.Pr(number).RepositoryId = number;
        var runId = Id(await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct));
        await MarkLegacyAsync(runId, Repo, number, ct);
        await CloseCurrentAsync(client, runId, ct);
        factory.Host.RepositoryIdForTarget = _ => number;
        try
        {
            var pass = await PollRepoAsync(TransferredRepo, ct, number);

            (pass.RunsStarted, pass.RunsRefreshed).ShouldBe((0, 0));
            pass.Error.ShouldBeNull();
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var stored = await db.ReviewRuns.Where(r => r.GitHubPrNumber == number).SingleAsync(ct);
            (stored.Id, stored.Status, stored.GitHubRepo, stored.GitHubRepositoryId)
                .ShouldBe((runId, ReviewRunStatus.Closed, Repo, (long?)number));

            factory.Host.Comment(number, "209720", "maintainer", "OWNER", "/antiphon review");
            var commanded = await PollRepoAsync(TransferredRepo, ct, number);
            (commanded.RunsStarted, commanded.CommandsHandled).ShouldBe((0, 1));
            commanded.Error.ShouldBeNull();
            var pr = factory.Host.Pr(number);
            pr.Read(p => (p.Reactions.Count, p.ConversationReplies.Count)).ShouldBe((0, 0));
            (await db.ReviewRuns.CountAsync(r => r.GitHubPrNumber == number, ct)).ShouldBe(1);
        }
        finally
        {
            factory.Host.RepositoryIdForTarget = null;
        }
    }

    [Test]
    public async Task Proven_historical_identity_for_a_different_repository_does_not_block_intake(CancellationToken ct)
    {
        const int number = 209685;
        using var client = OpenPullRequest(number);
        var legacy = Id(await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct));
        await MarkLegacyAsync(legacy, Repo, 1234, ct);
        factory.Host.RepositoryIdForTarget = target => target.Repo == Repo ? 1234 : 24685;
        try
        {
            var created = await IntakeAsync(client, TransferredRepo, number, HttpStatusCode.Created, ct);
            Id(created).ShouldNotBe(legacy);
            await AssertRepositoryIdAsync(Id(created), 24685, ct);
            await AssertRepositoryIdAsync(legacy, 1234, ct);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var previous = await db.ReviewRuns.Include(r => r.Subject).SingleAsync(r => r.Id == legacy, ct);
            previous.GitHubRepo.ShouldBe(Repo);
            previous.Subject.Repo.ShouldBe(Repo);
            previous.Status.ShouldBe(ReviewRunStatus.Queued);
        }
        finally
        {
            factory.Host.RepositoryIdForTarget = null;
        }
    }

    [Test]
    [Arguments(209695, false)]
    [Arguments(209696, true)]
    public async Task Reclaimed_slug_holds_intake_without_changing_the_legacy_run(int number, bool hasRecordedId, CancellationToken ct)
    {
        const long originalRepositoryId = 1234;
        const long occupantRepositoryId = 24695;
        using var client = OpenPullRequest(number);
        var legacy = Id(await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct));
        var recordedId = hasRecordedId ? originalRepositoryId : (long?)null;
        await MarkLegacyAsync(legacy, Repo, recordedId, ct);
        var before = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{legacy:D}", ct);

        var lookups = new List<string>();
        factory.Host.RepositoryLookup = (target, _) =>
        {
            lookups.Add(target.Repo);
            return Task.FromResult(occupantRepositoryId);
        };
        try
        {
            var refusal = await IntakeAsync(client, TransferredRepo, number, HttpStatusCode.Conflict, ct);
            AssertLegacyConflict(refusal, legacy);
            lookups.ShouldBe([Repo]);

            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var stored = await db.ReviewRuns.Include(r => r.Subject).SingleAsync(r => r.GitHubPrNumber == number, ct);
            stored.Id.ShouldBe(legacy);
            stored.Status.ShouldBe(ReviewRunStatus.Queued);
            stored.GitHubRepositoryId.ShouldBe(recordedId);
            stored.GitHubRepo.ShouldBe(Repo);
            stored.Subject.Repo.ShouldBe(Repo);
            stored.Subject.Url.ShouldBe(before.GetProperty("subject").GetProperty("url").GetString());
            stored.ConcurrencyToken.ShouldBe(before.GetProperty("concurrencyToken").GetUInt32());
        }
        finally
        {
            factory.Host.RepositoryLookup = null;
        }
    }

    [Test]
    public async Task Reclaimed_slug_lookup_matching_the_recorded_id_allows_reuse_after_rename(CancellationToken ct)
    {
        const int number = 209697;
        const long repositoryId = 1234;
        using var client = OpenPullRequest(number);
        var legacy = Id(await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct));
        await MarkLegacyAsync(legacy, Repo, repositoryId, ct);

        var lookups = new List<string>();
        factory.Host.RepositoryLookup = (target, _) =>
        {
            lookups.Add(target.Repo);
            return Task.FromResult(repositoryId);
        };
        try
        {
            var existing = await IntakeAsync(client, TransferredRepo, number, HttpStatusCode.OK, ct);
            Id(existing).ShouldBe(legacy);
            existing.GetProperty("existing").GetBoolean().ShouldBeTrue();
            lookups.ShouldBe([Repo]);

            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var stored = await db.ReviewRuns.Include(r => r.Subject).SingleAsync(r => r.GitHubPrNumber == number, ct);
            stored.Id.ShouldBe(legacy);
            stored.GitHubRepositoryId.ShouldBe(repositoryId);
            stored.GitHubRepo.ShouldBeNull();
            stored.Subject.Repo.ShouldBe(TransferredRepo);
        }
        finally
        {
            factory.Host.RepositoryLookup = null;
        }
    }

    [Test]
    public async Task Unavailable_historical_slug_holds_intake_and_polling_through_the_new_owner(CancellationToken ct)
    {
        const int number = 209686;
        using var client = OpenPullRequest(number);
        var legacy = Id(await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct));
        await MarkLegacyAsync(legacy, Repo, ct);
        factory.Host.RepositoryIdForTarget = _ => 24686;
        factory.Host.RepositoryLookup = (target, _) => target.Repo == Repo
            ? throw new CodeHostException(CodeHostFailureKind.Unavailable, "Historical repository lookup unavailable.")
            : Task.FromResult(24686L);
        try
        {
            var refusal = await IntakeAsync(client, TransferredRepo, number, HttpStatusCode.Conflict, ct);
            AssertLegacyConflict(refusal, legacy);

            var pass = await PollRepoAsync(TransferredRepo, ct, number);
            (pass.RunsStarted, pass.RunsRefreshed).ShouldBe((0, 0));
            pass.Error.ShouldNotBeNull().ShouldContain("legacy_review_run_open");
            await AssertOnlyLegacyRunAsync(number, legacy, ct);
        }
        finally
        {
            factory.Host.RepositoryLookup = null;
            factory.Host.RepositoryIdForTarget = null;
        }
    }

    [Test]
    public async Task Two_renamed_intakes_waiting_on_history_survive_a_concurrent_operator_close(CancellationToken ct)
    {
        const int number = 209687;
        using var client = OpenPullRequest(number);
        var legacy = Id(await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct));
        await MarkLegacyAsync(legacy, Repo, ct);
        var bothLooking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lookups = 0;
        factory.Host.RepositoryLookup = async (target, token) =>
        {
            target.Repo.ShouldBe(Repo);
            if (Interlocked.Increment(ref lookups) == 2)
                bothLooking.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            return 1234;
        };
        var request = new { host = "GitHub", repo = TransferredRepo, prNumber = number };
        factory.Race.Arm(number);
        var first = client.PostAsJsonAsync("/api/review-runs", request, ct);
        var second = client.PostAsJsonAsync("/api/review-runs", request, ct);
        try
        {
            await bothLooking.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            await CloseCurrentAsync(client, legacy, ct);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(first, second);
            factory.Host.RepositoryLookup = null;
        }

        using var firstResponse = await first;
        using var secondResponse = await second;
        new[] { firstResponse.StatusCode, secondResponse.StatusCode }.ShouldBe([HttpStatusCode.OK, HttpStatusCode.Created], ignoreOrder: true);
        var current = Id(await firstResponse.Content.ReadFromJsonAsync<JsonElement>(ct));
        Id(await secondResponse.Content.ReadFromJsonAsync<JsonElement>(ct)).ShouldBe(current);
        current.ShouldNotBe(legacy);
        lookups.ShouldBe(2);
        await AssertStoredRunsAsync(number, 2, ct);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var closed = await db.ReviewRuns.SingleAsync(r => r.Id == legacy, ct);
        closed.Status.ShouldBe(ReviewRunStatus.Closed);
        closed.GitHubRepositoryId.ShouldBeNull();
    }

    private async Task AssertRepositoryIdAsync(Guid id, long repositoryId, CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.ReviewRuns.Where(r => r.Id == id).Select(r => r.GitHubRepositoryId).SingleAsync(ct)).ShouldBe(repositoryId);
    }

    [Test]
    public async Task Open_legacy_slug_holds_manual_intake_even_after_slug_reuse(CancellationToken ct)
    {
        const int number = 209667;
        using var client = OpenPullRequest(number);
        var legacy = Id(await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct));
        await MarkLegacyAsync(legacy, Repo, ct);
        factory.Host.Pr(number).RepositoryId = 9876543210;

        var refusal = await IntakeAsync(client, "ACME/WIDGETS", number, HttpStatusCode.Conflict, ct);

        AssertLegacyConflict(refusal, legacy);
        await AssertOnlyLegacyRunAsync(number, legacy, ct);
    }

    [Test]
    public async Task Open_legacy_slug_holds_both_parallel_intakes(CancellationToken ct)
    {
        const int number = 209681;
        using var client = OpenPullRequest(number);
        var legacy = Id(await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct));
        await MarkLegacyAsync(legacy, Repo, ct);

        var refusals = await Task.WhenAll(
            IntakeAsync(client, Repo, number, HttpStatusCode.Conflict, ct),
            IntakeAsync(client, Repo, number, HttpStatusCode.Conflict, ct));

        foreach (var refusal in refusals)
            AssertLegacyConflict(refusal, legacy);
        await AssertOnlyLegacyRunAsync(number, legacy, ct);
    }

    [Test]
    public async Task Open_legacy_slug_holds_trusted_comment_intake_without_GitHub_writes(CancellationToken ct)
    {
        const int number = 209682;
        using var client = OpenPullRequest(number);
        var legacy = Id(await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct));
        await MarkLegacyAsync(legacy, Repo, ct);
        factory.Host.Comment(number, "209682", "maintainer", "OWNER", "/antiphon review");

        factory.Host.IncludedPollPullRequests = new HashSet<int> { number };
        factory.Host.RepositoryIdForTarget = _ => number;
        try
        {
            using var response = await client.PostAsync("/api/review-polling/poll", null, ct);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            var polling = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            var pass = polling.GetProperty("lastPass").GetProperty("repos").EnumerateArray().Single();
            var error = pass.GetProperty("error").GetString().ShouldNotBeNull();
            error.ShouldContain("legacy_review_run_open");
            error.ShouldContain(legacy.ToString("D"));
            error.ShouldContain($"/api/review-runs/{legacy:D}/close");
            (pass.GetProperty("runsStarted").GetInt32(), pass.GetProperty("runsRefreshed").GetInt32()).ShouldBe((0, 0));
        }
        finally
        {
            factory.Host.IncludedPollPullRequests = null;
            factory.Host.RepositoryIdForTarget = null;
        }

        var pr = factory.Host.Pr(number);
        pr.Read(p => p.ConversationReplies.Count + p.Reactions.Count + p.Reviews.Count + p.Statuses.Count).ShouldBe(0);
        await AssertOnlyLegacyRunAsync(number, legacy, ct);
    }

    [Test]
    [Arguments("review", 209688)]
    [Arguments("recheck", 209689)]
    public async Task Trusted_commands_through_the_new_owner_hold_instead_of_writing(string verb, int number, CancellationToken ct)
    {
        using var client = OpenPullRequest(number);
        factory.Host.Pr(number).RepositoryId = number;
        var legacy = Id(await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct));
        await MarkLegacyAsync(legacy, Repo, number, ct);
        factory.Host.Comment(number, number.ToString(), "maintainer", "OWNER", $"/antiphon {verb}");
        factory.Host.RepositoryIdForTarget = _ => number;
        try
        {
            var pass = await PollRepoAsync(TransferredRepo, ct, number);
            (pass.RunsStarted, pass.RunsRefreshed, pass.CommandsHandled).ShouldBe((0, 0, 1));
            pass.Error.ShouldNotBeNull().ShouldContain("legacy_review_run_open");
            await AssertStoredRunsAsync(number, 1, ct);
            await AssertRepositoryIdAsync(legacy, number, ct);
            var pr = factory.Host.Pr(number);
            pr.Read(p => p.ConversationReplies.Count + p.Reactions.Count + p.Reviews.Count + p.Statuses.Count).ShouldBe(0);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.AgentTasks.AnyAsync(t => t.ReviewerRunId == legacy, ct)).ShouldBeFalse();
            (await db.ReviewIterations.CountAsync(i => i.RunId == legacy, ct)).ShouldBe(1);
        }
        finally
        {
            factory.Host.RepositoryIdForTarget = null;
        }
    }

    [Test]
    public async Task Verified_open_run_is_reused_even_when_a_legacy_slug_is_open(CancellationToken ct)
    {
        const int number = 209683;
        using var client = OpenPullRequest(number);
        var pr = factory.Host.Pr(number);
        var verifiedRepositoryId = pr.RepositoryId;
        var verified = Id(await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct));
        pr.RepositoryId = 24677;
        var legacy = Id(await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct));
        await MarkLegacyAsync(legacy, Repo, ct);
        pr.RepositoryId = verifiedRepositoryId;

        var existing = await IntakeAsync(client, Repo, number, HttpStatusCode.OK, ct);

        Id(existing).ShouldBe(verified);
        existing.GetProperty("existing").GetBoolean().ShouldBeTrue();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.ReviewRuns.CountAsync(r => r.GitHubPrNumber == number && r.Status != ReviewRunStatus.Closed, ct)).ShouldBe(2);
    }

    private Task MarkLegacyAsync(Guid id, string repo, CancellationToken ct) => MarkLegacyAsync(id, repo, null, ct);

    private async Task MarkLegacyAsync(Guid id, string repo, long? recordedId, CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var changed = await db.ReviewRuns.Where(r => r.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.GitHubRepositoryId, recordedId)
            .SetProperty(r => r.GitHubRepo, repo), ct);
        changed.ShouldBe(1);
    }

    private static void AssertLegacyConflict(JsonElement refusal, Guid legacy)
    {
        refusal.GetProperty("code").GetString().ShouldBe("legacy_review_run_open");
        refusal.GetProperty("legacyRunId").GetGuid().ShouldBe(legacy);
        refusal.GetProperty("detail").GetString().ShouldNotBeNull().ShouldContain($"/api/review-runs/{legacy:D}/close");
    }

    private async Task AssertOnlyLegacyRunAsync(int number, Guid id, CancellationToken ct)
    {
        await AssertStoredRunsAsync(number, 1, ct);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var run = await db.ReviewRuns.SingleAsync(r => r.GitHubPrNumber == number, ct);
        run.Id.ShouldBe(id);
        run.GitHubRepositoryId.ShouldBeNull();
        (await db.AgentTasks.AnyAsync(t => t.ReviewerRunId == id, ct)).ShouldBeFalse();
    }

    [Test]
    public async Task Close_during_merge_retry_refuses_the_second_write(CancellationToken ct)
    {
        const int number = 209663;
        using var client = OpenPullRequest(number);
        var created = await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct);
        var id = Id(created);

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<AppDbContext>();
        var run = await db.ReviewRuns.Include(r => r.Subject).Include(r => r.Iterations).SingleAsync(r => r.Id == id, ct);
        var walk = new ReviewWalk(services, db, run, run.Iterations.Single(),
            services.GetRequiredService<ReviewWorkflowService>().Default, TimeProvider.System);
        var merge = services.GetRequiredService<GitHubCodeHost>().MergeAsync(walk.Binding.Target, run.Subject.HeadSha, "squash", ct);
        await factory.MergeHandler.FirstAttempt.Task.WaitAsync(ct);
        using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close",
            new { concurrencyToken = created.GetProperty("concurrencyToken").GetUInt32(), reason = "author withdrew approval" }, ct);
        closed.StatusCode.ShouldBe(HttpStatusCode.OK, await closed.Content.ReadAsStringAsync(ct));

        // The first HTTP response was 405. Any second PUT would succeed on this code host.
        (await Should.ThrowAsync<CodeHostException>(async () => await merge)).Kind.ShouldBe(CodeHostFailureKind.Rejected);
        factory.MergeHandler.Writes.ShouldBe(1);
    }

    [Test]
    [Arguments(209664, "busy")]
    [Arguments(209665, "eligible")]
    [Arguments(209666, "enqueue-failed")]
    public async Task Close_before_executor_records_task_handle_reconciles_the_real_queue(int number, string recipient,
        CancellationToken ct)
    {
        using var client = OpenPullRequest(number);
        var created = await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct);
        var runId = Id(created);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var nodeId = Guid.NewGuid();
        db.ReviewNodeExecutions.Add(new ReviewNodeExecution
        {
            Id = nodeId, RunId = runId, NodeId = "reviewer", Kind = ReviewNodeKind.Agent,
            ItemKey = "concurrency", Iteration = 1, Sequence = 2, Status = ReviewNodeStatus.Running,
        });
        await db.SaveChangesAsync(ct);

        var connection = db.Database.GetConnectionString()!;
        var queueOptions = new BridgeQueueHarness.HarnessOptions
        {
            ClaudeDialogObservation = true, ConnectionString = connection, PreserveDatabaseOnDispose = true,
        };
        Guid taskId;
        DispatchBriefEnsureRequest request;
        Guid sessionId;
        Guid agentId;
        await using (var harness = await BridgeQueueHarness.CreateAsync(queueOptions))
        {
            sessionId = harness.SessionId;
            agentId = harness.AgentId;
            var tasks = scope.ServiceProvider.GetRequiredService<IReviewTaskGateway>();
            var goal = $"Review acme/widgets PR #{number} for the Antiphon review engine (run {runId:D}, iteration 1, round 1, reviewer group concurrency, attempt 1).";
            var create = new CreateAgentTaskRequest(Goal: goal, Title: "Close race reviewer",
                Kind: AgentTaskKind.Worker, Role: AgentTaskRole.Review, Workspace: WorkspaceMode.ReadOnly,
                WorkingDirectory: harness.TempRoot, CommitOnSettle: "Never", AgentKind: AgentKind.ClaudeCode,
                ModelLevel: AgentModelLevel.High);
            var link = new ReviewerTaskLink(runId, nodeId, 1, TimeSpan.FromMinutes(90));
            taskId = await tasks.CreateReviewerAsync(create, null, harness.TempRoot, link, ct);
            (await tasks.CreateReviewerAsync(create, null, harness.TempRoot, link, ct)).ShouldBe(taskId);
            var when = DateTime.UtcNow;
            var sessionStarted = await db.AgentSessions.Where(s => s.Id == sessionId).Select(s => s.StartedAt).SingleAsync(ct);
            var claimed = await db.AgentTasks.Where(t => t.Id == taskId).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.Status, AgentTaskStatus.Dispatched).SetProperty(t => t.DispatchedAt, when)
                .SetProperty(t => t.AgentId, agentId).SetProperty(t => t.AgentSessionId, sessionId), ct);
            claimed.ShouldBe(1);
            var attempt = await db.AgentTasks.Where(t => t.Id == taskId).Select(t => t.Attempt).SingleAsync(ct);
            request = new DispatchBriefEnsureRequest(taskId, attempt, sessionId, when, sessionStarted);

            if (recipient == "busy")
                await harness.MarkWorkingAsync();

            if (recipient == "enqueue-failed")
            {
                harness.Queue.BeforeDispatchBriefRowLock = _ => throw new IOException("injected before queue insert");
                await Should.ThrowAsync<IOException>(() => harness.Queue.EnsureDispatchBriefAsync(request, ct));
            }
            else
            {
                (await harness.Queue.EnsureDispatchBriefAsync(request, ct)).Inserted.ShouldBeTrue();
            }
            if (recipient == "eligible")
            {
                await harness.Queue.FlushSessionAsync(sessionId, ct);
                var delivered = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.ExecutionTaskId == taskId, ct);
                delivered.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
                var prompt = await db.TranscriptEntries.AsNoTracking()
                    .Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.UserPrompt).Select(t => t.Text).SingleAsync(ct);
                PromptSubmissionMatch.IsCompleteIn(delivered.Body, prompt!).ShouldBeTrue();
                await db.AgentTasks.Where(t => t.Id == taskId).ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, AgentTaskStatus.Blocked), ct);
            }
            else
                harness.Adapter.SubmittedBodies.ShouldBeEmpty();

            // The dispatch has a task id. The executor has not copied that id into OutputJson.
            (await db.ReviewNodeExecutions.AsNoTracking().SingleAsync(n => n.Id == nodeId, ct)).OutputJson.ShouldBeNull();
            using var closed = await client.PostAsJsonAsync($"/api/review-runs/{runId}/close",
                new { concurrencyToken = created.GetProperty("concurrencyToken").GetUInt32(), reason = "stop this reviewer" }, ct);
            closed.StatusCode.ShouldBe(HttpStatusCode.OK, await closed.Content.ReadAsStringAsync(ct));
            (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId, ct)).Status.ShouldBe(AgentTaskStatus.Canceled);
            factory.ReviewerStopper.Killed.ShouldContain(sessionId);
        }

        // A fresh queue process can try the same lost enqueue; the terminal task is durable.
        await using var restarted = await BridgeQueueHarness.CreateAsync(queueOptions with { AttachSessionId = sessionId, AttachAgentId = agentId });
        (await restarted.Queue.EnsureDispatchBriefAsync(request, ct)).Inserted.ShouldBeFalse();
        await restarted.Queue.FlushSessionAsync(sessionId, ct);
        restarted.Adapter.SubmittedBodies.ShouldBeEmpty();
        var rows = await db.SessionQueuedMessages.AsNoTracking().Where(m => m.ExecutionTaskId == taskId).ToListAsync(ct);
        if (recipient == "enqueue-failed")
            rows.ShouldBeEmpty();
        else
            rows.ShouldHaveSingleItem().Status.ShouldBe(recipient == "busy" ? QueuedMessageStatus.Canceled : QueuedMessageStatus.Sent);
    }

    [Test]
    [Arguments(209668, false)]
    [Arguments(209669, true)]
    public async Task Reconciliation_recovers_closed_or_timed_out_reviewers_without_the_executor(int number, bool closed,
        CancellationToken ct)
    {
        using var client = OpenPullRequest(number);
        var created = await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct);
        var runId = Id(created);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var nodeId = Guid.NewGuid();
        db.ReviewNodeExecutions.Add(new ReviewNodeExecution
        {
            Id = nodeId, RunId = runId, NodeId = "reviewer", Kind = ReviewNodeKind.Agent,
            ItemKey = "correctness", Iteration = 1, Sequence = 2, Status = ReviewNodeStatus.Running,
        });
        await db.SaveChangesAsync(ct);

        var directory = Path.GetDirectoryName(factory.OperatorTokenPath)!;
        var gateway = scope.ServiceProvider.GetRequiredService<IReviewTaskGateway>();
        var request = new CreateAgentTaskRequest("Hold this read-only review", Role: AgentTaskRole.Review,
            Workspace: WorkspaceMode.ReadOnly, WorkingDirectory: directory, CommitOnSettle: "Never");
        var link = new ReviewerTaskLink(runId, nodeId, 1, TimeSpan.FromMinutes(90));
        var taskId = await gateway.CreateReviewerAsync(request, null, directory, link, ct);
        if (closed)
        {
            // The process went away after its close commit, before it could cancel the task.
            await db.ReviewRuns.Where(r => r.Id == runId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ReviewRunStatus.Closed), ct);
            await Should.ThrowAsync<Antiphon.Server.Application.Exceptions.ConflictException>(() =>
                gateway.CreateReviewerAsync(request, null, directory, link with { Attempt = 2 }, ct));
        }
        else
        {
            await db.AgentTasks.Where(t => t.Id == taskId).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.Status, AgentTaskStatus.Blocked)
                .SetProperty(t => t.ExecutionDeadlineAt, DateTime.UtcNow.AddMinutes(-1)), ct);
        }

        var reconciler = new ReviewReviewerReconciler(factory.Services.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System, factory.Services.GetRequiredService<IOptions<ReviewAgentSettings>>(),
            NullLogger<ReviewReviewerReconciler>.Instance);
        await reconciler.ReconcileAsync(null, ct);

        var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId, ct);
        task.Status.ShouldBe(AgentTaskStatus.Canceled);
        task.FailureReason!.ShouldContain(closed ? "was closed" : "timed this reviewer out");
        (await db.AgentTasks.CountAsync(t => t.ReviewerRunId == runId, ct)).ShouldBe(1);
    }

    [Test]
    [Arguments(209675, true)]
    [Arguments(209676, false)]
    public async Task Dispatch_brief_buffered_at_restart_submits_only_while_the_run_is_open(int number, bool close, CancellationToken ct)
    {
        using var client = OpenPullRequest(number);
        var created = await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct);
        var runId = Id(created);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var reviewer = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = runId, NodeId = "reviewer", Kind = ReviewNodeKind.Agent,
            ItemKey = "concurrency", Iteration = 1, Sequence = 2, Status = ReviewNodeStatus.Running,
        };
        db.ReviewNodeExecutions.Add(reviewer);
        await db.SaveChangesAsync(ct);

        var connection = db.Database.GetConnectionString()!;
        var settings = new DelegationSettings { MaxConcurrentTasks = 16 };
        var launch = new BufferedBriefLaunch();
        var recipient = new FakeAgentProtocolAdapter { ReadyResult = true };
        var options = new BridgeQueueHarness.HarnessOptions
        {
            ConnectionString = connection, PreserveDatabaseOnDispose = true,
            AlwaysOn = false, ClaudeDialogObservation = true, Delegation = settings,
        };
        Guid taskId;
        string body;
        await using (var server = await BridgeQueueHarness.CreateAsync(options with
        {
            ConfigureServices = services =>
            {
                services.AddSingleton<IAgentProtocolAdapterFactory>(new BufferedBriefAdapterFactory(recipient));
                services.AddSingleton<IAgentTaskLaunchSink>(launch);
                services.AddSingleton<IDelegateSessionStopper, RecordingSessionStopper>();
                services.AddSingleton<DelegationWorkspaceResolver>();
                services.AddDelegationWorktreeGraph();
                services.AddScoped<AgentTaskService>();
                services.AddScoped<AgentTaskDispatcher>();
                services.AddSingleton<IOptionsMonitor<AgentRegistrySettings>>(
                    new BridgeQueueHarness.OptionsMonitorStub<AgentRegistrySettings>(new AgentRegistrySettings
                    {
                        DefaultDefinition = "claude",
                        Definitions = { ["claude"] = new AgentDefinition
                        {
                            Kind = "ClaudeCode", Exe = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
                        } },
                    }));
            },
        }))
        {
            settings.AllowedRoots = [server.TempRoot];
            var directory = Directory.CreateDirectory(Path.Combine(server.TempRoot, "reviewer")).FullName;
            var agentId = Guid.NewGuid();
            var board = await db.Agents.Where(a => a.Id == server.AgentId).Select(a => a.BoardId).SingleAsync(ct);
            db.Agents.Add(new Agent
            {
                Id = agentId, BoardId = board, Name = "Buffered reviewer", Slug = $"buffered-{number}",
                Kind = AgentKind.ClaudeCode, WorkingDirectory = directory, AlwaysOn = false,
            });
            await db.SaveChangesAsync(ct);
            var gateway = scope.ServiceProvider.GetRequiredService<IReviewTaskGateway>();
            taskId = await gateway.CreateReviewerAsync(new CreateAgentTaskRequest(
                Goal: $"Review the pinned change for run {runId:D}.\nCheck the close boundary.",
                Title: "Buffered review brief", Role: AgentTaskRole.Review, AgentKind: AgentKind.ClaudeCode,
                Workspace: WorkspaceMode.ReadOnly, WorkingDirectory: directory, AgentId: agentId,
                CommitOnSettle: "Never"),
                null, directory, new ReviewerTaskLink(runId, reviewer.Id, 1, TimeSpan.FromMinutes(90)), ct);

            await using var dispatch = server.Provider.CreateAsyncScope();
            await dispatch.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().TickAsync(ct);
            launch.Calls.ShouldBe(1);
            var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId, ct);
            task.Status.ShouldBe(AgentTaskStatus.Dispatched);
            task.AgentSessionId.ShouldBe(launch.SessionId);

            recipient.RegisterOnStart = server.Runtime;
            recipient.BeforeInput = (input, _) => input == "\r"
                ? throw new InputDeliveryUncertainException(launch.SessionId) : Task.CompletedTask;
            await recipient.EnableClaudeDialogObservationAsync(connection, launch.SessionId);
            await dispatch.ServiceProvider.GetRequiredService<AgentSessionService>()
                .ResumeInterruptedLaunchAsync(launch.SessionId, launch.AgentId, ct);

            var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.ExecutionTaskId == taskId, ct);
            row.Status.ShouldBe(QueuedMessageStatus.Sent);
            row.DeliveryVerdict.ShouldBeNull();
            body = row.Body;
            PromptSubmissionMatch.IsCompleteIn(body, recipient.ComposerText).ShouldBeTrue();
            recipient.SubmittedBodies.ShouldBeEmpty();
        }

        if (close)
            await CloseCurrentAsync(client, runId, ct);

        // A new queue service and runtime attach to the same recipient generation and existing draft.
        await using var restarted = await BridgeQueueHarness.CreateAsync(options with
        {
            AttachSessionId = launch.SessionId, AttachAgentId = launch.AgentId,
        });
        restarted.Adapter.PrimeComposer(recipient.ComposerText);
        await restarted.Queue.FlushSessionAsync(launch.SessionId, ct);
        await restarted.Queue.FlushSessionAsync(launch.SessionId, ct);
        var prompts = await db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == launch.SessionId && t.Kind == TranscriptKinds.UserPrompt)
            .Select(t => t.Text).ToListAsync(ct);
        var brief = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.ExecutionTaskId == taskId, ct);
        if (close)
        {
            prompts.ShouldBeEmpty("a durably closed run cannot submit its buffered brief");
            brief.Status.ShouldBe(QueuedMessageStatus.Canceled);
            restarted.Adapter.ComposerText.ShouldBeEmpty();
        }
        else
        {
            try
            {
                PromptSubmissionMatch.IsCompleteIn(body, prompts.ShouldHaveSingleItem()).ShouldBeTrue();
                brief.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
            }
            finally
            {
                // Release this case's reviewer slot before the other cases use the shared fixture.
                await CloseCurrentAsync(client, runId, ct);
            }
        }
    }

    private sealed class BufferedBriefLaunch : IAgentTaskLaunchSink
    {
        public Guid SessionId { get; private set; }
        public Guid AgentId { get; private set; }
        public int Calls { get; private set; }

        public void Enqueue(Guid sessionId, Guid agentId, DateTime acceptedGeneration, AgentLaunchSpec spec)
        {
            SessionId = sessionId;
            AgentId = agentId;
            Calls++;
        }
    }

    private sealed class BufferedBriefAdapterFactory(IAgentProtocolAdapter recipient) : IAgentProtocolAdapterFactory
    {
        public IAgentProtocolAdapter Create(AgentKind kind) => recipient;
    }

    private static async Task CloseCurrentAsync(HttpClient client, Guid id, CancellationToken ct)
    {
        var current = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}", ct);
        using var close = await client.PostAsJsonAsync($"/api/review-runs/{id}/close",
            new { concurrencyToken = current.GetProperty("concurrencyToken").GetUInt32(), reason = "maintainer closed" }, ct);
        close.StatusCode.ShouldBe(HttpStatusCode.OK, await close.Content.ReadAsStringAsync(ct));
    }

    [Test]
    public async Task Closed_history_never_acknowledges_a_command_on_a_PR_absent_from_the_open_list(CancellationToken ct)
    {
        const int number = 209721;
        using var client = OpenPullRequest(number);
        var runId = Id(await IntakeAsync(client, ClosedCommandRepo, number, HttpStatusCode.Created, ct));
        await MarkLegacyAsync(runId, ClosedCommandRepo, 1234, ct);
        await CloseCurrentAsync(client, runId, ct);
        factory.Host.Pr(number).Close();
        factory.Host.Comment(number, "209721", "maintainer", "OWNER", "/antiphon recheck");
        await using var scope = factory.Services.CreateAsyncScope();
        var github = scope.ServiceProvider.GetRequiredService<GitHubCodeHost>();
        var reactions = factory.MergeHandler.ReactionWrites;
        var replies = factory.MergeHandler.ConversationWrites;
        factory.Host.CommentReaction = github.AddCommentReactionAsync;
        factory.Host.ConversationReply = github.PostConversationCommentAsync;
        try
        {
            var pass = await PollRepoAsync(ClosedCommandRepo, ct, number);
            (pass.OpenPullRequests, pass.RunsStarted, pass.CommandsHandled).ShouldBe((0, 0, 1));
            (factory.MergeHandler.ReactionWrites - reactions, factory.MergeHandler.ConversationWrites - replies).ShouldBe((0, 0));
            pass.Error.ShouldBeNull();
        }
        finally
        {
            factory.Host.CommentReaction = null;
            factory.Host.ConversationReply = null;
        }
    }

    [Test]
    public async Task GitHub_reaction_and_reply_require_a_run_even_after_the_review_closes(CancellationToken ct)
    {
        const int number = 209722;
        using var client = OpenPullRequest(number);
        var runId = Id(await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct));
        await CloseCurrentAsync(client, runId, ct);
        await using var scope = factory.Services.CreateAsyncScope();
        var github = scope.ServiceProvider.GetRequiredService<GitHubCodeHost>();
        var target = new CodeHostTarget("github", ReviewHost.GitHub, Repo, number) { GitHubRepositoryId = 1234 };
        var reactions = factory.MergeHandler.ReactionWrites;
        var replies = factory.MergeHandler.ConversationWrites;

        var reaction = await CaptureWriteFailureAsync(() => github.AddCommentReactionAsync(target, Guid.Empty, "209722", "eyes", ct));
        var reply = await CaptureWriteFailureAsync(() => github.PostConversationCommentAsync(target, Guid.Empty, "acknowledged", ct));

        (factory.MergeHandler.ReactionWrites - reactions, factory.MergeHandler.ConversationWrites - replies).ShouldBe((0, 0));
        (reaction, reply).ShouldBe((CodeHostFailureKind.Rejected, CodeHostFailureKind.Rejected));
    }

    private static async Task<CodeHostFailureKind?> CaptureWriteFailureAsync(Func<Task> write)
    {
        try
        {
            await write();
            return null;
        }
        catch (CodeHostException ex)
        {
            return ex.Kind;
        }
    }

    [Test]
    public async Task Polling_posts_no_command_writes_when_close_wins_before_GitHub_reaction(CancellationToken ct)
    {
        const int number = 209690;
        using var client = OpenPullRequest(number);
        var runId = Id(await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct));
        await SetRunStatusAsync(runId, ReviewRunStatus.Failed, ct);
        factory.Host.Comment(number, "209690", "maintainer", "OWNER", "/antiphon recheck");
        await using var scope = factory.Services.CreateAsyncScope();
        var github = scope.ServiceProvider.GetRequiredService<GitHubCodeHost>();
        var previousReactions = factory.MergeHandler.ReactionWrites;
        var closeCalls = 0;
        factory.Host.CommentReaction = async (target, boundRunId, id, reaction, token) =>
        {
            boundRunId.ShouldBe(runId);
            closeCalls++;
            await CloseCurrentAsync(client, runId, token);
            await github.AddCommentReactionAsync(target, boundRunId, id, reaction, token);
        };
        factory.Host.ConversationReply = github.PostConversationCommentAsync;
        try
        {
            var pass = await PollRepoAsync(Repo, ct, number);
            pass.CommandsHandled.ShouldBe(1, pass.Error);
            closeCalls.ShouldBe(1);
            (factory.MergeHandler.ReactionWrites - previousReactions).ShouldBe(0, "close committed before the GitHub reaction");
            factory.MergeHandler.ConversationWrites.ShouldBe(0, "close committed before the GitHub reply");
        }
        finally
        {
            factory.Host.CommentReaction = null;
            factory.Host.ConversationReply = null;
        }
    }

    [Test]
    public async Task Polling_refuses_a_run_reply_when_close_wins_before_GitHub_send(CancellationToken ct)
    {
        await factory.ResetAsync();
        const int number = 209670;
        using var client = OpenPullRequest(number);
        var created = await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct);
        var runId = Id(created);
        await SetRunStatusAsync(runId, ReviewRunStatus.Failed, ct);
        factory.Host.Comment(number, "209670", "maintainer", "OWNER", "/antiphon recheck");
        await using var scope = factory.Services.CreateAsyncScope();
        var github = scope.ServiceProvider.GetRequiredService<GitHubCodeHost>();
        var previousReactions = factory.MergeHandler.ReactionWrites;
        factory.Host.CommentReaction = github.AddCommentReactionAsync;
        factory.Host.ConversationReply = async (target, boundRunId, body, token) =>
        {
            boundRunId.ShouldBe(runId);
            body.ShouldStartWith("Round 1 queued");
            await CloseCurrentAsync(client, runId, token);
            return await github.PostConversationCommentAsync(target, boundRunId, body, token);
        };
        try
        {
            var pass = await PollRepoAsync(Repo, ct, number);
            pass.CommandsHandled.ShouldBe(1, pass.Error);
            (factory.MergeHandler.ReactionWrites - previousReactions).ShouldBe(1, "the reaction won before the reply boundary");
            factory.MergeHandler.ConversationWrites.ShouldBe(0, "the queued-round reply reached the persisted close fence");
        }
        finally
        {
            factory.Host.CommentReaction = null;
            factory.Host.ConversationReply = null;
        }
    }

    [Test]
    public async Task An_admitted_review_keeps_its_receipt_when_close_commits_before_the_step_returns(CancellationToken ct)
    {
        const int number = 209671;
        using var client = OpenPullRequest(number);
        var created = await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct);
        var runId = Id(created);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<AppDbContext>();
        var run = await db.ReviewRuns.Include(r => r.Subject).Include(r => r.Iterations).Include(r => r.Nodes)
            .AsSplitQuery().SingleAsync(r => r.Id == runId, ct);
        var workflow = services.GetRequiredService<ReviewWorkflowService>().Default;
        var collate = workflow.Nodes.Single(n => n.Run == "CollateFindings");
        var publish = workflow.Nodes.Single(n => n.Run == "Publish");
        var walk = new ReviewWalk(services, db, run, run.Iterations.Single(), workflow, TimeProvider.System);
        var collated = walk.NewExecution(collate.Id, collate.Kind);
        collated.Status = ReviewNodeStatus.Succeeded;
        collated.OutputJson = ReviewWalk.ToJson(new CollateOutput(
            [new FindingCandidate("C1", "correctness", "none", ReviewSeverity.Blocker, 0.99,
                "src/Widget.cs", 10, null, true, "return result;", "Result can be null", "Handle the empty case.", null, [], null)],
            [], []));
        var execution = walk.NewExecution(publish.Id, publish.Kind);
        execution.Status = ReviewNodeStatus.Running;
        await db.SaveChangesAsync(ct);

        // The fake has accepted and recorded the review at this boundary, before it returns its receipt.
        factory.Host.AfterReviewPosted = token => CloseCurrentAsync(client, runId, token);
        try
        {
            await ReviewReviewSteps.PublishAsync(walk, publish, execution, ct);
        }
        finally
        {
            factory.Host.AfterReviewPosted = null;
        }

        factory.Host.Pr(number).Read(p => p.Reviews.Count).ShouldBe(1);
        var saved = await db.ReviewFindings.AsNoTracking().SingleOrDefaultAsync(f => f.RunId == runId, ct);
        saved.ShouldNotBeNull("the admitted review is visible on GitHub and must remain linked locally");
        saved.Posted.ShouldBeTrue();
        saved.ExternalCommentId.ShouldBe("c1");
        var node = await db.ReviewNodeExecutions.AsNoTracking().SingleAsync(n => n.Id == execution.Id, ct);
        node.Status.ShouldBe(ReviewNodeStatus.Skipped);
        ReviewWalk.Output<PublishOutput>(node).ShouldNotBeNull().ReviewId.ShouldBe("r1");
        (await db.ReviewRuns.AsNoTracking().SingleAsync(r => r.Id == runId, ct)).Status.ShouldBe(ReviewRunStatus.Closed);
    }

    [Test]
    public async Task Polling_follows_a_push_on_the_renamed_repository_after_slug_reuse(CancellationToken ct)
    {
        const int number = 209672;
        const string renamed = "transferred/widgets";
        using var client = OpenPullRequest(number);
        factory.Host.Pr(number).RepositoryId = 24672;
        var created = await IntakeAsync(client, Repo, number, HttpStatusCode.Created, ct);
        var runId = Id(created);
        await SetRunStatusAsync(runId, ReviewRunStatus.Failed, ct);
        factory.Host.RepositoryIdForTarget = target => target.Repo == Repo ? 9876543210 : 24672;
        var pushed = new string('c', 40);
        factory.Host.Pr(number).Push(pushed, [], "");
        try
        {
            var pass = await PollRepoAsync(renamed, ct, number);
            pass.Error.ShouldBeNull();
            (pass.RunsStarted, pass.RunsRefreshed).ShouldBe((0, 1));
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{runId}", ct);
            run.GetProperty("subject").GetProperty("repo").GetString().ShouldBe(renamed);
            var iteration = run.GetProperty("iterations").EnumerateArray().Last();
            iteration.GetProperty("trigger").GetString().ShouldBe("push");
            iteration.GetProperty("headSha").GetString().ShouldBe(pushed);
            await AssertStoredRunsAsync(number, 1, ct);
        }
        finally
        {
            factory.Host.RepositoryIdForTarget = null;
        }
    }

    [Test]
    public async Task Polling_surfaces_unresolved_legacy_runs_and_respects_their_deliberate_closure(CancellationToken ct)
    {
        const int openNumber = 209673;
        const int closedNumber = 209674;
        const string repo = "acme/historical";
        const long repositoryId = 24673;
        using var client = OpenPullRequest(openNumber);
        client.DefaultRequestHeaders.Add("X-Review-Viewer", "operator-alex");
        factory.Host.Open(closedNumber, "Legacy closed PR", "maintainer", new string('a', 40), new string('b', 40), [], "");
        factory.Host.Pr(openNumber).RepositoryId = repositoryId;
        factory.Host.Pr(closedNumber).RepositoryId = repositoryId;
        var legacyOpen = Id(await IntakeAsync(client, repo, openNumber, HttpStatusCode.Created, ct));
        var legacyClosed = Id(await IntakeAsync(client, repo, closedNumber, HttpStatusCode.Created, ct));
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.ReviewRuns.Where(r => r.Id == legacyOpen || r.Id == legacyClosed).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.GitHubRepositoryId, (long?)null).SetProperty(r => r.GitHubRepo, repo), ct);
        await CloseCurrentAsync(client, legacyClosed, ct);

        factory.Host.RepositoryIdForTarget = _ => repositoryId;
        ReviewPollingRepoPassDto pass;
        try { pass = await PollRepoAsync(repo, ct, openNumber, closedNumber); }
        finally { factory.Host.RepositoryIdForTarget = null; }
        pass.Error.ShouldNotBeNull().ShouldContain(legacyOpen.ToString("D"));
        pass.Error.ShouldContain(legacyClosed.ToString("D"));
        (pass.RunsStarted, pass.RunsRefreshed).ShouldBe((0, 0));
        await AssertStoredRunsAsync(openNumber, 1, ct);
        var storedClosed = await db.ReviewRuns.AsNoTracking().SingleAsync(r => r.GitHubPrNumber == closedNumber, ct);
        storedClosed.Id.ShouldBe(legacyClosed);
        storedClosed.Status.ShouldBe(ReviewRunStatus.Closed);

        var explicitRestart = await IntakeAsync(client, repo, closedNumber, HttpStatusCode.Created, ct);
        Id(explicitRestart).ShouldNotBe(legacyClosed);
        (await db.ReviewRuns.AsNoTracking().SingleAsync(r => r.Id == Id(explicitRestart), ct)).GitHubRepositoryId.ShouldBe(repositoryId);
        await AssertStoredRunsAsync(closedNumber, 2, ct);
    }

    private async Task SetRunStatusAsync(Guid id, ReviewRunStatus status, CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.ReviewRuns.Where(r => r.Id == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, status), ct)).ShouldBe(1);
    }

    private async Task<ReviewPollingRepoPassDto> PollRepoAsync(string repo, CancellationToken ct, params int[] numbers)
    {
        var state = new ReviewPollingState();
        var poller = new ReviewPoller(factory.Services.GetRequiredService<IServiceScopeFactory>(), state,
            Options.Create(new ReviewPollingSettings { Repos = [new ReviewPollingRepo { Repo = repo }] }),
            TimeProvider.System, NullLogger<ReviewPoller>.Instance);
        factory.Host.IncludedPollPullRequests = numbers.ToHashSet();
        try { return (await poller.PollOnceAsync("test", ct)).Repos.ShouldHaveSingleItem(); }
        finally { factory.Host.IncludedPollPullRequests = null; }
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

    private static async Task<JsonElement> IntakeAsync(HttpClient client, string repo, int? prNumber, HttpStatusCode expected, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo, prNumber }, ct);
        response.StatusCode.ShouldBe(expected, await response.Content.ReadAsStringAsync(ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    public sealed class Factory : AntiphonWebAppFactory
    {
        internal ScriptedCodeHost Host { get; } = new();
        internal IntakeRace Race { get; } = new();
        internal MergeRetryHandler MergeHandler { get; } = new();
        internal RecordingSessionStopper ReviewerStopper { get; } = new();

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            var dispatcher = services.SingleOrDefault(s => s.ServiceType == typeof(IHostedService)
                && s.ImplementationType == typeof(AgentTaskDispatcherHostedService));
            if (dispatcher is not null)
                services.Remove(dispatcher);
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(Host);
            services.RemoveAll<IDelegateSessionStopper>();
            services.AddSingleton<IDelegateSessionStopper>(ReviewerStopper);
            services.AddHttpClient<GitHubCodeHost>().ConfigurePrimaryHttpMessageHandler(() => MergeHandler);
            services.PostConfigure<ReviewExecutorSettings>(options => options.Enabled = false);
            services.PostConfigure<ReviewPollingSettings>(options => options.Repos = [new ReviewPollingRepo { Repo = Repo }]);
            services.PostConfigure<ReviewSettings>(options =>
            {
                options.AllowViewerHeader = true;
                options.DemoSeedEnabled = true;
            });
            services.PostConfigure<ReviewCodeHostSettings>(options =>
            {
                options.Hosts["intake-test-enterprise"] = new ReviewCodeHost { BaseUrl = "https://first.example/api/v3" };
                options.Repos.Add(new ReviewCodeHostRepo { Repo = "acme/enterprise", Host = "intake-test-enterprise" });
            });
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(Race));
        }
    }

    internal sealed class MergeRetryHandler : HttpMessageHandler
    {
        private int _writes;
        public int Writes => Volatile.Read(ref _writes);
        public int ConversationWrites { get; private set; }
        public int ReactionWrites { get; private set; }
        public TaskCompletionSource FirstAttempt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath is "/repos/acme/widgets" or $"/repos/{ClosedCommandRepo}")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":1234}""") });
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath is
                "/repos/acme/widgets/issues/comments/209670/reactions" or "/repos/acme/widgets/issues/comments/209690/reactions"
                or "/repos/acme/widgets/issues/comments/209722/reactions" or $"/repos/{ClosedCommandRepo}/issues/comments/209721/reactions")
            {
                ReactionWrites++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("""{"id":1}""") });
            }
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath is
                "/repos/acme/widgets/issues/209670/comments" or "/repos/acme/widgets/issues/209690/comments"
                or "/repos/acme/widgets/issues/209722/comments" or $"/repos/{ClosedCommandRepo}/issues/209721/comments")
            {
                ConversationWrites++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("""{"id":1}""") });
            }
            request.Method.ShouldBe(HttpMethod.Put);
            request.RequestUri!.AbsolutePath.ShouldBe("/repos/acme/widgets/pulls/209663/merge");
            if (Interlocked.Increment(ref _writes) == 1)
            {
                FirstAttempt.TrySetResult();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.MethodNotAllowed)
                    { Content = new StringContent("""{"message":"not mergeable yet"}""") });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"merged":true}""") });
        }
    }

    // Both requests have passed the existing-run query and are ready to insert in independent DbContexts.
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
                    entry.State == EntityState.Added && entry.Entity.Subject.PrNumber == Volatile.Read(ref _number)))
            {
                if (Interlocked.Increment(ref _arrived) == 2)
                    _bothReady.TrySetResult();
                await _bothReady.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }

            return result;
        }
    }
}

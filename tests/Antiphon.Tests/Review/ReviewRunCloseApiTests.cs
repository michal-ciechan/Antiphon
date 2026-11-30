using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GH-56 S1 (D-6): <c>POST /api/review-runs/{id}/close</c> against the real host, executor and
/// Postgres with the scripted code host, decision model and reviewers. A close during a held reviewer
/// ends the outstanding work, keeps the run's history and is not overwritten by the walk.
/// </summary>
[Category("Integration")]
[NotInParallel("ReviewEndToEnd")]
[ClassDataSource<ReviewRunCloseApiTests.Factory>(Shared = SharedType.PerClass)]
public class ReviewRunCloseApiTests(ReviewRunCloseApiTests.Factory factory)
{
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(60);

    private static readonly string BaseSha = new('a', 40);
    private static readonly string HeadSha = new('b', 40);

    private const string Repo = "acme/widgets";
    private const string MixedGroup = "concurrency+correctness+tests";
    private const string LeaseAnchor = "finally { _lock.Release(); }";

    private const string Diff = """
        diff --git a/src/Lease.cs b/src/Lease.cs
        --- a/src/Lease.cs
        +++ b/src/Lease.cs
        @@ -10,4 +10,6 @@ public sealed class Lease
             public async Task SaveAsync(CancellationToken ct)
             {
        -        await _db.SaveChangesAsync(ct);
        +        try { await _db.SaveChangesAsync(ct); }
        +        finally { _lock.Release(); }
        +        _released = true;
             }
        diff --git a/tests/LeaseTests.cs b/tests/LeaseTests.cs
        new file mode 100644
        --- /dev/null
        +++ b/tests/LeaseTests.cs
        @@ -0,0 +1,2 @@
        +// covers the release
        +public class LeaseTests { }
        """;

    private static readonly IReadOnlyList<CodeHostChangedFile> Files =
    [
        new("src/Lease.cs", CodeHostFileStatus.Modified, 3, 1),
        new("tests/LeaseTests.cs", CodeHostFileStatus.Added, 2, 0),
    ];

    [Before(Test)]
    public async Task ResetAsync()
    {
        await factory.ResetAsync();
        factory.Decisions.Reset();
        factory.Reviewer.Reset();
    }

    [Test]
    public async Task Close_ends_outstanding_work_and_keeps_history()
    {
        const int number = 801;
        const string reason = "fixture: replaced by another pull request";
        factory.Host.Open(number, "Close while reviewing", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.7).Yes("applies_seed_0007", 0.1);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Incomplete flush",
                "The release runs while the save's flush is still pending."));

        using var deadline = new CancellationTokenSource(StepTimeout);
        var ct = deadline.Token;
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answered = 0;
        factory.Reviewer.BeforeRun = async (request, token) =>
        {
            held.TrySetResult();
            try
            {
                await release.Task.WaitAsync(token);
            }
            finally
            {
                Interlocked.Increment(ref answered);
            }
        };

        using var client = factory.CreateClient();
        try
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = Repo, prNumber = number }, ct);
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(ct));
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetGuid();
            await held.Task.WaitAsync(ct);

            // A gate the walk has not reached yet is still open when the run is closed.
            var gateId = Guid.NewGuid();
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.ReviewGates.Add(new ReviewGate
                {
                    Id = gateId, RunId = id, Kind = ReviewGateKind.ReviewGate, NodeId = "human-approve", Iteration = 1,
                    Status = ReviewQueueItemStatus.Unassigned, OpenedAt = DateTime.UtcNow, Reasons = ["fixture"],
                });
                await db.SaveChangesAsync(ct);
            }

            using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason }, ct);
            closed.StatusCode.ShouldBe(HttpStatusCode.OK, await closed.Content.ReadAsStringAsync(ct));
            var body = await closed.Content.ReadFromJsonAsync<JsonElement>(ct);
            (body.GetProperty("status").GetString(), body.GetProperty("stage").GetString()).ShouldBe(("Closed", "Done"));

            // The held reviewer answers; the walk's later save must not reopen the run.
            release.TrySetResult();
            while (Volatile.Read(ref answered) == 0)
                await Task.Delay(50, ct);
            for (var pass = 0; pass < 3; pass++)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
                var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}", ct);
                run.GetProperty("status").GetString().ShouldBe("Closed", "a running walk never overwrites a close");
            }

            await using var check = factory.Services.CreateAsyncScope();
            var rows = check.ServiceProvider.GetRequiredService<AppDbContext>();
            var stored = await rows.ReviewRuns.AsNoTracking().SingleAsync(run => run.Id == id, ct);
            (stored.Status, stored.Stage, stored.WaitingOn).ShouldBe((ReviewRunStatus.Closed, ReviewStage.Done, (ReviewWaitingOn?)null));
            var gate = await rows.ReviewGates.AsNoTracking().SingleAsync(g => g.Id == gateId, ct);
            gate.Status.ShouldBe(ReviewQueueItemStatus.Done);
            gate.Reasons.ShouldContain($"closed: {reason}");

            var nodes = await rows.ReviewNodeExecutions.AsNoTracking().Where(n => n.RunId == id).ToListAsync(ct);
            nodes.ShouldNotContain(n => n.Status == ReviewNodeStatus.Pending || n.Status == ReviewNodeStatus.Running
                || n.Status == ReviewNodeStatus.Waiting, "close ends every outstanding node");
            var reviewers = nodes.Where(n => n.Kind == ReviewNodeKind.Agent && n.ItemKey != null).ToList();
            reviewers.ShouldNotBeEmpty();
            reviewers.ShouldAllBe(n => n.IsSuperseded, "the retirement sweep releases a superseded reviewer");
            var audit = nodes.Single(n => n.NodeId == "review-run-close");
            (audit.Status, audit.Outcome, audit.Summary).ShouldBe((ReviewNodeStatus.Succeeded, "close", reason));
            using (var output = JsonDocument.Parse(audit.OutputJson!))
            {
                output.RootElement.GetProperty("actor").GetString().ShouldBe("ops");
                output.RootElement.GetProperty("reason").GetString().ShouldBe(reason);
                output.RootElement.GetProperty("previousStatus").GetString().ShouldBe("Running");
            }

            (await rows.ReviewIterations.CountAsync(i => i.RunId == id, ct)).ShouldBe(1, "close keeps the history and starts nothing");
            nodes.ShouldContain(n => n.NodeId == "intake" && n.Status == ReviewNodeStatus.Succeeded, "the walked history stays");
        }
        finally
        {
            release.TrySetResult();
            factory.Reviewer.BeforeRun = null;
        }
    }

    /// <summary>The real host with the code host, decision model, reviewers and verifier scripted.</summary>
    public sealed class Factory : AntiphonWebAppFactory
    {
        public ScriptedCodeHost Host { get; } = new();
        public ScriptedDecisions Decisions { get; } = new();
        public ScriptedReviewer Reviewer { get; } = new();
        public ScriptedCompletions Completions { get; } = new();

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(Host);
            services.RemoveAll<IDecisionModel>();
            services.AddSingleton<IDecisionModel>(Decisions);
            services.RemoveAll<IReviewAgentRunner>();
            services.AddSingleton<IReviewAgentRunner>(Reviewer);
            services.RemoveAll<ICompletionModel>();
            services.AddSingleton<ICompletionModel>(Completions);
            services.PostConfigure<ReviewSettings>(s =>
            {
                s.AllowViewerHeader = true;
                s.DefaultViewerLogin = "ops";
            });
            services.PostConfigure<ReviewCompletionSettings>(s =>
            {
                s.Providers["scripted-verifier"] = new ReviewCompletionProvider { Dialect = "scripted", Model = ScriptedCompletions.Model };
                s.Chains["completions-cheap"] = [new ReviewDecisionChainEntry { Provider = "scripted-verifier" }];
            });
            services.PostConfigure<ReviewExecutorSettings>(s => s.PollSeconds = 1);
        }
    }
}

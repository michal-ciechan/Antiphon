using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #164: a reviewer stopped at a per-call cap does not fail the run. The fan-out keeps the valid findings of its partial
/// output, marks the reviewer <c>capped</c> with the reason and the call's totals, warns on the fan-out, and the run goes on.
/// </summary>
[Category("Integration")]
public sealed class ReviewCallCapWorkflowTests
{
    private const string Repo = "acme/widgets";
    private const string Group = "security";

    private const string Partial = "Still reading the diff.\n\n@abf 1 review-findings/1.0\n=== finding F1\ncheck: SEED-0001\nseverity: major\n" +
        "confidence: 0.9\nfile: src/lease.cs\nanchor: Renew()\ntitle: Lease renewal races expiry\nbody: The renewal can run after expiry.\n" +
        "=== checks\nSEED-0001 finding F1\n=== end\n";

    [Test]
    public async Task A_capped_reviewer_keeps_its_partial_findings_is_marked_capped_and_warns_without_failing_the_run()
    {
        var ct = CancellationToken.None;
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var host = new ScriptedCodeHost();
        var pr = host.Open(58, "Lease fix", "fixture-author", new string('a', 40), new string('b', 40), [], "");
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(new ReviewTestLog()));
        services.AddScoped(_ => new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)));
        services.AddSingleton<ICodeHost>(host);
        services.AddSingleton<IEventBus, MockEventBus>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<CodeHostRouter>();
        services.AddScoped<ReviewFindingSync>();
        services.AddSingleton<ReviewWorkflowExecutor>();
        services.AddSingleton<ReviewWorkflowService>();
        services.AddSingleton<IReviewTaskGateway, NoDelegationGateway>();
        services.AddSingleton<ReviewExecutorSignal>();
        services.AddSingleton(Options.Create(new ReviewExecutorSettings()));
        services.AddSingleton(Options.Create(new ReviewSettings()));
        services.AddSingleton(Options.Create(new ReviewPolicySettings()));
        services.Configure<ReviewCodeHostSettings>(settings => settings.ApplyDefaults());
        var cap = new ReviewCallCap("MaxTurns", "MaxTurns 100 reached") { Turns = 101, InputTokens = 2_100_000, CostUsd = 1.2m, Minutes = 8.8 };
        services.AddSingleton<IReviewAgentRunner>(new CappedRunner(cap));
        await using var provider = services.BuildServiceProvider();

        Guid runId;
        await using (var scope = provider.CreateAsyncScope())
            runId = await QueueAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), pr, ct);

        (await provider.GetRequiredService<ReviewWorkflowExecutor>().RunPendingAsync(ct)).ShouldBe(1);

        await using var reader = provider.CreateAsyncScope();
        var db = reader.ServiceProvider.GetRequiredService<AppDbContext>();
        var run = await db.ReviewRuns.AsNoTracking().Include(r => r.Nodes).Include(r => r.Iterations).SingleAsync(r => r.Id == runId, ct);
        run.Status.ShouldBe(ReviewRunStatus.AtGate, "a capped reviewer does not fail the run");

        var reviewer = run.Nodes.Single(n => n.NodeId == "reviewer" && n.ItemKey == Group);
        reviewer.Status.ShouldBe(ReviewNodeStatus.Succeeded);
        reviewer.Outcome.ShouldBe(ReviewNodeExecution.CappedOutcome);
        reviewer.Summary.ShouldNotBeNull().ShouldStartWith("capped (MaxTurns 100 reached): 1 findings kept from the partial output");
        reviewer.Warnings.ShouldNotBeNull().ShouldHaveSingleItem().ShouldContain("Reviewer security was capped: MaxTurns 100 reached (101 turns");
        var output = ReviewWalk.Output<ReviewerOutput>(reviewer).ShouldNotBeNull();
        output.Findings.ShouldHaveSingleItem().Title.ShouldBe("Lease renewal races expiry");
        output.Cap.ShouldBe(cap);
        ReviewService.ToDto(reviewer).Cap.ShouldBe(cap);

        var fanOut = run.Nodes.Single(n => n.NodeId == "review" && n.ItemKey == null);
        fanOut.Status.ShouldBe(ReviewNodeStatus.Succeeded);
        fanOut.Warnings.ShouldNotBeNull().ShouldContain(w => w.StartsWith("Reviewer security was capped: MaxTurns 100 reached", StringComparison.Ordinal));
        ReviewWalk.Output<FanOutOutput>(fanOut)!.Groups.ShouldHaveSingleItem().Capped.ShouldBe(cap.Describe());
    }

    private static async Task<Guid> QueueAsync(AppDbContext db, ScriptedPr pr, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var revisionId = Guid.NewGuid();
        var workflow = new WorkflowDefinition("capped-reviewer-fixture", 1, [],
            [
                new("group", ReviewNodeKind.Code, ReviewWorkflowSteps.GroupChecks, null, new Dictionary<string, object?>()),
                new("packs", ReviewNodeKind.Code, ReviewWorkflowSteps.BuildPacks, null, new Dictionary<string, object?>()),
                new("review", ReviewNodeKind.FanOut, null, null, new Dictionary<string, object?>
                {
                    ["over"] = "groups", ["node"] = "reviewer", ["policy"] = "all",
                }),
                new("reviewer", ReviewNodeKind.Agent, null, null, new Dictionary<string, object?>
                {
                    ["role"] = "Reviewer", ["output"] = "review-findings/1",
                }),
                new("next", ReviewNodeKind.Gate, null, null, new Dictionary<string, object?>()),
            ],
            [
                new("group", "packs", null, null, null, null),
                new("packs", "review", null, null, null, null),
                new("review", "next", null, null, null, null),
            ]);
        db.ReviewWorkflowRevisions.Add(new ReviewWorkflowRevision
        {
            Id = revisionId, Name = workflow.Name, Hash = workflow.Hash(), CreatedAt = now,
            GraphJson = JsonSerializer.Serialize(ReviewWorkflowService.ToDto(workflow, revisionId), ReviewWorkflowService.GraphJsonOptions),
        });

        var id = Guid.NewGuid();
        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = Repo, PrNumber = pr.Number, Title = pr.Title,
            BaseRef = "main", BaseSha = pr.BaseSha, HeadRef = "fixture", HeadSha = pr.HeadSha, CreatedAt = now,
        };
        const string pack = "## Diff\n+ lease\n\n## Checks\n### SEED-0001\nLook for races.\n";
        db.ReviewContextPacks.Add(new ReviewContextPack
        {
            Id = Guid.NewGuid(), RunId = id, Iteration = 1, GroupKey = Group, Hash = "pack-hash", PrefixHash = "prefix-hash", Content = pack,
            TokenEstimate = 20, CreatedAt = now,
        });
        db.ReviewRuns.Add(new ReviewRun
        {
            Id = id, SubjectId = subject.Id, Subject = subject, Status = ReviewRunStatus.Queued, Stage = ReviewStage.Review,
            WorkflowName = workflow.Name, WorkflowRevisionId = revisionId, WorkflowHash = workflow.Hash(), StartedAt = now, UpdatedAt = now,
            Iterations = [new() { Id = Guid.NewGuid(), RunId = id, Iteration = 1, Round = 1, BaseSha = pr.BaseSha, HeadSha = pr.HeadSha, StartedAt = now }],
            Nodes =
            [
                new() { Id = Guid.NewGuid(), RunId = id, Iteration = 1, Sequence = 1, NodeId = "group", Kind = ReviewNodeKind.Code,
                    Status = ReviewNodeStatus.Succeeded, CompletedAt = now,
                    OutputJson = JsonSerializer.Serialize(new GroupOutput([new ReviewGroup(Group, ["SEED-0001"], false, "deep", 20)]), ReviewWalk.Json) },
                new() { Id = Guid.NewGuid(), RunId = id, Iteration = 1, Sequence = 2, NodeId = "packs", Kind = ReviewNodeKind.Code,
                    Status = ReviewNodeStatus.Succeeded, CompletedAt = now,
                    OutputJson = JsonSerializer.Serialize(new PacksOutput("prefix-hash", [new PackRef(Group, "pack-hash", 20)], 0, 0), ReviewWalk.Json) },
            ],
        });
        await db.SaveChangesAsync(ct);
        return id;
    }

    /// <summary>A reviewer stopped at its cap: the partial answer and the cap, with the call's usage.</summary>
    private sealed class CappedRunner(ReviewCallCap cap) : IReviewAgentRunner
    {
        public Task<ReviewAgentResult> RunAsync(ReviewAgentRequest request, CancellationToken ct) =>
            Task.FromResult(ReviewAgentResult.Completed(Partial,
                new ReviewAgentUsage("claude-cli", "grok-4", ReviewTransport.OneShot, 2_100_000, 9_000, 1.2m, "actual")) with { Cap = cap });
    }

    private sealed class NoDelegationGateway : IReviewTaskGateway
    {
        private static Exception Unexpected() => new InvalidOperationException("this workflow delegates no reviewer task");
        public Task EnsureHeadAsync(string repoPath, ReviewHost host, int? prNumber, string headSha, CancellationToken ct) => throw Unexpected();
        public Task<Guid> CreateAsync(CreateAgentTaskRequest request, Guid? projectId, string callerDirectory, CancellationToken ct) => throw Unexpected();
        public Task<ReviewTaskState?> ReadAsync(Guid taskId, CancellationToken ct) => throw Unexpected();
        public Task CancelAsync(Guid taskId, string reason, CancellationToken ct) => throw Unexpected();
    }
}

using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Antiphon.Tests.Review;

[Category("Integration")]
public sealed class ReviewUsageProjectionTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Verify_spend_reaches_the_review_KPIs_and_run_models(bool answered, CancellationToken ct)
    {
        var now = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);
        var repositoryKey = $"https://github.example/api/v3/|{Guid.NewGuid():N}";
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(),
            Subject = new ReviewSubject
            {
                Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 41,
                ProviderRepositoryKey = repositoryKey, CreatedAt = now,
            },
            Status = answered ? ReviewRunStatus.Closed : ReviewRunStatus.Failed,
            Stage = ReviewStage.Verify,
            StartedAt = now,
            UpdatedAt = now,
            CostUsd = answered ? 0.0013m : 0.0006m,
        };
        var scoring = Call("context-relevance", 0, "scoring-provider", "scorer", "ok", 0.0003m);
        DecisionCall[] calls = answered
            ? [scoring, Call("completions-cheap", 0, "v1", "verifier-one", "ok", 0.001m)]
            : [
                scoring,
                Call("completions-cheap", 0, "v1", "verifier-one", "SchemaFailure", 0.0001m),
                Call("completions-cheap", 1, "v2", "verifier-two", "SchemaFailure", 0.0002m),
            ];
        var usage = new NodeUsage(answered ? "v1" : null, answered ? "verifier-one" : null,
            answered ? ReviewTransport.Http : null, 0, 0, run.CostUsd, "actual") { Calls = calls };
        run.Nodes.Add(new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = run.Id, NodeId = "verify", Iteration = 1,
            Kind = ReviewNodeKind.Completion,
            Status = answered ? ReviewNodeStatus.Succeeded : ReviewNodeStatus.FailedContinued,
            Provider = usage.Provider, Model = usage.Model, Transport = usage.Transport, CostUsd = usage.CostUsd,
            StartedAt = now, CompletedAt = now,
            OutputJson = NodeDecisionFields.StoredOutput(ReviewNodeKind.Completion, new { verdicts = Array.Empty<string>() }, usage),
        });

        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.ReviewRuns.Add(run);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        var settings = Options.Create(new ReviewSettings { Auth = { Mode = ReviewAuthModes.GitHub } });
        var policy = Options.Create(new ReviewPolicySettings());
        var viewer = new ReviewViewer("reader", null, [], new HashSet<string>(StringComparer.Ordinal) { repositoryKey });
        var router = new CodeHostRouter([], Options.Create(new ReviewCodeHostSettings()));
        var reads = new ReviewReadScope(new ReviewStore(db), settings, router);
        var workflows = new ReviewWorkflowService(Options.Create(new ReviewDecisionSettings()),
            Options.Create(new ReviewCompletionSettings()), policy, settings, NullLogger<ReviewWorkflowService>.Instance);
        var service = new ReviewService(db, new MockEventBus(), viewer, reads, settings, new FakeTimeProvider(now),
            workflows, new ReviewIntake(router), new ReviewExecutorSignal(), router, policy,
            new ReviewDelegationRunnerApiTests.ScriptedTaskGateway());

        var kpis = await service.GetKpisAsync(ct);
        var expected = answered
            ? new[] { new ModelUsageDto("verifier-one", "v1", ReviewTransport.Http, 1, 0.0013m) }
            : [
                new("scorer", "scoring-provider", ReviewTransport.Http, 1, 0.0003m),
                new("verifier-one", "v1", ReviewTransport.Http, 1, 0.0001m),
                new("verifier-two", "v2", ReviewTransport.Http, 1, 0.0002m),
            ];
        kpis.CostTodayUsd.ShouldBe(run.CostUsd);
        if (answered)
        {
            kpis.ModelUsage.ShouldBe(expected);
            return;
        }

        var summary = (await service.GetSummariesAsync([run.Id], ct)).Items.ShouldHaveSingleItem();
        var detail = await service.GetRunAsync(run.Id, ct);
        var expectedModels = expected.Select(row => row.Model).ToArray();
        kpis.ShouldSatisfyAllConditions(
            k => k.ModelUsage.OrderBy(row => row.Model, StringComparer.Ordinal).ShouldBe(expected),
            _ => summary.Models.ShouldBe(expectedModels),
            _ => detail.Models.ShouldBe(expectedModels),
            _ => detail.Nodes.ShouldHaveSingleItem().Model.ShouldBeNull());
    }

    private static DecisionCall Call(string chain, int entry, string provider, string model, string outcome, decimal cost) =>
        new(chain, entry, provider, nameof(ReviewTransport.Http), model, outcome, [], 10, 10, cost, "actual", TimeSpan.Zero);
}

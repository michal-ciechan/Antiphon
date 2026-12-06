using System.Net;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Review;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Integration")]
public sealed partial class ReviewVerifierRecoveryTests
{
    private const string Chain = "verifier-recovery";
    private const string Verify = "verify";
    private const string Collate = "collate";
    private const string Gate = "next";

    [Test]
    public async Task Shutdown_during_fallback_preserves_paid_attempt_exactly_once_on_resume(CancellationToken ct)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new ScriptedCompletions
        {
            Prompted = async (_, options, token) =>
            {
                if (options.ProviderId == "primary")
                    return stopping.IsCancellationRequested ? null : Malformed(options);
                waiting.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return null;
            },
        };
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var services = CreateServices(schema.ConnectionString, clock, model);
        var id = await QueueAsync(services, clock, ct);
        using var first = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(services);
        using var resumed = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(services);

        var pass = first.RunPendingAsync(stopping.Token);
        try
        {
            await waiting.Task.WaitAsync(ct);
        }
        finally
        {
            await stopping.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => pass);
        }
        var released = await ReadAsync(services, id, ct);
        (released.Status, released.Nodes.Single(n => n.NodeId == Verify).Status)
            .ShouldBe((ReviewRunStatus.Queued, ReviewNodeStatus.Pending));

        (await resumed.RunPendingAsync(ct)).ShouldBe(1);

        var completed = await ReadAsync(services, id, ct);
        completed.CostUsd.ShouldBe(0.0052m, "the resumed run includes the billed malformed answer exactly once");
        released.CostUsd.ShouldBe(0.0042m);
        var node = completed.Nodes.Single(n => n.NodeId == Verify);
        node.Id.ShouldBe(released.Nodes.Single(n => n.NodeId == Verify).Id);
        node.CostUsd.ShouldBe(completed.CostUsd);
        var calls = NodeDecisionFields.ReadCalls(node).Calls;
        calls.Select(c => (c.Provider, c.Outcome, c.CostUsd)).ShouldBe(
            [("primary", "SchemaFailure", 0.0042m), ("fallback", "Cancelled", 0m), ("primary", "ok", 0.001m)]);
        node.Status.ShouldBe(ReviewNodeStatus.Succeeded, node.Summary);
        (await resumed.RunPendingAsync(ct)).ShouldBe(0);
        (await ReadAsync(services, id, ct)).CostUsd.ShouldBe(0.0052m);
    }

    [Test]
    [Arguments(300, 90, 100, 240)]
    [Arguments(60, 30, 40, 20)]
    public async Task Verify_does_not_start_a_fallback_that_cannot_fit_the_lease(
        int leaseSeconds, int primarySeconds, int primaryTimeout, int fallbackTimeout, CancellationToken ct)
    {
        var start = DateTimeOffset.UtcNow;
        var clock = new FakeTimeProvider(start);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var primaryWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fallbackCalls = 0;
        var fallback = new ScriptedCompletions();
        var model = new ScriptedCompletions
        {
            Prompted = async (request, options, token) =>
            {
                if (options.ProviderId == "primary")
                {
                    var delay = Task.Delay(TimeSpan.FromSeconds(primarySeconds), clock, token);
                    primaryWaiting.TrySetResult();
                    await delay;
                    return Malformed(options);
                }

                Interlocked.Increment(ref fallbackCalls);
                return await fallback.CompleteAsync(request, options, token);
            },
        };
        var settings = CompletionSettings("scripted");
        settings.Value.Providers["primary"].TimeoutSeconds = primaryTimeout;
        settings.Value.Providers["fallback"].TimeoutSeconds = fallbackTimeout;
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var services = CreateServices(schema.ConnectionString, clock, model, settings, configure: collection =>
            collection.AddSingleton(Options.Create(new ReviewExecutorSettings { LeaseSeconds = leaseSeconds })));
        var id = await QueueAsync(services, clock, ct);
        using var executor = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(services);
        using var second = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(services);
        var pass = executor.RunPendingAsync(stopping.Token);
        try
        {
            await primaryWaiting.Task.WaitAsync(ct);
            (await second.RunPendingAsync(ct)).ShouldBe(0, "a second executor cannot claim the active lease");
            clock.Advance(TimeSpan.FromSeconds(primarySeconds));
            (await pass).ShouldBe(1);
        }
        finally
        {
            if (!pass.IsCompleted)
            {
                await stopping.CancelAsync();
                await Should.ThrowAsync<OperationCanceledException>(() => pass);
            }
        }

        fallbackCalls.ShouldBe(0, "the next provider's timeout exceeds the usable lease budget");
        clock.Advance(TimeSpan.FromSeconds(leaseSeconds - primarySeconds + 1));
        (await second.RunPendingAsync(ct)).ShouldBe(0, "the first executor already settled Verify");
        var completed = await ReadAsync(services, id, ct);
        var node = completed.Nodes.Single(n => n.NodeId == Verify);
        node.Status.ShouldBe(ReviewNodeStatus.FailedContinued);
        node.Summary.ShouldNotBeNull().ShouldContain("deadline");
        node.CompletedAt.ShouldNotBeNull().ShouldBeLessThan(start.UtcDateTime.AddSeconds(leaseSeconds));
        node.Provider.ShouldBeNull();
        completed.CostUsd.ShouldBe(0.0042m);
        NodeDecisionFields.ReadCalls(node).Calls.Select(c => (c.Provider, c.CostUsd))
            .ShouldBe([("primary", 0.0042m)]);
    }

    [Test]
    public async Task Verify_exhausts_before_the_lease_when_individually_valid_attempts_take_too_long(CancellationToken ct)
    {
        var start = DateTimeOffset.UtcNow;
        var clock = new FakeTimeProvider(start);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var primaryWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fallbackWaiting = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new ScriptedCompletions
        {
            Prompted = async (_, options, token) =>
            {
                if (options.ProviderId == "primary")
                {
                    var delay = Task.Delay(TimeSpan.FromSeconds(90), clock, token);
                    primaryWaiting.TrySetResult();
                    await delay;
                    return Malformed(options);
                }

                var response = Task.Delay(TimeSpan.FromSeconds(220), clock, token);
                fallbackWaiting.TrySetResult(token);
                await response;
                return null;
            },
        };
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var settings = CompletionSettings("scripted");
        settings.Value.Providers["fallback"].TimeoutSeconds = 180;
        await using var services = CreateServices(schema.ConnectionString, clock, model, settings);
        var id = await QueueAsync(services, clock, ct);
        using var executor = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(services);
        var pass = executor.RunPendingAsync(stopping.Token);
        try
        {
            await primaryWaiting.Task.WaitAsync(ct);
            clock.Advance(TimeSpan.FromSeconds(90));
            var fallbackToken = await fallbackWaiting.Task.WaitAsync(ct);
            clock.Advance(TimeSpan.FromSeconds(209));
            if (!fallbackToken.IsCancellationRequested)
                clock.Advance(TimeSpan.FromSeconds(11));
            (await pass).ShouldBe(1);
        }
        finally
        {
            if (!pass.IsCompleted)
            {
                await stopping.CancelAsync();
                await Should.ThrowAsync<OperationCanceledException>(() => pass);
            }
        }

        var completed = await ReadAsync(services, id, ct);
        var node = completed.Nodes.Single(n => n.NodeId == Verify);
        node.Status.ShouldBe(ReviewNodeStatus.FailedContinued, "the fallback must exhaust before a 300-second lease can expire");
        node.Summary.ShouldNotBeNull().ShouldContain("deadline");
        node.CompletedAt.ShouldNotBeNull().ShouldBeLessThan(start.UtcDateTime.AddSeconds(300));
        node.Provider.ShouldBeNull();
        completed.CostUsd.ShouldBe(0.0042m);
        NodeDecisionFields.ReadCalls(node).Calls.Select(c => (c.Provider, c.CostUsd))
            .ShouldBe([("primary", 0.0042m), ("fallback", 0m)]);
    }

    [Test]
    [Arguments(null, "", "stop", null, true)]
    [Arguments(null, "truncated", "length", null, true)]
    [Arguments("[]", null, null, null, false)]
    [Arguments("42", null, null, null, false)]
    [Arguments("{}", null, null, null, false)]
    [Arguments(null, "partial-abf", "content_filter", null, true)]
    [Arguments(null, "partial-abf", "refusal", null, true)]
    [Arguments(null, "partial-abf", "safety", null, true)]
    [Arguments(null, "partial-abf", "stop", "declined", true)]
    public async Task Production_chat_schema_failure_contributes_to_the_persisted_run_total(
        string? rawBody, string? text, string? finish, string? refusal, bool hasUsage, CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var handler = new BilledChatHandler();
        using var http = new HttpClient(handler);
        var settings = CompletionSettings(ReviewCompletionDialects.OpenAiChat);
        await using var services = CreateServices(schema.ConnectionString, clock, new ScriptedCompletions(), settings,
            new OpenAiChatCompletionModel(http, settings));
        var id = await QueueAsync(services, clock, ct);
        if (text == "partial-abf")
            text = $"@abf 1 decision-response/1.0\n=== response verify-{id:N}-1\n=== answer facts_c1\nvalue: 0.1\nconfidence: 0.8\n=== end";
        handler.Body = rawBody ?? JsonSerializer.Serialize(new
        {
            model = "billed-model",
            choices = new[] { new { message = new { content = text, refusal }, finish_reason = finish } },
            usage = new { prompt_tokens = 1200, completion_tokens = 80 },
        });
        using var executor = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(services);

        (await executor.RunPendingAsync(ct)).ShouldBe(1);

        var completed = await ReadAsync(services, id, ct);
        var node = completed.Nodes.Single(n => n.NodeId == Verify);
        node.Status.ShouldBe(ReviewNodeStatus.Succeeded, node.Summary);
        node.Provider.ShouldBe("fallback", "a provider-declared filter or refusal invalidates even readable ABF");
        ReviewWalk.Output<VerifyOutput>(node).ShouldNotBeNull().Decisions!.Single().Outcome.ShouldBe("kept");
        completed.CostUsd.ShouldBe(0.0052m, "the billed failure and accepted fallback both contribute exactly once");
        var calls = NodeDecisionFields.ReadCalls(node).Calls;
        calls.Select(c => (c.Provider, c.Outcome, c.CostUsd)).ShouldBe(
            [("primary", "SchemaFailure", 0.0042m), ("fallback", "ok", 0.001m)]);
        (node.InputTokens, node.OutputTokens).ShouldBe(hasUsage ? (1700L, 130L) : (500L, 50L));
    }

    private static CompletionResult Malformed(CompletionOptions options) =>
        new("No usable answer.", new(1200, 80), 0.0042m, "actual", new(options.ProviderId, "Http", "billed-model"));

    private static IOptions<ReviewCompletionSettings> CompletionSettings(string primaryDialect)
    {
        var settings = new ReviewCompletionSettings();
        settings.Providers["primary"] = new()
        {
            Dialect = primaryDialect, TimeoutSeconds = 100, BaseUrl = "https://example.invalid", ApiKey = "fixture-key", Model = "fixture-model",
        };
        settings.Providers["fallback"] = new() { Dialect = "scripted", TimeoutSeconds = 240 };
        settings.Chains[Chain] = [new() { Provider = "primary" }, new() { Provider = "fallback", Transport = "Seat" }];
        return Options.Create(settings);
    }

    private static ServiceProvider CreateServices(string connection, FakeTimeProvider clock, ScriptedCompletions model,
        IOptions<ReviewCompletionSettings>? settings = null, ICompletionModel? primary = null,
        Action<IServiceCollection>? configure = null)
    {
        var host = new ScriptedCodeHost();
        host.Open(57, "Fixture change", "fixture-author", new string('a', 40), new string('b', 40), [], "");
        var services = new ServiceCollection()
            .AddLogging()
            .AddScoped(_ => new AppDbContext(TestDbFixture.CreateDbContextOptions(connection)))
            .AddSingleton<ICodeHost>(host)
            .AddSingleton<IEventBus, MockEventBus>()
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton<CodeHostRouter>()
            .AddScoped<ReviewFindingSync>()
            .AddSingleton<ReviewWorkflowService>()
            .AddSingleton<IReviewTaskGateway, ReviewDelegationRunnerApiTests.ScriptedTaskGateway>()
            .AddSingleton<ReviewExecutorSignal>()
            .AddSingleton(Options.Create(new ReviewExecutorSettings { LeaseSeconds = 300 }))
            .AddSingleton(Options.Create(new ReviewSettings()))
            .AddSingleton(Options.Create(new ReviewPolicySettings()))
            .AddSingleton(settings ?? CompletionSettings("scripted"))
            .AddSingleton<ICompletionModel>(model)
            .AddSingleton<CompletionChain>();
        services.Configure<ReviewCodeHostSettings>(options => options.ApplyDefaults());
        if (primary is not null)
            services.AddSingleton(primary);
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static async Task<Guid> QueueAsync(ServiceProvider services, FakeTimeProvider clock, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = clock.GetUtcNow().UtcDateTime;
        var revisionId = Guid.NewGuid();
        var workflow = new WorkflowDefinition("verifier-recovery-fixture", 1, [],
            [
                new(Collate, ReviewNodeKind.Code, "CollateFindings", null, new Dictionary<string, object?>()),
                new(Verify, ReviewNodeKind.Completion, "VerifyFindings", null,
                    new Dictionary<string, object?> { ["chain"] = Chain, ["onFailure"] = "continue" }),
                new(Gate, ReviewNodeKind.Gate, null, null, new Dictionary<string, object?>()),
            ],
            [new(Collate, Verify, null, null, null, null), new(Verify, Gate, null, null, null, null)]);
        db.ReviewWorkflowRevisions.Add(new ReviewWorkflowRevision
        {
            Id = revisionId, Name = workflow.Name, Hash = workflow.Hash(), CreatedAt = now,
            GraphJson = JsonSerializer.Serialize(ReviewWorkflowService.ToDto(workflow, revisionId), ReviewWorkflowService.GraphJsonOptions),
        });
        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 57, Title = "Fixture change",
            BaseRef = "main", BaseSha = new string('a', 40), HeadRef = "fixture", HeadSha = new string('b', 40), CreatedAt = now,
        };
        var id = Guid.NewGuid();
        var candidate = new FindingCandidate("C1", "fixture", "fixture", ReviewSeverity.Major, 1, "fixture.cs", 1, null,
            true, "anchor", "Fixture finding", "Fixture body", null, [], null);
        db.ReviewRuns.Add(new ReviewRun
        {
            Id = id, SubjectId = subject.Id, Subject = subject, Status = ReviewRunStatus.Queued, Stage = ReviewStage.Collate,
            WorkflowName = workflow.Name, WorkflowRevisionId = revisionId, WorkflowHash = workflow.Hash(), StartedAt = now, UpdatedAt = now,
            Iterations = [new() { Id = Guid.NewGuid(), RunId = id, Iteration = 1, Round = 1, BaseSha = subject.BaseSha, HeadSha = subject.HeadSha, StartedAt = now }],
            Nodes =
            [
                new() { Id = Guid.NewGuid(), RunId = id, Iteration = 1, Sequence = 1, NodeId = Collate,
                    Kind = ReviewNodeKind.Code, Status = ReviewNodeStatus.Succeeded, CompletedAt = now,
                    OutputJson = ReviewWalk.ToJson(new CollateOutput([candidate], [], [])) },
            ],
        });
        await db.SaveChangesAsync(ct);
        return id;
    }

    private static async Task<ReviewRun> ReadAsync(ServiceProvider services, Guid id, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.ReviewRuns.AsNoTracking().Include(run => run.Nodes).SingleAsync(run => run.Id == id, ct);
    }

    private sealed class BilledChatHandler : HttpMessageHandler
    {
        public string Body { get; set; } = "";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Body, Encoding.UTF8, "application/json"),
            };
            response.Headers.Add(OpenAiChatCompletionModel.CostHeader, "0.0042");
            return Task.FromResult(response);
        }
    }
}

using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #279: a reviewer call a push supersedes is stopped, and the usage it spent so far is returned for its retired execution:
/// what its stream reported (priced like a capped call), an estimate flagged as one when the stream had reported nothing yet, and
/// nothing when it never reached its model call or its walk already took the result. The CLI is a fake: no process starts.
/// </summary>
[Category("Unit")]
public class ReviewSupersededUsageTests
{
    private const string Usage1 = """{"type":"assistant","message":{"id":"m1","model":"claude-opus-5-5","content":[{"type":"text","text":"Reading the diff."}],"usage":{"input_tokens":100,"cache_read_input_tokens":500,"output_tokens":20}}}""";
    private const string Usage2 = """{"type":"assistant","message":{"id":"m2","model":"claude-opus-5-5","content":[{"type":"tool_use","name":"Grep"}],"usage":{"input_tokens":100,"cache_read_input_tokens":500,"output_tokens":20}}}""";

    [Test]
    public async Task A_call_superseded_mid_stream_is_stopped_and_keeps_the_usage_its_stream_reported()
    {
        var root = NewRoot();
        var streamed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cli = new FakeCli(async request =>
        {
            await request.CaptureEventLineAsync!("""{"type":"system","subtype":"init"}""");
            await request.CaptureEventLineAsync(Usage1);
            await request.CaptureEventLineAsync(Usage2);
            streamed.SetResult();
            return await StoppedAsync(request);
        });
        await using var runner = Runner(cli, root, PriceTable());
        try
        {
            var request = Group("security");
            var started = await runner.RunAsync(request, CancellationToken.None);
            await streamed.Task.WaitAsync(TimeSpan.FromSeconds(30));

            var usage = (await runner.StopAsync(started.Handle!, CancellationToken.None)).ShouldNotBeNull();

            usage.InputTokens.ShouldBe(1_200, "both turns' input, the cache reads included");
            usage.CacheReadTokens.ShouldBe(1_000);
            usage.UncachedInputTokens.ShouldBe(200);
            usage.OutputTokens.ShouldBe(40);
            usage.CostSource.ShouldBe(ReviewModelPricing.PriceTable, "measured tokens priced by the table");
            usage.CostUsd.ShouldBeGreaterThan(0m);
            usage.Turns.ShouldBe(2);
            (await runner.RunAsync(request with { Handle = started.Handle }, CancellationToken.None)).Status
                .ShouldBe(ReviewAgentStatus.Pending, "a stopped call never completes a poll: its walk is superseded");
            (await runner.StopAsync(started.Handle!, CancellationToken.None)).ShouldBeNull("each handle is stopped once");
        }
        finally
        {
            Delete(root);
        }
    }

    [Test]
    public async Task A_call_stopped_before_its_stream_reported_a_turn_keeps_an_estimate_from_its_prompt()
    {
        var root = NewRoot();
        var launched = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cli = new FakeCli(request =>
        {
            launched.SetResult(request.Prompt);
            return StoppedAsync(request);
        });
        await using var runner = Runner(cli, root, null);
        try
        {
            var started = await runner.RunAsync(Group("security"), CancellationToken.None);
            await launched.Task.WaitAsync(TimeSpan.FromSeconds(30));

            var usage = (await runner.StopAsync(started.Handle!, CancellationToken.None)).ShouldNotBeNull();

            usage.InputTokens.ShouldBeGreaterThan(0, "the prompt was sent, so it is not recorded as 0");
            usage.UncachedInputTokens.ShouldBe(usage.InputTokens);
            usage.OutputTokens.ShouldBe(0);
            usage.CostSource.ShouldBe(ReviewModelPricing.Estimate, "estimated, not measured, and flagged as such");
            CliReviewAgentRunner.EstimatedTokens(4_001).ShouldBe(1_001, "about four characters a token, rounded up");
        }
        finally
        {
            Delete(root);
        }
    }

    [Test]
    public async Task A_call_waiting_for_a_slot_spent_nothing_and_a_call_its_walk_took_is_not_counted_twice()
    {
        var root = NewRoot();
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cli = new FakeCli(async request =>
        {
            if (request.Prompt.Contains("qqtaken", StringComparison.Ordinal))
                return new ClaudeCliResult("@abf 1 review-findings/1.0\n=== checks\nSEED-0001 pass\n=== end\n", "claude-opus-5-5", 900, 30, 0.2m);
            holding.TrySetResult();
            return await StoppedAsync(request);
        });
        await using var runner = Runner(cli, root, null, maxParallel: 1);
        try
        {
            var first = await runner.RunAsync(Group("security"), CancellationToken.None);
            await holding.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var queued = Group("naming");
            var second = await runner.RunAsync(queued, CancellationToken.None);

            (await runner.StopAsync(second.Handle!, CancellationToken.None)).ShouldBeNull("it never reached its model call");
            await runner.Completion(second.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));
            (await runner.RunAsync(queued with { Handle = second.Handle }, CancellationToken.None)).Status.ShouldBe(ReviewAgentStatus.Pending);
            cli.Requests.Count.ShouldBe(1, "the abandoned call never launched");
            (await runner.StopAsync(first.Handle!, CancellationToken.None)).ShouldNotBeNull();

            var taken = Group("qqtaken");
            var third = await runner.RunAsync(taken, CancellationToken.None);
            await runner.Completion(third.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));
            (await runner.RunAsync(taken with { Handle = third.Handle }, CancellationToken.None)).Status.ShouldBe(ReviewAgentStatus.Completed);
            // CARD-2316 (D-11): a taken call is billed by the commit that closes its item, after which Refresh no longer lists it; while
            // it is still listed its receipt never committed, so the stop returns its usage, once.
            (await runner.StopAsync(third.Handle!, CancellationToken.None)).ShouldNotBeNull("its receipt may not have committed").CostUsd.ShouldBe(0.2m);
            (await runner.StopAsync(third.Handle!, CancellationToken.None)).ShouldBeNull("each handle is stopped once");
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>
    /// CARD-2316 (D-10): a launch under a reserved handle runs under that handle, and a second launch with the same reservation (the
    /// walk lost its acknowledgement and asks again) polls the call already running instead of paying for it twice.
    /// </summary>
    [Test]
    public async Task C2316_a_reserved_cli_launch_runs_once_under_its_reserved_handle()
    {
        var root = NewRoot();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cli = new FakeCli(async _ =>
        {
            await release.Task.WaitAsync(TimeSpan.FromSeconds(30));
            return new ClaudeCliResult(TakenAnswer, "claude-opus-5-5", 900, 30, 0.2m);
        });
        await using var runner = Runner(cli, root, null);
        try
        {
            var request = Group("security");
            var reserved = ((IReviewAgentRunner)runner).ReserveHandle(request);
            reserved.ShouldNotBeNull().ShouldStartWith(CliReviewAgentRunner.HandlePrefix);
            var reservedRequest = request with { ReservedHandle = reserved };

            var started = await runner.RunAsync(reservedRequest, CancellationToken.None);
            (started.Status, started.Handle).ShouldBe((ReviewAgentStatus.Pending, reserved), "the call runs under the handle the walk committed");
            var again = await runner.RunAsync(reservedRequest, CancellationToken.None);
            (again.Status, again.Handle).ShouldBe((ReviewAgentStatus.Pending, reserved), "a second launch under the reservation polls the first");

            release.SetResult();
            await runner.Completion(reserved!)!.WaitAsync(TimeSpan.FromSeconds(30));
            (await runner.RunAsync(reservedRequest, CancellationToken.None)).Status.ShouldBe(ReviewAgentStatus.Completed);
            cli.Requests.Count.ShouldBe(1, "one paid call");
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>
    /// CARD-2316 (D-11): a call its walk polled to completion (taken) whose receipt never committed is still open when Refresh retires
    /// it, so its stop returns the completed call's usage; a second stop returns nothing.
    /// </summary>
    [Test]
    public async Task C2316_stopping_a_taken_cli_call_returns_its_usage_once()
    {
        var root = NewRoot();
        var cli = new FakeCli(_ => Task.FromResult(new ClaudeCliResult(TakenAnswer, "claude-opus-5-5", 900, 30, 0.2m)));
        await using var runner = Runner(cli, root, null);
        try
        {
            var request = Group("security");
            var started = await runner.RunAsync(request, CancellationToken.None);
            await runner.Completion(started.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));
            var taken = await runner.RunAsync(request with { Handle = started.Handle }, CancellationToken.None);
            taken.Status.ShouldBe(ReviewAgentStatus.Completed);
            var polled = taken.Usage.ShouldNotBeNull();

            var usage = (await runner.StopAsync(started.Handle!, CancellationToken.None)).ShouldNotBeNull("a taken call's receipt may not have committed");
            (usage.InputTokens, usage.OutputTokens, usage.CostUsd).ShouldBe((polled.InputTokens, polled.OutputTokens, polled.CostUsd));
            (await runner.StopAsync(started.Handle!, CancellationToken.None)).ShouldBeNull("each handle is stopped once");
            cli.Requests.Count.ShouldBe(1);
        }
        finally
        {
            Delete(root);
        }
    }

    private const string TakenAnswer = "@abf 1 review-findings/1.0\n=== checks\nSEED-0001 pass\n=== end\n";

    [Test]
    public void A_stopped_calls_unpriced_tokens_take_the_rate_a_recent_call_of_the_model_paid()
    {
        // Weighed as Claude prices tokens: 1,000 fresh + 1.25 x 400 written + 0.1 x 10,000 read + 5 x 300 output = 4,000 units for $0.40.
        var sample = new ReviewPricedCallSample(0.40m, 11_400, 300, 10_000, 400, 1_000);
        var stopped = new ReviewAgentUsage("claude-cli", "claude-opus-5-5", ReviewTransport.OneShot, 2_200, 100, 0m, "actual")
        {
            CacheReadTokens = 2_000, CacheWriteTokens = 0, UncachedInputTokens = 200,
        };

        ReviewModelPricing.EstimateCost(sample, stopped).ShouldBe(0.09m, "200 + 200 + 500 = 900 units at $0.0001 a unit");
        ReviewModelPricing.EstimateCost(sample, stopped with { CacheReadTokens = null, UncachedInputTokens = null })
            .ShouldBe(0.27m, "no split recorded: all 2,200 input tokens count as fresh");
        ReviewModelPricing.EstimateCost(sample with { InputTokens = 0, OutputTokens = 0, CacheReadTokens = null, CacheWriteTokens = null, UncachedInputTokens = null },
            stopped).ShouldBe(0m, "a sample that weighs nothing gives no rate");
        ReviewModelPricing.Describe([new(ReviewModelPricing.Estimate, null, 2, 0.1m), new(ReviewModelPricing.Cli, null, 1, 0.2m)], n => n.ToString())
            .ShouldBe("1 CLI, 2 estimated");
        new ReviewCallLimits(null, null, null, null).Reached(ReviewCallLimits.Superseded).ShouldBe("superseded by a push");
    }

    /// <summary>
    /// GitHub #279 follow-up, point 3: Claude Code had sent the tool results of its latest turn back, so a request was in flight when the
    /// push stopped it. That turn is counted too: the latest turn's input read again from the cache, plus its output and the tool
    /// results as fresh input; the usage is then flagged as an estimate.
    /// </summary>
    [Test]
    public async Task A_call_stopped_with_a_request_in_flight_also_counts_an_estimate_of_that_turn()
    {
        var root = NewRoot();
        var streamed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var results = """{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"t1","content":[{"type":"text","text":"__RESULT__"}]}]}}"""
            .Replace("__RESULT__", new string('x', 400), StringComparison.Ordinal);
        var cli = new FakeCli(async request =>
        {
            await request.CaptureEventLineAsync!(Usage1);
            await request.CaptureEventLineAsync(Usage2);
            await request.CaptureEventLineAsync(results);
            streamed.SetResult();
            return await StoppedAsync(request);
        });
        await using var runner = Runner(cli, root, PriceTable());
        try
        {
            var started = await runner.RunAsync(Group("security"), CancellationToken.None);
            await streamed.Task.WaitAsync(TimeSpan.FromSeconds(30));

            var usage = (await runner.StopAsync(started.Handle!, CancellationToken.None)).ShouldNotBeNull();

            // Measured: 1,200 in (1,000 cache read), 40 out. In flight: m2's 600 input read again, its 20 output + 100 for 400 characters fresh.
            usage.InputTokens.ShouldBe(1_920);
            usage.CacheReadTokens.ShouldBe(1_600);
            usage.UncachedInputTokens.ShouldBe(320);
            usage.OutputTokens.ShouldBe(40, "the turn in flight wrote nothing yet");
            usage.CostSource.ShouldBe(ReviewModelPricing.Estimate, "part of it is estimated");
            usage.CostTable.ShouldBeNull();
            usage.CostUsd.ShouldBeGreaterThan(0m);
        }
        finally
        {
            Delete(root);
        }

        var live = new ReviewCliLiveUsage();
        live.Capture(Usage1);
        live.InFlight.ShouldBeNull("no tool results were sent back");
        live.Capture(results);
        live.InFlight.ShouldBe((600L, 120L));
        live.Capture(Usage2);
        live.InFlight.ShouldBeNull("the next assistant message answered the request");
    }

    /// <summary>
    /// GitHub #279 follow-up, point 2: tokens with no price table and no earlier priced call of the model are priced at
    /// <c>Review:Agents:EstimatePricePerMillionUsd</c>, weighed like the sample rate; a rate of 0 or less is refused at startup.
    /// </summary>
    [Test]
    public void Tokens_nothing_prices_take_the_configured_estimate_rate_which_must_be_above_zero()
    {
        var stopped = new ReviewAgentUsage("claude-cli", "never-priced", ReviewTransport.OneShot, 2_200, 100, 0m, "actual")
        {
            CacheReadTokens = 2_000, CacheWriteTokens = 0, UncachedInputTokens = 200,
        };
        ReviewModelPricing.EstimateCost(3m, stopped).ShouldBe(0.0027m, "200 + 0.1 x 2,000 + 5 x 100 = 900 units at $3 a million");
        ReviewModelPricing.EstimateCost(0m, stopped).ShouldBe(0m);
        new ReviewAgentSettings().EstimatePricePerMillionUsd.ShouldBe(3m);
        new ReviewAgentSettings().TransportProblems().ShouldBeEmpty();
        new ReviewAgentSettings { EstimatePricePerMillionUsd = 0m }.TransportProblems()
            .ShouldContain(p => p.StartsWith("Review:Agents:EstimatePricePerMillionUsd 0 must be above 0", StringComparison.Ordinal));
    }

    /// <summary>
    /// GitHub #279 follow-up, point 1: a delegated reviewer's stop reads what its retired task recorded; a task a session took that
    /// recorded nothing is estimated from its prompt's length and flagged; one no session took, or an unknown handle, spent nothing.
    /// </summary>
    [Test]
    public async Task A_stopped_delegated_reviewer_returns_what_its_task_recorded_or_an_estimate_of_the_prompt_it_was_sent()
    {
        var gateway = new Tasks();
        var runner = new DelegationReviewAgentRunner(null!, gateway, Options.Create(new ReviewAgentSettings()), TimeProvider.System,
            NullLogger<DelegationReviewAgentRunner>.Instance);
        var now = DateTime.UtcNow;
        ReviewTaskState Task(long input, long output, decimal cost, DateTime? dispatched, int chars) => new(Guid.NewGuid(), AgentTaskStatus.Canceled,
            null, null, null, AgentKind.ClaudeCode, AgentModelLevel.High, "opus", input, output, cost, now, now, dispatched, chars);

        var spent = gateway.Add(Task(9_000, 700, 0.31m, now, 4_000));
        var usage = (await runner.StopAsync(spent.Id.ToString("D"), CancellationToken.None)).ShouldNotBeNull();
        (usage.InputTokens, usage.OutputTokens, usage.CostUsd, usage.CostSource, usage.Model, usage.Transport)
            .ShouldBe((9_000L, 700L, 0.31m, (string?)null, (string?)"opus", ReviewTransport.Seat));

        var silent = gateway.Add(Task(0, 0, 0m, now, 4_000));
        usage = (await runner.StopAsync(silent.Id.ToString("D"), CancellationToken.None)).ShouldNotBeNull();
        (usage.InputTokens, usage.OutputTokens, usage.CostUsd, usage.CostSource).ShouldBe((1_000L, 0L, 0m, (string?)ReviewModelPricing.Estimate),
            "the prompt was sent: about four characters a token; the service prices it");

        (await runner.StopAsync(gateway.Add(Task(0, 0, 0m, null, 4_000)).Id.ToString("D"), CancellationToken.None)).ShouldBeNull("no session took it");
        (await runner.StopAsync(Guid.NewGuid().ToString("D"), CancellationToken.None)).ShouldBeNull("unknown");
        (await runner.StopAsync("not-a-task", CancellationToken.None)).ShouldBeNull();
    }

    private sealed class Tasks : IReviewTaskGateway
    {
        private readonly Dictionary<Guid, ReviewTaskState> _states = [];

        public ReviewTaskState Add(ReviewTaskState state) => _states[state.Id] = state;

        public Task EnsureHeadAsync(string repoPath, ReviewHost host, int? prNumber, string headSha, CancellationToken ct) => Task.CompletedTask;

        public Task<Guid> CreateAsync(CreateAgentTaskRequest request, Guid? projectId, string callerDirectory, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ReviewTaskState?> ReadAsync(Guid taskId, CancellationToken ct) => Task.FromResult(_states.GetValueOrDefault(taskId));

        public Task CancelAsync(Guid taskId, string reason, CancellationToken ct) => Task.CompletedTask;
    }

    private static IOptions<ReviewSettings> PriceTable()
    {
        var review = new ReviewSettings();
        review.Providers["claude-cli"] = new ReviewProviderPriceSettings
        {
            Prices = { [ReviewProviderPriceSettings.AnyModel] = new() { Input = 5m, Output = 25m, CacheRead = 0.5m } },
        };
        return Options.Create(review);
    }

    private static async Task<ClaudeCliResult> StoppedAsync(ClaudeCliRequest request)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, request.Stop).WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (OperationCanceledException)
        {
        }

        request.Stop.IsCancellationRequested.ShouldBeTrue("the stop ended the call");
        throw new ClaudeCliException("stopped", ClaudeCliFailureKind.Capped);
    }

    private static CliReviewAgentRunner Runner(IClaudeCli cli, string root, IOptions<ReviewSettings>? review, int maxParallel = 4) =>
        new(cli, new NoCheckout(), Options.Create(new ReviewAgentSettings { Cli = { CostBasis = "actual", MaxParallel = maxParallel } }),
            TimeProvider.System, NullLogger<CliReviewAgentRunner>.Instance, root, review: review,
            reviewers: Options.Create(new ReviewReviewerSettings { PrefixWarmup = ReviewReviewerSettings.PrefixWarmupOff }));

    private static ReviewAgentRequest Group(string group) => new(
        Guid.NewGuid(), 1, 1, group, $"## Checks\n### SEED-0001\nLook for {group} problems.\n", $"{group}-hash", ["SEED-0001"], "acme/widgets", 7,
        new string('b', 40), 1, Tier: "deep");

    private static string NewRoot() => Path.Combine(Path.GetTempPath(), "antiphon-review-cli-tests", Guid.NewGuid().ToString("N"));

    /// <summary>
    /// The runner removes a stopped call's work folder in the background, so a folder can vanish while this walks the tree
    /// (DirectoryNotFoundException mid-delete); try again until the root is gone.
    /// </summary>
    private static void Delete(string root)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 20)
            {
                Thread.Sleep(50);
            }
        }
    }

    private sealed class FakeCli(Func<ClaudeCliRequest, Task<ClaudeCliResult>> answer) : IClaudeCli
    {
        public List<ClaudeCliRequest> Requests { get; } = [];

        public Task<ClaudeCliResult> RunAsync(ClaudeCliRequest request, CancellationToken ct)
        {
            lock (Requests)
                Requests.Add(request);
            return answer(request);
        }
    }

    private sealed class NoCheckout : IReviewCheckout
    {
        public Task AddAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string headSha, string directory, CancellationToken ct) =>
            throw new InvalidOperationException("no repo row, no checkout");

        public Task RemoveAsync(string repoPath, string directory, CancellationToken ct) => Task.CompletedTask;
    }
}

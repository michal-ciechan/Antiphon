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
            (await runner.StopAsync(third.Handle!, CancellationToken.None)).ShouldBeNull("its walk already recorded the usage");
        }
        finally
        {
            Delete(root);
        }
    }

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

    private static void Delete(string root)
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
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

using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #162: the one-shot CLI reviewers of one iteration share a byte-identical prompt prefix (the CLI's system prompt with
/// its working directory, the brief, the pack's shared prefix), so a provider prompt cache keyed by the exact prefix bytes serves
/// the second reviewer from the first one's entry; the prefix warm-up starts the others after the first one's first output, and
/// each call records its cache read, write and uncached input. The CLI is a fake that simulates such a cache: no process starts.
/// </summary>
[Category("Unit")]
public class ReviewPromptPrefixCacheTests
{
    private const string Findings = "@abf 1 review-findings/1.0\n=== checks\nSEED-0001 pass\n=== end\n";
    private static readonly Guid RunId = Guid.Parse("0b8c4b8e-4c38-4d0e-9a51-6f1f7c2e9d10");

    /// <summary>The pack's shared prefix (ReviewSelectionSteps): the same bytes for every reviewer group of the iteration.</summary>
    private static readonly string SharedPack = "## Pull request\nLease fix\n\n## Diff\n"
        + string.Join("\n", Enumerable.Range(0, 300).Select(i => $"+ shared diff line {i}")) + "\n\n";

    [Test]
    public async Task Two_reviewers_of_one_iteration_run_one_after_the_other_read_the_shared_prefix_from_the_provider_cache()
    {
        var root = NewRoot();
        var cli = new PromptCachingCli();
        using var runner = Runner(cli, root, new ReviewReviewerSettings { PrefixWarmup = "off" });
        try
        {
            var security = await RunToEndAsync(runner, Group("security", "SEED-0001"));
            var style = await RunToEndAsync(runner, Group("style", "SEED-0002"));

            var (first, second) = (cli.Calls[0], cli.Calls[1]);
            second.Request.WorkingDirectory.ShouldBe(first.Request.WorkingDirectory, "one working folder per run iteration");
            first.Request.Prompt.ShouldNotBe(second.Request.Prompt, "each group still gets its own checks");
            var prefix = SharedPrefixBytes(second.Request);
            prefix.ShouldBeGreaterThan(SharedPack.Length, "the system prompt and the brief come first, then the pack's shared prefix");

            security.CacheReadTokens.ShouldBe(0, "nothing was cached before the first call");
            security.CacheWriteTokens.ShouldBe(first.Bytes.Length);
            style.CacheReadTokens.ShouldNotBeNull().ShouldBeGreaterThanOrEqualTo(prefix,
                "the second reviewer reads the system prompt, the brief and the shared pack prefix from the cache");
            style.CacheWriteTokens.ShouldBe(second.Bytes.Length - style.CacheReadTokens!.Value);
            style.UncachedInputTokens.ShouldBe(0);
            style.InputTokens.ShouldBe(second.Bytes.Length);
        }
        finally
        {
            await runner.DisposeAsync();
            Delete(root);
        }
    }

    [Test]
    public async Task Started_together_the_others_wait_for_the_first_output_and_then_read_the_prefix_unless_the_warmup_is_off()
    {
        // auto: both start at once; the second follows the first one's first output event, by when the prefix is cached.
        var root = NewRoot();
        var cli = new PromptCachingCli();
        using (var runner = Runner(cli, root, new ReviewReviewerSettings { PrefixWarmupMaxWaitSeconds = 60 }))
        {
            var started = new[] { await runner.RunAsync(Group("security", "SEED-0001"), CancellationToken.None),
                await runner.RunAsync(Group("style", "SEED-0002"), CancellationToken.None) };
            var usage = await Task.WhenAll(started.Select((s, i) => UsageAsync(runner, i == 0 ? Group("security", "SEED-0001") : Group("style", "SEED-0002"), s.Handle!)));

            cli.Events.ShouldBe(["start security", "output security", "start style", "output style"], "the second starts after the first's output");
            usage[1].CacheReadTokens.ShouldNotBeNull().ShouldBeGreaterThanOrEqualTo(SharedPrefixBytes(cli.Calls[1].Request));
            await runner.DisposeAsync();
        }

        // off: both start at once and both reach the provider before either is processed, so both write the whole prefix.
        var parallel = new PromptCachingCli { Arrivals = 2 };
        using (var runner = Runner(parallel, root, new ReviewReviewerSettings { PrefixWarmup = "OFF" }))
        {
            var started = new[] { await runner.RunAsync(Group("security", "SEED-0001"), CancellationToken.None),
                await runner.RunAsync(Group("style", "SEED-0002"), CancellationToken.None) };
            var usage = await Task.WhenAll(started.Select((s, i) => UsageAsync(runner, i == 0 ? Group("security", "SEED-0001") : Group("style", "SEED-0002"), s.Handle!)));

            parallel.Events.Take(2).Order().ShouldBe(["start security", "start style"]);
            usage.Select(u => u.CacheReadTokens).ShouldBe(new long?[] { 0, 0 }, "concurrent calls all write");
            await runner.DisposeAsync();
        }

        Delete(root);
    }

    [Test]
    public async Task A_first_reviewer_with_no_output_holds_the_others_back_only_for_the_warmup_wait()
    {
        var root = NewRoot();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cli = new PromptCachingCli { HoldFirst = release.Task, Silent = true };
        using var runner = Runner(cli, root, new ReviewReviewerSettings { PrefixWarmupMaxWaitSeconds = 1 });
        try
        {
            var first = await runner.RunAsync(Group("security", "SEED-0001"), CancellationToken.None);
            var second = await runner.RunAsync(Group("style", "SEED-0002"), CancellationToken.None);

            await UsageAsync(runner, Group("style", "SEED-0002"), second.Handle!);
            cli.Events.ShouldBe(["start security", "start style", "output style"],
                "the second started after the 1 s wait while the first still had no output");
            release.SetResult();
            await UsageAsync(runner, Group("security", "SEED-0001"), first.Handle!);
        }
        finally
        {
            release.TrySetResult();
            await runner.DisposeAsync();
            Delete(root);
        }
    }

    [Test]
    public void The_footer_shows_the_prompt_cache_once_a_call_recorded_it()
    {
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var iteration = new ReviewIteration { Iteration = 1, Round = 1, StartedAt = now.AddSeconds(-30) };
        ReviewNodeExecution Reviewer(string group, long? read, long? write, long? uncached) => new()
        {
            Id = Guid.NewGuid(), NodeId = "reviewer", ItemKey = group, Iteration = 1, Status = ReviewNodeStatus.Succeeded,
            Model = "claude-opus-5-5", InputTokens = 90_000, OutputTokens = 2_000, CostUsd = 0.3m, CostBasis = "actual",
            PromptCacheReadTokens = read, PromptCacheWriteTokens = write, UncachedInputTokens = uncached,
        };
        var run = new ReviewRun { Id = Guid.NewGuid(), Round = 1, StartedAt = now.AddSeconds(-60), Iterations = [iteration] };
        run.Nodes.Add(Reviewer("security", 0, 89_000, 1_000));
        run.Nodes.Add(Reviewer("style", 84_000, 5_000, 1_000));
        run.Nodes.Add(Reviewer("older", null, null, null));
        var display = ReviewCostDisplay.For(new ReviewPolicySettings { ShowCost = "footer" });

        var footer = ReviewRunUsage.From(run, iteration, now).Footer(display, "publish", 1, null);

        footer.ShouldContain(" · prompt cache: 84,000 read, 94,000 written, 2,000 uncached · ");
        run.Nodes.RemoveAll(n => n.ItemKey != "older");
        ReviewRunUsage.From(run, iteration, now).Footer(display, "publish", 1, null).ShouldNotContain("prompt cache",
            Case.Sensitive, "no recorded prompt cache use keeps the footer as it was");
    }

    [Test]
    public void An_unknown_prefix_warmup_or_a_negative_wait_stops_startup()
    {
        ReviewReviewerSettingsValidator.Problems(new ReviewReviewerSettings(), new ReviewAgentSettings()).ShouldBeEmpty();
        new ReviewReviewerSettings().WarmsPrefix.ShouldBeTrue("auto is the default");
        new ReviewReviewerSettings { PrefixWarmup = " Off " }.WarmsPrefix.ShouldBeFalse();

        var problems = ReviewReviewerSettingsValidator.Problems(new ReviewReviewerSettings { PrefixWarmup = "eager", PrefixWarmupMaxWaitSeconds = -1 },
            new ReviewAgentSettings());

        problems.ShouldBe([
            "Review:Reviewers:PrefixWarmup 'eager' is not known; use 'auto' (the default) or 'off'.",
            "Review:Reviewers:PrefixWarmupMaxWaitSeconds must not be negative.",
        ]);
    }

    /// <summary>The bytes ahead of the end of the pack's shared prefix: the CLI's system prompt, the brief, and the shared pack.</summary>
    private static int SharedPrefixBytes(ClaudeCliRequest request)
    {
        var end = request.Prompt.IndexOf(SharedPack.TrimEnd(), StringComparison.Ordinal);
        end.ShouldBeGreaterThan(0, "the pack is inline");
        return Encoding.UTF8.GetByteCount(PromptCachingCli.SystemPrompt(request) + request.Prompt[..(end + SharedPack.TrimEnd().Length)]);
    }

    private static CliReviewAgentRunner Runner(IClaudeCli cli, string root, ReviewReviewerSettings reviewers) =>
        new(cli, new NoCheckout(), Options.Create(new ReviewAgentSettings { Cli = { CostBasis = "actual" } }), TimeProvider.System,
            NullLogger<CliReviewAgentRunner>.Instance, root, reviewers: Options.Create(reviewers));

    private static async Task<ReviewAgentUsage> RunToEndAsync(CliReviewAgentRunner runner, ReviewAgentRequest request)
    {
        var started = await runner.RunAsync(request, CancellationToken.None);
        return await UsageAsync(runner, request, started.Handle!);
    }

    private static async Task<ReviewAgentUsage> UsageAsync(CliReviewAgentRunner runner, ReviewAgentRequest request, string handle)
    {
        await runner.Completion(handle)!.WaitAsync(TimeSpan.FromSeconds(30));
        var done = await runner.RunAsync(request with { Handle = handle }, CancellationToken.None);
        done.Status.ShouldBe(ReviewAgentStatus.Completed);
        return done.Usage.ShouldNotBeNull();
    }

    /// <summary>One reviewer group of iteration 2: the shared pack prefix, then the group's own checks.</summary>
    private static ReviewAgentRequest Group(string group, string check) => new(
        RunId, 2, 1, group, SharedPack + $"## Checks\n### {check}\nLook for {group} problems in the diff.\n", $"{group}-pack-hash-0123", [check],
        "acme/widgets", 7, new string('b', 40), 1, Tier: "deep");

    private static string NewRoot() => Path.Combine(Path.GetTempPath(), "antiphon-review-cli-tests", Guid.NewGuid().ToString("N"));

    private static void Delete(string root)
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    /// <summary>
    /// A CLI whose provider keeps a prompt cache keyed by the exact prefix bytes of each request (the CLI's system prompt, which
    /// names the working directory and model, then the prompt): a call reads the longest prefix it shares with a request the
    /// provider has already processed, and writes the rest. A request is processed when its first output event is emitted.
    /// </summary>
    private sealed class PromptCachingCli : IClaudeCli
    {
        private readonly List<byte[]> _processed = [];
        private readonly TaskCompletionSource _allArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<(ClaudeCliRequest Request, byte[] Bytes)> Calls { get; } = [];
        public List<string> Events { get; } = [];

        /// <summary>When set, each call waits (up to 10 s) until this many calls have reached the provider before it is processed.</summary>
        public int Arrivals { get; init; }

        /// <summary>When set, the first call emits no output and ends only when this task completes.</summary>
        public Task? HoldFirst { get; init; }

        public bool Silent { get; init; }

        public static string SystemPrompt(ClaudeCliRequest request) =>
            $"You are a coding agent.\n<env>\nWorking directory: {request.WorkingDirectory}\nModel: {request.Model}\n" +
            $"Tools: {string.Join(",", request.Tools)}\n</env>\n";

        public async Task<ClaudeCliResult> RunAsync(ClaudeCliRequest request, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(SystemPrompt(request) + request.Prompt);
            var group = request.Prompt.Contains("reviewer group security", StringComparison.Ordinal) ? "security" : "style";
            long read;
            int index;
            lock (Events)
            {
                read = _processed.Select(entry => (long)CommonPrefix(entry, bytes)).DefaultIfEmpty(0).Max();
                index = Calls.Count;
                Calls.Add((request, bytes));
                Events.Add($"start {group}");
                if (Arrivals > 0 && Calls.Count >= Arrivals)
                    _allArrived.TrySetResult();
            }

            await request.CaptureEventLineAsync!("""{"type":"system","subtype":"init"}""");
            if (Arrivals > 0)
                await _allArrived.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            if (index == 0 && HoldFirst is not null)
                await HoldFirst.WaitAsync(ct);
            if (!Silent || index > 0)
            {
                lock (Events)
                {
                    _processed.Add(bytes);
                    Events.Add($"output {group}");
                }

                await request.CaptureEventLineAsync("""{"type":"assistant","message":{"id":"m1","model":"claude-opus-5-5","usage":{"input_tokens":1,"output_tokens":1}}}""");
            }

            return new ClaudeCliResult(Findings, "claude-opus-5-5", bytes.Length, 10, 0.1m)
            {
                Models = [new ClaudeCliModelUsage("claude-opus-5-5", 0, 10, read, bytes.Length - read)],
            };
        }

        private static int CommonPrefix(byte[] a, byte[] b)
        {
            var length = Math.Min(a.Length, b.Length);
            var i = 0;
            while (i < length && a[i] == b[i])
                i++;
            return i;
        }
    }

    private sealed class NoCheckout : IReviewCheckout
    {
        public Task AddAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string headSha, string directory, CancellationToken ct) =>
            throw new InvalidOperationException("no repo row, no checkout");

        public Task RemoveAsync(string repoPath, string directory, CancellationToken ct) => Task.CompletedTask;
    }
}

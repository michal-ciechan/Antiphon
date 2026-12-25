using System.Collections.Concurrent;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #330: a reviewer answer is saved as soon as the CLI returned it, before the call's transcripts and records (the heavy part) are
/// written, and a server restarted before the walk took it reads it back instead of running, and paying for, the reviewer again.
/// </summary>
[Category("Unit")]
public sealed class ReviewAgentAnswerRecoveryTests
{
    private const string Answer = "{\"schema\":\"review-findings/1\",\"findings\":[]}";

    [Test]
    public async Task C330_an_answer_is_saved_before_the_call_records_and_a_restarted_server_uses_it_instead_of_running_the_reviewer_again()
    {
        var log = new ConcurrentQueue<string>();
        var answers = new MemoryAnswers(log);
        var cli = new CountingCli(new ClaudeCliResult(Answer, "claude-opus-5-5", 1_816_382, 2_190, 3.87m, "claude-code", "2.1.3"));
        var request = Request();
        string handle;
        using (var first = Runner(cli, answers, new LoggingArtifacts(log)))
        {
            var started = await first.RunAsync(request, CancellationToken.None);
            handle = started.Handle.ShouldNotBeNull();
            await first.Completion(handle)!.WaitAsync(TimeSpan.FromSeconds(30));
        }

        var order = log.ToList();
        order.ShouldContain($"answer:{handle}");
        order.ShouldContain("artifact:output");
        order.IndexOf($"answer:{handle}").ShouldBeLessThan(order.IndexOf("artifact:output"), "the answer is saved before the call's records");
        var saved = answers.Rows[handle];
        (saved.RunId, saved.GroupKey, saved.Text, saved.CapJson).ShouldBe((request.RunId, "correctness", Answer, (string?)null));

        // A restart: the new runner knows no call; the walk polls the handle it kept.
        using var restarted = Runner(cli, answers, artifacts: null);
        var recovered = await restarted.RunAsync(request with { Handle = handle }, CancellationToken.None);
        (recovered.Status, recovered.Text, recovered.Recovered).ShouldBe((ReviewAgentStatus.Completed, Answer, true));
        var usage = recovered.Usage.ShouldNotBeNull();
        (usage.InputTokens, usage.OutputTokens, usage.CostUsd, usage.Model).ShouldBe((1_816_382L, 2_190L, 3.87m, "claude-opus-5-5"));
        cli.Calls.ShouldBe(1, "the reviewer is not run again");

        // An unknown handle, or one saved for another run, is still a lost call (GitHub #247): the walk starts it again.
        (await Should.ThrowAsync<ReviewAgentRunnerException>(() => restarted.RunAsync(request with { Handle = "cli:missing" }, CancellationToken.None)))
            .Lost.ShouldBeTrue();
        (await Should.ThrowAsync<ReviewAgentRunnerException>(() =>
            restarted.RunAsync(request with { RunId = Guid.NewGuid(), Handle = handle }, CancellationToken.None))).Lost.ShouldBeTrue();
    }

    /// <summary>
    /// CARD-2316 (D-11): Refresh retires an open reviewer item after a restart. The new runner holds no call for its handle, so the stop
    /// reads the answer saved for that run and returns its usage, once; a handle saved for another run returns nothing.
    /// </summary>
    [Test]
    public async Task C2316_stop_after_a_restart_returns_the_saved_answer_usage_once()
    {
        var log = new ConcurrentQueue<string>();
        var answers = new MemoryAnswers(log);
        var cli = new CountingCli(new ClaudeCliResult(Answer, "claude-opus-5-5", 1_816_382, 2_190, 3.87m, "claude-code", "2.1.3"));
        var request = Request();
        string handle;
        using (var first = Runner(cli, answers, artifacts: null))
        {
            var started = await first.RunAsync(request, CancellationToken.None);
            handle = started.Handle.ShouldNotBeNull();
            await first.Completion(handle)!.WaitAsync(TimeSpan.FromSeconds(30));
        }

        var saved = answers.Rows[handle];
        answers.Rows["cli:other-run"] = new ReviewAgentAnswer
        {
            Handle = "cli:other-run", RunId = Guid.NewGuid(), GroupKey = saved.GroupKey, Text = saved.Text, UsageJson = saved.UsageJson,
            CreatedAt = saved.CreatedAt,
        };

        using var restarted = Runner(cli, answers, artifacts: null);
        IReviewAgentRunner stopper = restarted;
        var usage = (await stopper.StopAsync(request.RunId, handle, CancellationToken.None)).ShouldNotBeNull("the answer saved for this run");
        (usage.InputTokens, usage.OutputTokens, usage.CostUsd).ShouldBe((1_816_382L, 2_190L, 3.87m));
        (await stopper.StopAsync(request.RunId, handle, CancellationToken.None)).ShouldBeNull("each handle is stopped once");
        (await stopper.StopAsync(request.RunId, "cli:other-run", CancellationToken.None)).ShouldBeNull("saved for another run");
        (await stopper.StopAsync(request.RunId, "cli:missing", CancellationToken.None)).ShouldBeNull("nothing saved");
        cli.Calls.ShouldBe(1, "the reviewer is not run again");
    }

    [Test]
    public async Task C330_a_failed_call_saves_no_answer_and_writes_its_records_at_once()
    {
        var log = new ConcurrentQueue<string>();
        var answers = new MemoryAnswers(log);
        using var runner = Runner(new FailingCli(), answers, new LoggingArtifacts(log));
        var started = await runner.RunAsync(Request(), CancellationToken.None);
        await runner.Completion(started.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));

        answers.Rows.ShouldBeEmpty();
        log.ShouldContain("artifact:output");
        (await Should.ThrowAsync<ReviewAgentRunnerException>(() => runner.RunAsync(Request() with { Handle = started.Handle }, CancellationToken.None)))
            .Message.ShouldContain("the CLI is not there");
    }

    private static CliReviewAgentRunner Runner(IClaudeCli cli, IReviewAgentAnswerStore answers, IReviewArtifactStore? artifacts) =>
        new(cli, new NoCheckout(), Options.Create(new ReviewAgentSettings()), TimeProvider.System, NullLogger<CliReviewAgentRunner>.Instance,
            Path.Combine(Path.GetTempPath(), "antiphon-review-answer-tests", Guid.NewGuid().ToString("N")), artifacts, answers: answers);

    private static ReviewAgentRequest Request()
    {
        var runId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        var started = new DateTime(2026, 12, 16, 18, 30, 0, DateTimeKind.Utc);
        return new ReviewAgentRequest(runId, 1, 1, "correctness", "## Diff\n+ x", "abcdef0123456789", ["SEED-0001"], "acme/widgets", 7,
            new string('b', 40), 1, Tier: "standard", NodeExecutionId: executionId, NodeStartedAt: started,
            ArtifactLocation: new ReviewArtifactLocation(runId, executionId, 1, started));
    }

    private sealed class CountingCli(ClaudeCliResult answer) : IClaudeCli
    {
        private int _calls;
        public int Calls => _calls;

        public Task<ClaudeCliResult> RunAsync(ClaudeCliRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(answer);
        }
    }

    private sealed class FailingCli : IClaudeCli
    {
        public Task<ClaudeCliResult> RunAsync(ClaudeCliRequest request, CancellationToken ct) =>
            throw new ClaudeCliException("the CLI is not there");
    }

    private sealed class MemoryAnswers(ConcurrentQueue<string> log) : IReviewAgentAnswerStore
    {
        public ConcurrentDictionary<string, ReviewAgentAnswer> Rows { get; } = new(StringComparer.Ordinal);

        public Task SaveAsync(ReviewAgentAnswer answer, CancellationToken ct)
        {
            Rows[answer.Handle] = answer;
            log.Enqueue($"answer:{answer.Handle}");
            return Task.CompletedTask;
        }

        public Task<ReviewAgentAnswer?> FindAsync(string handle, CancellationToken ct) => Task.FromResult(Rows.GetValueOrDefault(handle));
    }

    private sealed class LoggingArtifacts(ConcurrentQueue<string> log) : IReviewArtifactStore
    {
        private readonly ConcurrentDictionary<(Guid Execution, int Attempt, string Part), string> _parts = new();

        public bool Enabled => true;
        public int MaxBytes => int.MaxValue;

        public Task WriteAsync(ReviewArtifactLocation location, int attempt, string part, string text, CancellationToken ct)
        {
            _parts[(location.ExecutionId, attempt, part)] = text;
            log.Enqueue($"artifact:{part}");
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ReviewArtifactPart>> ListAsync(ReviewArtifactLocation location, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewArtifactPart>>(_parts.Keys.Where(k => k.Execution == location.ExecutionId)
                .Select(k => new ReviewArtifactPart(k.Attempt, k.Part)).ToArray());

        public Task<string?> ReadAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct) =>
            Task.FromResult(_parts.GetValueOrDefault((location.ExecutionId, attempt, part)));

        public Task DeleteAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct) => Task.CompletedTask;

        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct) => Task.FromResult(0);
    }

    private sealed class NoCheckout : IReviewCheckout
    {
        public Task AddAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string headSha, string directory, CancellationToken ct) =>
            throw new InvalidOperationException("no repo row or mirror: the reviewer runs with the pack alone");

        public Task RemoveAsync(string repoPath, string directory, CancellationToken ct) => Task.CompletedTask;
    }
}

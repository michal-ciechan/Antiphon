using System.Reflection;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2154 (GitHub #66): the verdict pass over other reviewers' threads on its own. A reply is a bot event left
/// <c>Pending</c> (finding sync posts only those); "no reply" is no <c>Pending</c> event. Resolve is status <c>Fixed</c> with a
/// <c>Fixed</c> event. No process, no database, no host: a dictionary stands in for the file at the head and
/// <see cref="ScriptedDecisions"/> for the decision model.
/// </summary>
[Category("Unit")]
public class ReviewThreadVerdictTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
    private const string Head = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string File = "src/Lease.cs";
    private const string Bot = "coderabbit[bot]";
    private const string FiveLines = "one\r\ntwo\r\nawait _db.SaveChangesAsync(ct).WaitAsync(TimeSpan.FromSeconds(30));\r\nfour\r\nfive\r\n";

    [Test]
    public async Task Addressed_reply_cites_the_file_and_line()
    {
        var finding = External(Bot, line: 3);

        await Apply(finding, 0.9, new ReviewPolicySettings { ResolveOthersThreads = true });

        var fixedEvent = finding.Events.ShouldHaveSingleItem();
        fixedEvent.Action.ShouldBe(ReviewFindingAction.Fixed);
        fixedEvent.Text!.ShouldStartWith($"Looks addressed at {ReviewIntake.Short(Head)} at {File}:3 ");
        finding.Status.ShouldBe(ReviewFindingStatus.Fixed);
    }

    [Test]
    public async Task Addressed_without_a_line_does_not_resolve()
    {
        var policy = new ReviewPolicySettings { ResolveOthersThreads = true };

        var noLine = External(Bot, line: null);
        await Apply(noLine, 0.9, policy);
        NotResolved(noLine, "a thread with no line has no citation");

        var pastEnd = External(Bot, line: 6);
        await Apply(pastEnd, 0.9, policy);
        NotResolved(pastEnd, "line 6 is past the last of five lines");

        var gone = External(Bot, line: 3);
        await Apply(gone, 0.9, policy, fileAtHead: null);
        NotResolved(gone, "the file is not at the head");
    }

    [Test]
    public async Task Unclear_band_replies_and_does_not_resolve()
    {
        var finding = External(Bot, line: 3);

        await Apply(finding, 0.5, new ReviewPolicySettings { ResolveOthersThreads = true });

        Replies(finding).ShouldHaveSingleItem().Text!.ShouldStartWith("Could not decide at");
        finding.Status.ShouldBe(ReviewFindingStatus.Open);
        finding.Events.ShouldNotContain(e => e.Action == ReviewFindingAction.Fixed);
    }

    [Test]
    public async Task Missing_decision_chain_posts_no_reply()
    {
        var finding = External(Bot, line: 3);

        var verdicts = await ReviewThreadVerdicts.ApplyAsync([finding], Head, new ReviewPolicySettings { ResolveOthersThreads = true }, chain: null,
            ReadAtHead(FiveLines), Now, _ => { }, CancellationToken.None);

        finding.Events.ShouldBeEmpty();
        verdicts.ShouldHaveSingleItem().Verdict.ShouldBe("unclear");
    }

    [Test]
    public async Task Human_thread_gets_no_reply_under_the_bots_default()
    {
        var stillOpen = External("erin", line: 3);
        await Apply(stillOpen, 0.1, new ReviewPolicySettings());
        Replies(stillOpen).ShouldBeEmpty("a person's still-open thread gets no reply under the bots default");

        var unclear = External("erin", line: 3);
        await Apply(unclear, 0.5, new ReviewPolicySettings());
        Replies(unclear).ShouldBeEmpty("a person's unclear thread gets no reply under the bots default");

        var unprefixed = External("erin", line: 3);
        unprefixed.CheckId = "erin";
        await Apply(unprefixed, 0.1, new ReviewPolicySettings());
        Replies(unprefixed).ShouldBeEmpty("an author with no external: prefix is a person");
    }

    [Test]
    public async Task Bot_thread_still_open_reply_cites_the_file_and_line()
    {
        var finding = External(Bot, line: 3);

        await Apply(finding, 0.1, new ReviewPolicySettings());

        Replies(finding).ShouldHaveSingleItem().Text!.ShouldStartWith($"Still open at {ReviewIntake.Short(Head)} at {File}:3 ");
    }

    [Test]
    public async Task Refused_answer_posts_no_reply()
    {
        var refused = External(Bot, line: 3);
        var model = new ScriptedDecisions();
        await ReviewThreadVerdicts.ApplyAsync([refused], Head, new ReviewPolicySettings { ResolveOthersThreads = true }, Chain(model),
            ReadAtHead(FiveLines), Now, _ => { }, CancellationToken.None);
        model.Requests.ShouldNotBeEmpty("the question was asked and left unscripted");
        refused.Events.ShouldBeEmpty("a refused answer posts nothing");

        var thrown = External(Bot, line: 3);
        var offline = new ScriptedDecisions { Offline = true };
        offline.Yes(ReviewThreadVerdicts.QuestionName(thrown.Key), 0.9);
        var verdicts = await ReviewThreadVerdicts.ApplyAsync([thrown], Head, new ReviewPolicySettings { ResolveOthersThreads = true }, Chain(offline),
            ReadAtHead(FiveLines), Now, _ => { }, CancellationToken.None);
        thrown.Events.ShouldBeEmpty("a thrown decision posts nothing");
        verdicts.ShouldHaveSingleItem().Detail.ShouldStartWith("no verdict:");
    }

    [Test]
    public void Summary_lists_fixed_outdated_and_other_reviewer_verdicts_by_key()
    {
        var report = new ReviewFinishReport("Merged", Head, Head, HeadMoved: false,
        [
            new ReviewFinishVerdict("F1", "fixed", "the anchor is gone at bbbbbbb"),
            new ReviewFinishVerdict("F2", "outdated", "src/Gone.cs is gone at bbbbbbb"),
            new ReviewFinishVerdict("F3", "addressed", $"{File}:3 p=0.90"),
            new ReviewFinishVerdict("F4", "not-addressed", $"{File}:4 p=0.10"),
            new ReviewFinishVerdict("F5", "unclear", "p=0.50"),
        ], ExternalOpen: 0);

        var lines = report.Summary().Split('\n');

        foreach (var (key, verdict) in new[] { ("F1", "fixed"), ("F2", "outdated"), ("F3", "addressed"), ("F4", "not-addressed"), ("F5", "unclear") })
            lines.ShouldContain(l => l.StartsWith($"{key} {verdict}", StringComparison.Ordinal), $"{key} is listed on its own line as {verdict}");
        lines.Single(l => l.StartsWith("F3 addressed", StringComparison.Ordinal)).ShouldContain($"{File}:3");
        report.Summary().ShouldContain("Other reviewers' threads (GitHub #66): 1 addressed, 1 not addressed, 1 unclear");
    }

    [Test]
    public async Task Off_audience_posts_no_reply_even_when_replies_are_on()
    {
        var policy = new ReviewPolicySettings
        {
            OthersReplyAudience = ReviewOthersReplyAudience.Off, ReplyToOthersThreads = true, ResolveOthersThreads = false,
        };

        var stillOpen = External(Bot, line: 3);
        await Apply(stillOpen, 0.1, policy);
        Replies(stillOpen).ShouldBeEmpty("audience off posts no still-open reply");

        var unclear = External(Bot, line: 3);
        await Apply(unclear, 0.5, policy);
        Replies(unclear).ShouldBeEmpty("audience off posts no unclear reply");
    }

    [Test]
    public void Validator_refuses_an_unknown_or_empty_reply_audience()
    {
        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings { OthersReplyAudience = "everyone" })
            .ShouldContain(p => p.Contains("OthersReplyAudience", StringComparison.Ordinal), "an unknown audience refuses");
        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings { OthersReplyAudience = "" })
            .ShouldContain(p => p.Contains("OthersReplyAudience", StringComparison.Ordinal), "an empty audience refuses");
        foreach (var audience in new[] { "off", "bots", "all" })
            ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings { OthersReplyAudience = audience })
                .ShouldNotContain(p => p.Contains("OthersReplyAudience", StringComparison.Ordinal), audience);
    }

    [Test]
    public async Task Author_approval_after_the_thread_resolves_only_when_that_rule_is_on()
    {
        var approvals = new Approvals(new CodeHostApproval("coderabbit", ThreadAt.AddMinutes(1)));

        var off = External(Bot, line: 3, createdAt: ThreadAt);
        await Apply(off, 0.9, new ReviewPolicySettings { ResolveOthersOnAuthorApproval = false }, approvals: approvals.ListAsync);
        NotResolved(off, "the approval rule is off");
        approvals.Calls.ShouldBe(0, "the approvals are not read while the rule is off");

        var on = External(Bot, line: 3, createdAt: ThreadAt);
        await Apply(on, 0.9, new ReviewPolicySettings { ResolveOthersOnAuthorApproval = true }, approvals: approvals.ListAsync);
        on.Status.ShouldBe(ReviewFindingStatus.Fixed, "the author approved after the thread, with a citation and p >= 0.8");
        on.Events.ShouldContain(e => e.Action == ReviewFindingAction.Fixed);
        approvals.Calls.ShouldBe(1, "the approvals are read once per pass");

        var noLine = External(Bot, line: null, createdAt: ThreadAt);
        await Apply(noLine, 0.9, new ReviewPolicySettings { ResolveOthersOnAuthorApproval = true }, approvals: approvals.ListAsync);
        NotResolved(noLine, "the approval rule still needs a citation");

        var midBand = External(Bot, line: 3, createdAt: ThreadAt);
        await Apply(midBand, 0.5, new ReviewPolicySettings { ResolveOthersOnAuthorApproval = true }, approvals: approvals.ListAsync);
        NotResolved(midBand, "the approval rule still needs p >= 0.8");
    }

    [Test]
    public async Task Author_approval_at_or_before_the_thread_does_not_resolve()
    {
        var policy = new ReviewPolicySettings { ResolveOthersOnAuthorApproval = true };

        var same = External(Bot, line: 3, createdAt: ThreadAt);
        await Apply(same, 0.9, policy, approvals: new Approvals(new CodeHostApproval("coderabbit", ThreadAt)).ListAsync);
        NotResolved(same, "an approval at the thread's own time is not after it");

        var earlier = External(Bot, line: 3, createdAt: ThreadAt);
        await Apply(earlier, 0.9, policy, approvals: new Approvals(new CodeHostApproval("coderabbit", ThreadAt.AddMinutes(-1))).ListAsync);
        NotResolved(earlier, "an approval before the thread is not after it");
    }

    [Test]
    public async Task Another_reviewers_approval_does_not_resolve()
    {
        var finding = External(Bot, line: 3, createdAt: ThreadAt);

        await Apply(finding, 0.9, new ReviewPolicySettings { ResolveOthersOnAuthorApproval = true },
            approvals: new Approvals(new CodeHostApproval("dana", ThreadAt.AddMinutes(1))).ListAsync);

        NotResolved(finding, "only the thread author's approval counts");
    }

    [Test]
    public async Task Approval_list_failure_does_not_resolve()
    {
        var finding = External(Bot, line: 3, createdAt: ThreadAt);
        var approvals = new Approvals { Failure = new CodeHostException(CodeHostFailureKind.Unavailable, "reviews unavailable") };

        await Apply(finding, 0.9, new ReviewPolicySettings { ResolveOthersOnAuthorApproval = true }, approvals: approvals.ListAsync);

        NotResolved(finding, "a failed approval list resolves nothing");
    }

    [Test]
    public async Task Thread_verdicts_step_skips_without_a_decision_when_off_first_or_dry_run()
    {
        using (var off = new StepWorld(new ReviewPolicySettings { AutoThreadVerdicts = false }, iteration: 2))
        {
            var result = await off.RunAsync();
            (result.Kind, result.Summary).ShouldBe((NodeResultKind.Skipped, ReviewThreadVerdictSteps.AutoOff));
            off.Model.Requests.ShouldBeEmpty("auto off asks nothing");
            off.Events.ShouldBeEmpty();
        }

        using (var first = new StepWorld(new ReviewPolicySettings { AutoThreadVerdicts = true }, iteration: 1))
        {
            var result = await first.RunAsync();
            (result.Kind, result.Summary).ShouldBe((NodeResultKind.Skipped, ReviewThreadVerdictSteps.FirstIteration));
            first.Model.Requests.ShouldBeEmpty("the first iteration asks nothing");
            first.Events.ShouldBeEmpty();
        }

        using (var dry = new StepWorld(new ReviewPolicySettings { AutoThreadVerdicts = true }, iteration: 2, dryRun: true))
        {
            var result = await dry.RunAsync();
            (result.Kind, result.Summary).ShouldBe((NodeResultKind.Skipped, ReviewThreadVerdictSteps.DryRun));
            dry.Model.Requests.ShouldBeEmpty("a dry run asks nothing");
            dry.Events.ShouldBeEmpty();
        }
    }

    [Test]
    public async Task Thread_verdicts_step_judges_once_when_auto_is_on()
    {
        using var world = new StepWorld(new ReviewPolicySettings { AutoThreadVerdicts = true }, iteration: 2, threads: 2);

        var result = await world.RunAsync();

        var request = world.Model.Requests.ShouldHaveSingleItem("one batched decision for both threads");
        request.Questions.Select(q => q.Name).ShouldBe(world.Findings.Select(f => ReviewThreadVerdicts.QuestionName(f.Key)), ignoreOrder: true);
        result.Kind.ShouldBe(NodeResultKind.Succeeded);
    }

    private static readonly DateTime ThreadAt = Now.AddHours(-1);

    private static int _next;

    /// <summary>
    /// An open thread imported from another reviewer (GitHub #64): flag <c>external</c>, check <c>external:&lt;login&gt;</c>, a
    /// comment id (without one no event is ever <c>Pending</c>, and a "no reply" oracle is vacuous) and a thread id.
    /// </summary>
    private static ReviewFinding External(string login, int? line, DateTime? createdAt = null)
    {
        var n = Interlocked.Increment(ref _next);
        return new ReviewFinding
        {
            Id = Guid.NewGuid(),
            RunId = Guid.NewGuid(),
            Key = $"F{n}",
            CheckId = ReviewThreadSync.ExternalCheckPrefix + login,
            Severity = ReviewSeverity.Minor,
            Flags = [ReviewThreadSync.ExternalFlag],
            FilePath = File,
            LineStart = line,
            Anchor = $"(code host thread T{n})",
            Title = "The save has no timeout.",
            Body = $"Raised by {login} on the PR.\n\nThe save has no timeout.",
            Status = ReviewFindingStatus.Open,
            Posted = true,
            PostingMode = "external_thread",
            ExternalCommentId = $"95{n}",
            ExternalThreadId = $"T{n}",
            SyncState = ReviewSyncState.NotApplicable,
            CreatedAt = createdAt ?? Now.AddHours(-1),
            UpdatedAt = Now.AddHours(-1),
        };
    }

    /// <summary>One verdict pass over <paramref name="finding"/> with a fresh scripted answer set.</summary>
    private static async Task<ScriptedDecisions> Apply(ReviewFinding finding, double p, ReviewPolicySettings policy, string? fileAtHead = FiveLines,
        Func<CancellationToken, Task<IReadOnlyList<CodeHostApproval>>>? approvals = null)
    {
        var model = new ScriptedDecisions();
        model.Yes(ReviewThreadVerdicts.QuestionName(finding.Key), p);
        await ReviewThreadVerdicts.ApplyAsync([finding], Head, policy, Chain(model), ReadAtHead(fileAtHead), Now, _ => { }, CancellationToken.None,
            approvals);
        return model;
    }

    /// <summary>A scripted approval list that counts its reads, or throws <see cref="Failure"/>.</summary>
    private sealed class Approvals(params CodeHostApproval[] approvals)
    {
        public int Calls { get; private set; }
        public CodeHostException? Failure { get; init; }

        public Task<IReadOnlyList<CodeHostApproval>> ListAsync(CancellationToken ct)
        {
            Calls++;
            return Failure is { } failure ? Task.FromException<IReadOnlyList<CodeHostApproval>>(failure) : Task.FromResult<IReadOnlyList<CodeHostApproval>>(approvals);
        }
    }

    /// <summary>
    /// A walk that reaches the <c>thread-verdicts</c> step with no database, like <c>ReviewBaseMovedScopeTests.World</c>: services
    /// with the policy, a router over a <see cref="ScriptedCodeHost"/> that reads files, the scripted decision chain, and a store
    /// fake whose open findings are <see cref="Findings"/> (open external bot threads) and that records added events.
    /// </summary>
    private sealed class StepWorld : IDisposable
    {
        private const string PreviousHead = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        private const string BaseSha = "1111111111111111111111111111111111111111";
        private readonly ServiceProvider _services;
        private readonly ReviewRun _run;
        private readonly ReviewIteration _iteration;
        private readonly WorkflowDefinition _workflow = ReviewWorkflowYaml.LoadDefault();

        public ScriptedDecisions Model { get; } = new();
        public ScriptedCodeHost Host { get; } = new();
        public List<ReviewFinding> Findings { get; } = [];
        public List<ReviewFindingEvent> Events { get; } = [];

        public StepWorld(ReviewPolicySettings policy, int iteration, bool dryRun = false, int threads = 1)
        {
            Host.Capabilities = Host.Capabilities with { CanReadFiles = true, SupportsCommitStatuses = false };
            Host.Open(1, "Release the lease", "dana", BaseSha, Head, [new CodeHostChangedFile(File, CodeHostFileStatus.Modified, 2, 0)], "");
            Host.FileContents[(Head, File)] = FiveLines;
            var hosts = new ReviewCodeHostSettings();
            hosts.ApplyDefaults();
            _services = new ServiceCollection()
                .AddSingleton(Options.Create(policy))
                .AddSingleton(new CodeHostRouter([Host], Options.Create(hosts)))
                .AddSingleton(Chain(Model))
                .BuildServiceProvider();
            for (var i = 0; i < threads; i++)
            {
                var finding = External(Bot, line: 3);
                Findings.Add(finding);
                Model.Yes(ReviewThreadVerdicts.QuestionName(finding.Key), 0.9);
            }

            var iterations = new List<ReviewIteration>();
            if (iteration > 1)
                iterations.Add(new ReviewIteration { Iteration = 1, Round = 1, BaseSha = BaseSha, HeadSha = PreviousHead });
            _iteration = new ReviewIteration { Iteration = iteration, Round = iteration, BaseSha = BaseSha, HeadSha = Head };
            iterations.Add(_iteration);
            _run = new ReviewRun
            {
                Id = Guid.NewGuid(), Round = iteration, DryRun = dryRun, Iterations = iterations,
                Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 1, BaseSha = BaseSha, HeadSha = Head },
            };
            foreach (var finding in Findings)
                finding.RunId = _run.Id;
        }

        public Task<NodeResult> RunAsync()
        {
            var store = DispatchProxy.Create<IReviewWalkStore, FindingStore>();
            ((FindingStore)(object)store).World = this;
            var walk = new ReviewWalk(_services, store, null!, _run, _iteration, _workflow, TimeProvider.System);
            return ReviewThreadVerdictSteps.ThreadVerdictsAsync(walk, _workflow.Node("thread-verdicts").ShouldNotBeNull(), new ReviewNodeExecution(),
                CancellationToken.None);
        }

        public void Dispose() => _services.Dispose();
    }

    /// <summary>The walk store the step reaches: tracked findings (filtered by the statuses asked for) and recorded events.</summary>
    public class FindingStore : DispatchProxy
    {
        internal object? World { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var world = (StepWorld)World!;
            switch (method?.Name)
            {
                case nameof(IReviewWalkStore.TrackedOpenFindingsWithEventsAsync):
                case nameof(IReviewWalkStore.TrackedOpenFindingsAsync):
                    var open = (List<ReviewFindingStatus>)args![1]!;
                    return Task.FromResult(world.Findings.Where(f => open.Contains(f.Status)).ToList());
                case nameof(IReviewWalkStore.TrackedFindingsWithEventsAsync):
                    return Task.FromResult(world.Findings.ToList());
                case nameof(IReviewWalkStore.AddFindingEvent):
                    world.Events.Add((ReviewFindingEvent)args![0]!);
                    return null;
                default:
                    throw new NotSupportedException(method?.Name);
            }
        }
    }

    private static Func<string, Task<string?>> ReadAtHead(string? text)
    {
        var files = new Dictionary<string, string?>(StringComparer.Ordinal) { [File] = text };
        return path => Task.FromResult(files.GetValueOrDefault(path));
    }

    private static DecisionChain Chain(ScriptedDecisions model)
    {
        var settings = new ReviewDecisionSettings();
        settings.Providers["cheap"] = new ReviewDecisionProvider { Dialect = "test", Model = "cheap-model" };
        settings.Chains["decisions-default"] = [new ReviewDecisionChainEntry { Provider = "cheap" }];
        return new DecisionChain([model], Options.Create(settings), TimeProvider.System, NullLogger<DecisionChain>.Instance);
    }

    private static List<ReviewFindingEvent> Replies(ReviewFinding finding) =>
        finding.Events.Where(e => e.ActorLogin == ReviewWalk.BotLogin && e.SyncState == ReviewSyncState.Pending).ToList();

    private static void NotResolved(ReviewFinding finding, string why)
    {
        finding.Status.ShouldBe(ReviewFindingStatus.Open, why);
        finding.Events.ShouldNotContain(e => e.Action == ReviewFindingAction.Fixed, why);
    }
}

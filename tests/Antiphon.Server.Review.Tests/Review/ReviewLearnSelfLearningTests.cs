using System.Text.Json;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Review.Learn;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #204 (owner steer 2026-12-08: "I want the system to be self learning by default, without human intervention, just want the PR /
/// commit reasoning to have enough info in it to justify in future"): the learn loop's defaults are on (a scheduled pass every 60 minutes,
/// the A/B gate before the pull request, auto-merge when the A/B shows no regression); every switch is overridable per layer and per repo; a
/// missing prerequisite skips the scheduled pass with one log line and no failure; a guarded proposal still needs a person; and the pull
/// request body and merge commit carry the justification.
/// </summary>
[Category("Unit")]
public class ReviewLearnSelfLearningTests
{
    [Test]
    public void The_learn_loop_is_on_by_default_and_every_switch_is_overridable_per_layer_and_repo()
    {
        var learn = new ReviewLearnSettings();
        (learn.IntervalMinutes, learn.OpenPullRequests, learn.Eval.Enabled, learn.Eval.BeforePullRequest, learn.Eval.AutoMerge)
            .ShouldBe((60, true, true, true, true));
        var defaults = learn.For("acme/widgets", "repo", "acme/platform", new ReviewLayerSettings());
        defaults.ShouldBe(new ReviewLearnEffective(new ReviewLearnSwitch(true, "Review:Learn:Eval:Enabled"), new ReviewLearnSwitch(true, "Review:Learn:Eval:AutoMerge"),
            new ReviewLearnSwitch(true, "Review:Learn:Eval:BeforePullRequest"), new ReviewLearnSwitch(true, "Review:Learn:OpenPullRequests")));
        defaults.OpensAtOnce(evalReady: true).ShouldBeFalse("the A/B runs before the pull request");
        defaults.OpensAtOnce(evalReady: false).ShouldBeTrue("without eval suites the A/B is skipped and the pull request opens at once");

        // The narrowest setting wins: instance, then the org's and the team's bundle entries, then the repo entries (broadest first).
        var layers = new ReviewLayerSettings
        {
            Org = new ReviewBundleSourceSettings { Repo = "acme/review-config", Sha = "a", LearnAutoMerge = false },
            Teams = new(StringComparer.OrdinalIgnoreCase)
            {
                ["platform"] = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "teams/platform", Sha = "a", LearnAutoMerge = true, LearnEval = false },
            },
        };
        learn.RepoTargets =
        [
            new ReviewLearnRepoTargetSettings { Repos = ["acme/legacy"], EvalEnabled = true },
            new ReviewLearnRepoTargetSettings { Repos = ["acme/*"], BeforePullRequest = false },
        ];
        var org = learn.For("other/app", "org", null, layers);
        org.AutoMerge.ShouldBe(new ReviewLearnSwitch(false, "Review:Layers:Org:LearnAutoMerge"));
        var team = learn.For("other/app", "team", "acme/platform", layers);
        (team.AutoMerge, team.EvalEnabled).ShouldBe((new ReviewLearnSwitch(true, "Review:Layers:Teams:platform:LearnAutoMerge"),
            new ReviewLearnSwitch(false, "Review:Layers:Teams:platform:LearnEval")), "the team's entry (by slug) over the org's");
        learn.For("other/app", "org", "acme/platform", layers).AutoMerge.Value.ShouldBeFalse("an org-layer proposal does not read a team's entry");
        var legacy = learn.For("acme/legacy", "repo", "acme/platform", layers);
        legacy.EvalEnabled.ShouldBe(new ReviewLearnSwitch(true, "Review:Learn:RepoTargets:0:EvalEnabled"), "the repo's own entry is the narrowest");
        legacy.BeforePullRequest.ShouldBe(new ReviewLearnSwitch(false, "Review:Learn:RepoTargets:1:BeforePullRequest"));
        learn.TargetFor("acme/legacy").IsNarrowest.ShouldBeTrue("an entry with only switches leaves the target alone");
        learn.EvalEnabledAnywhere(layers).ShouldBeTrue();
        new ReviewLearnSettings { Eval = new ReviewLearnEvalSettings { Enabled = false } }
            .EvalEnabledAnywhere(new ReviewLayerSettings { Org = new ReviewBundleSourceSettings { LearnEval = true } }).ShouldBeTrue("one layer turns it on");
        layers.Org!.Clone().LearnAutoMerge.ShouldBe(false);
    }

    [Test]
    public void A_guarded_check_still_goes_to_a_person_with_auto_merge_on()
    {
        var switches = new ReviewLearnSettings().For("acme/widgets", "repo", null, null);
        var guarded = new ReviewLearnProposal { AutoMergeBlock = "Auto-merge never applies: it changes check DEPLOY-2, which is requiresHuman." };
        ReviewLearnMerges.AutoMergeRefusal(switches, guarded).ShouldBe(guarded.AutoMergeBlock);
        ReviewLearnMerges.AutoMergeRefusal(switches, new ReviewLearnProposal()).ShouldBeNull("on by default");
        ReviewLearnJustification.MergePlan(guarded, switches, 0.7, null).ShouldBe($"a person decides: {guarded.AutoMergeBlock}");
        var off = new ReviewLearnSettings { Eval = new ReviewLearnEvalSettings { AutoMerge = false } }.For("acme/widgets", "repo", null, null);
        ReviewLearnMerges.AutoMergeRefusal(off, new ReviewLearnProposal())!.ShouldBe("auto-merge is off (Review:Learn:Eval:AutoMerge); a person merges the pull request.");
        ReviewLearnJustification.WhyPerson(new ReviewLearnProposal(), off).ShouldBe("auto-merge is off (Review:Learn:Eval:AutoMerge)");
    }

    [Test]
    public void Missing_prerequisites_skip_the_scheduled_pass_with_one_log_line_and_no_failure()
    {
        var root = Path.Combine(Path.GetTempPath(), "antiphon-learn-prereq-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var settings = new ReviewSettings();
            ReviewLearnPrerequisites.Missing(settings, null).ShouldBe([
                "Review:Layers is not configured (a learn proposal is a file on a layer bundle; Review:Layers:RepoBundle true reads each repo's .antiphon/review)",
                "Review:EvalSuitesPath is not set (the A/B replays the golden set and the learn cases from there); or turn the A/B gate off with Review:Learn:Eval:Enabled false",
            ]);
            settings.Layers = new ReviewLayerSettings { RepoBundle = true };
            settings.EvalSuitesPath = root;
            ReviewLearnPrerequisites.Missing(settings, null).ShouldHaveSingleItem().ShouldStartWith("the golden suite 'golden' (Review:Learn:Eval:GoldenSuite) is missing");
            Directory.CreateDirectory(Path.Combine(root, "golden"));
            ReviewLearnPrerequisites.Missing(settings, null).ShouldBeEmpty();
            settings.Learn.Eval.Enabled = false;
            settings.EvalSuitesPath = null;
            ReviewLearnPrerequisites.Missing(settings, null).ShouldBeEmpty("with the A/B gate off the eval suites are not needed");

            // A code host that cannot open pull requests.
            var host = new ScriptedCodeHost();
            var hosts = new ReviewCodeHostSettings();
            hosts.ApplyDefaults();
            var router = new CodeHostRouter([host], Options.Create(hosts));
            ReviewLearnPrerequisites.Missing(settings, router).ShouldHaveSingleItem()
                .ShouldBe("no configured code host (GitHub, Local) can open pull requests, and learn proposals open pull requests (or set Review:Learn:OpenPullRequests false)");
            host.Capabilities = host.Capabilities with { CanOpenPullRequests = true };
            router.PullRequestProblem().ShouldBeNull();

            // The scheduler: skipped twice with one log line, no exception and no tick.
            var log = new List<string>();
            var scheduler = new ReviewLearnScheduler(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new ReviewSettings()), TimeProvider.System, new ListLogger<ReviewLearnScheduler>(log));
            scheduler.ScheduledTickAsync(CancellationToken.None).GetAwaiter().GetResult().ShouldBeNull();
            scheduler.ScheduledTickAsync(CancellationToken.None).GetAwaiter().GetResult().ShouldBeNull();
            log.ShouldHaveSingleItem().ShouldStartWith("[Information] Review learn: the scheduled pass is skipped until its prerequisites are in place: Review:Layers is not configured");
            log[0].ShouldContain("Review:EvalSuitesPath is not set");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void A_passing_proposals_pull_request_and_merge_commit_carry_the_justification()
    {
        const string thread = "https://github.com/acme/widgets/pull/7#discussion_r1";
        var signal = new ReviewLearnSignal
        {
            Id = Guid.NewGuid(), FindingKey = "F1", ActorLogin = "dana", Repo = "acme/widgets", CheckId = "DEPLOY-1", Outcome = ReviewReplyIntent.WrongDirection,
            StandingInstruction = true, Instruction = "Label X needs a documented reason.", Scope = ReviewInstructionScope.Repo, Confidence = 0.91,
            SourceUrl = thread, Classifier = "model", Chain = "decisions-default", Model = "jev-1", FindingEventId = Guid.NewGuid(),
        };
        var provenance = new Dictionary<string, object?>
        {
            ["classifier"] = new List<string> { ReviewLearnProposals.ClassifierAnswer(signal) },
            [ReviewLearnJustification.RepliesKey] = ReviewLearnJustification.Replies([signal],
                new Dictionary<Guid, string?> { [signal.FindingEventId!.Value] = $"Not quite: label X needs a reason.\nSee the runbook.\n\n{ReviewThreadSync.Marker("9")}" }),
        };
        var outcome = new ReviewLearnEvalOutcome(ReviewLearnEvals.Merge, [],
            [
                new ReviewLearnEvalVariantRow("baseline (current configuration)", "base0001", 1, 2, 0.5, 0, 1, 0, null, 0.2m, 0m),
                new ReviewLearnEvalVariantRow("candidate (`learn-1` with the patch)", "cand0001", 2, 2, 1.0, 0, 1, 0, null, 0.2m, 0m),
            ],
            [
                new ReviewLearnEvalCaseRow("learn-acme-widgets-7", true, "scored", false, "scored", true, [], ["must not suggest X"], []),
                new ReviewLearnEvalCaseRow("lease-golden", false, "scored", true, "scored", true, [], [], []),
            ], []);
        var proposal = new ReviewLearnProposal
        {
            Id = Guid.NewGuid(), Kind = ReviewLearnKinds.ContextNote, Repo = "acme/widgets", Repos = ["acme/widgets"], LayerKind = ReviewLayerKinds.Repo,
            Layer = "repo@aaaaaaaaaaaa", LayerRepo = "acme/widgets", FilePath = ".antiphon/review/prompts/learn-1.patch.md", Target = "check:DEPLOY-1",
            Anchor = "prompt", Summary = "label X needs a reason", Why = "a wrong direction with a standing instruction", SignalIds = [signal.Id],
            SourceThreads = [thread], ProvenanceJson = ReviewLearnProposals.ProvenanceJson(provenance), Chain = "completions-deep", Model = "learn-1",
            PromptVersion = "learn@abc", CostUsd = 0.03m, EvalEstimateUsd = 2m, EvalCostUsd = 0.4m, Status = ReviewLearnStatuses.Passed,
            PatchText = "---\npatches: check:DEPLOY-1\n---\n@append prompt\nContext: Label X needs a documented reason.\n",
            EvalSuite = "ab-1", EvalVariant = "learn-1", EvalJson = JsonSerializer.Serialize(outcome, ReviewWalk.Json),
            EvalResult = ReviewLearnEvals.Summary(outcome),
        };
        var eval = new ReviewLearnEvalSettings();
        var switches = new ReviewLearnSettings().For(proposal.Repo, "repo", null, null);
        string Plan(ReviewLearnProposal p) => ReviewLearnJustification.MergePlan(p, switches, eval.MinConfidence, null);

        var body = ReviewLearnProposals.PullRequestBody("repo", proposal.Layer, [proposal], Plan, eval);
        body.ShouldStartWith("Review learn: context-note on `check:DEPLOY-1` (label X needs a reason) on the repo layer `repo@aaaaaaaaaaaa`, from 1 signal in "
            + "acme/widgets; A/B passed with no regression.\n");
        body.ShouldContain("- **Why:** a wrong direction with a standing instruction");
        body.ShouldContain("- **Layer:** the repo layer `repo@aaaaaaaaaaaa` in `acme/widgets`; signals from `acme/widgets`");
        body.ShouldContain("- **Scope:** every run that reads this layer");
        body.ShouldContain($"  - F1 by dana (wrong_direction) on {thread}:\n    > Not quite: label X needs a reason.\n    > See the runbook.\n");
        body.ShouldNotContain(ReviewThreadSync.Marker("9"));
        body.ShouldContain("F1 by dana: wrong_direction, standing, scope repo (model jev-1 via decisions-default, p=0.91)");
        body.ShouldContain("- **Cost:** proposal $0.03 (learn-1); A/B estimated $2, spent $0.4 (caps: $5 per proposal, $25 per UTC day)");
        body.ShouldContain($"- **Merge:** merged without a person by `{ReviewLearnJustification.Actor}` under rule `{ReviewLearnJustification.AutoMergeRule}`");
        body.ShouldContain("Context: Label X needs a documented reason.");
        body.ShouldContain("| baseline (current configuration) | `base0001` | 1/2 |");
        body.ShouldContain("| `learn-acme-widgets-7` (new) | fails | passes | improved: must not suggest X |");

        var commit = ReviewLearnJustification.MergeCommit("repo", proposal.Layer, [proposal], ReviewLearnJustification.AutoMergeDecision(switches, eval.MinConfidence),
            $"auto-merged under rule `{ReviewLearnJustification.AutoMergeRule}`", Plan, eval);
        commit.Title.ShouldEndWith("; A/B passed with no regression; auto-merged under rule `learn-ab-pass`.");
        commit.Message.ShouldStartWith("Decision: merged without a person by `antiphon:learn-ab` under rule `learn-ab-pass`: every proposal's A/B passed");
        commit.Message.ShouldContain("auto-merge is on (Review:Learn:Eval:AutoMerge)");
        commit.Message.ShouldContain(body);

        // The quoted replies stay out of the file a severity change writes.
        var severity = new ReviewLearnProposal
        {
            Kind = ReviewLearnKinds.Severity, CheckId = "DEPLOY-1", Change = "minor", FilePath = ".antiphon/review/checks.patch.yaml",
            ProvenanceJson = proposal.ProvenanceJson,
            PatchText = ReviewLearnProposals.ChecksPatchText(null, "DEPLOY-1", ReviewSeverity.Minor, new() { ["learnProposal"] = "a" }, out _),
        };
        var second = new ReviewLearnProposal
        {
            Kind = ReviewLearnKinds.Severity, CheckId = "DEPLOY-2", Change = "major", FilePath = severity.FilePath, ProvenanceJson = proposal.ProvenanceJson,
            PatchText = severity.PatchText,
        };
        ReviewLearnProposals.PullRequestFiles([severity, second]).ShouldHaveSingleItem().Value.ShouldNotContain("runbook");
    }

    private sealed class ListLogger<T>(List<string> sink) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (sink)
                sink.Add($"[{logLevel}] {formatter(state, exception)}");
        }
    }
}

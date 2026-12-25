using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Stats;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #388: the policy's own outcomes, the bar for the first model's score, and the judge below it.</summary>
[Category("Unit")]
public sealed class ReviewReplyJudgeTests
{
    private const string Base = "ba5e000000000000000000000000000000000000";
    private const string RaisedSha = "7a15ed1100000000000000000000000000000000";
    private const string FixSha = "f1a5e11000000000000000000000000000000000";
    private const string OutsideSha = "0b51de1100000000000000000000000000000000";
    private const string File = "src/Lease.cs";
    private const string Reply = "Sorted, see the last push for how the lease is held now.";
    private static readonly DateTime Now = new(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);

    // ---- The outcomes ----

    [Test]
    public async Task With_nothing_set_the_request_and_the_record_are_as_before()
    {
        var models = new Models { ["first"] = ("fixed", 0.2) };

        var (evt, signal, _) = await ReplyAsync(Reply, new(), models);

        models.Asked.ShouldHaveSingleItem().Request.Questions[0].Options.ShouldBe(ReviewReplyIntents.Outcomes);
        (evt.IntentOptionSet, evt.IntentOption, evt.IntentJudgementJson).ShouldBe((null, null, null));
        (signal.OptionSet, signal.Option, signal.JudgementJson).ShouldBe((null, null, null));
        ReviewReplyOptionSet.Of(new() { Outcomes = ReviewReplyIntents.Outcomes.Select(o => new ReviewReplyOutcomeSettings { Name = o.Value }).ToList() }).Hash
            .ShouldBeNull("the built-in list written out is the built-in list");
    }

    [Test]
    [Arguments("shipped", "Fixed", ReviewFindingAction.Reply, ReviewReplyIntent.FixClaimed, ReviewFindingStatus.WillFix)]
    [Arguments("shipped", "FixClaim", ReviewFindingAction.Reply, ReviewReplyIntent.FixClaimed, ReviewFindingStatus.WillFix)]
    [Arguments("shipped", "WillFix", ReviewFindingAction.WillFix, ReviewReplyIntent.WillFix, ReviewFindingStatus.WillFix)]
    [Arguments("shipped", "Accepted", ReviewFindingAction.Reply, ReviewReplyIntent.Accepted, ReviewFindingStatus.Open)]
    [Arguments("shipped", "defer", ReviewFindingAction.Defer, ReviewReplyIntent.Deferred, ReviewFindingStatus.Deferred)]
    [Arguments("shipped", "Dispute", ReviewFindingAction.Dispute, ReviewReplyIntent.ByDesign, ReviewFindingStatus.Disputed)]
    [Arguments("shipped", "Question", ReviewFindingAction.Question, ReviewReplyIntent.Question, ReviewFindingStatus.Open)]
    [Arguments("shipped", "Reply", ReviewFindingAction.Reply, ReviewReplyIntent.Other, ReviewFindingStatus.Open)]
    [Arguments("false_positive", "Dispute", ReviewFindingAction.Dispute, ReviewReplyIntent.FalsePositive, ReviewFindingStatus.Disputed)]
    [Arguments("deferred", "Reply", ReviewFindingAction.Reply, ReviewReplyIntent.Other, ReviewFindingStatus.Open)]
    public async Task The_policys_own_outcomes_are_offered_and_recorded_as_their_action(string name, string action, ReviewFindingAction recorded,
        ReviewReplyIntent intent, ReviewFindingStatus status)
    {
        var settings = new ReviewReplyIntentSettings { Outcomes = [new() { Name = name, Description = "What we call it.", Action = action }, new() { Name = "other" }] };
        Problems(settings).ShouldBeEmpty();
        var models = new Models { ["first"] = (name, 0.9) };

        var (evt, signal, finding) = await ReplyAsync(Reply, settings, models);

        models.Asked.ShouldHaveSingleItem().Request.Questions[0].Options.Select(o => (o.Value, o.Description)).ShouldBe(
            [(name, "What we call it."), ("other", ReviewReplyIntents.Outcomes[^1].Description)]);
        (evt.Action, evt.Intent, evt.IntentOption, finding.Status).ShouldBe((recorded, intent, name, status));
        evt.IntentOptionSet.ShouldBe(ReviewReplyOptionSet.Of(settings).Hash);
        evt.IntentOptionSet!.Length.ShouldBe(12);
        (signal.OptionSet, signal.Option).ShouldBe((evt.IntentOptionSet, name));
        ReviewReplyIntents.FromEvent(evt)!.Option.ShouldBe(name, "a backfill keeps it");
    }

    [Test]
    public async Task A_fix_claim_outcome_stays_a_claim_when_a_commit_backs_it()
    {
        ReviewReplyIntentSettings Settings(string action) => new() { Outcomes = [new() { Name = "done", Description = "D", Action = action }, new() { Name = "other" }] };
        var models = new Models { ["first"] = ("done", 0.9) };
        const string reply = "Good point, this is sorted now, please see f1a5e11 for it.";

        (await ReplyAsync(reply, Settings("FixClaim"), models)).Event.Intent.ShouldBe(ReviewReplyIntent.FixClaimed);
        (await ReplyAsync(reply, Settings("Fixed"), models)).Event.Intent.ShouldBe(ReviewReplyIntent.Fixed);
    }

    [Test]
    [Arguments("""[{"name":"fixed"},{"name":"question"}]""", "must keep 'other'")]
    [Arguments("""[{"name":"other"}]""", "needs 2 to 20 outcomes")]
    [Arguments("""[{"name":"done","description":"D","action":"Close"},{"name":"other"}]""", "'done': Action 'Close' is not one of Fixed, FixClaim, WillFix, Accepted, Defer, Dispute, Question, Reply")]
    [Arguments("""[{"name":"done","description":"D"},{"name":"other"}]""", "'done' needs an Action")]
    [Arguments("""[{"name":"done","action":"Fixed"},{"name":"other"}]""", "'done' needs a Description")]
    [Arguments("""[{"name":"Not Ours","description":"D","action":"Fixed"},{"name":"other"}]""", "Name 'Not Ours' must be lower-case")]
    [Arguments("""[{"name":"fixed"},{"name":"other","action":"Dispute"}]""", "'other' must keep the Action Reply")]
    public void A_list_that_cannot_work_is_refused_with_its_reason(string outcomes, string why)
    {
        var resolved = ReviewPolicyLayering.Resolve(new ReviewPolicySettings(), "acme/widgets",
            [Layer("""{"replyIntent":{"outcomes":""" + outcomes + "}}", admin: true)]);

        resolved.Warnings.ShouldContain(w => w.Contains(why), string.Join('\n', resolved.Warnings));
        Problems(new() { Outcomes = [new() { Name = "fixed" }, new() { Name = "fixed" }, new() { Name = "other" }] }).ShouldContain(p => p.Contains("names 'fixed' twice"));
        Problems(new() { Outcomes = [new() { Name = "fixed" }, new() { Name = "other" }], Options = new() { ["fixed"] = "F" } })
            .ShouldHaveSingleItem().ShouldContain("Outcomes and Options cannot both be set");
    }

    [Test]
    public void A_layer_changes_one_outcome_of_the_list_by_name()
    {
        var instance = new ReviewPolicySettings { ReplyIntent = new() { Outcomes = [new() { Name = "fixed" }, new() { Name = "question" }, new() { Name = "other" }] } };

        var resolved = ReviewPolicyLayering.Resolve(instance, "acme/widgets",
            [Layer("""{"replyIntent":{"outcomes":[{"name":"fixed","action":"FixClaim"},{"name":"question","$delete":true}]}}""", admin: false)]);

        resolved.Warnings.ShouldBeEmpty();
        ReviewPolicyLayering.ToSettings(resolved.Policy).ReplyIntent.Outcomes!.Select(o => (o.Name, o.Action)).ShouldBe([("fixed", "FixClaim"), ("other", null)]);
    }

    // ---- The bar ----

    [Test]
    public void A_bar_needs_a_judge_and_names_outcomes_that_are_offered()
    {
        Problems(new() { MinConfidence = 0.8 }).ShouldHaveSingleItem().ShouldContain("need Judge");
        Problems(Bar(1.2)).ShouldHaveSingleItem().ShouldContain("MinConfidence must be between 0 and 1");
        Problems(Bar(null, ("fxied", 0.8))).ShouldHaveSingleItem().ShouldContain("MinConfidenceByOutcome names 'fxied'");
        Problems(Bar(null, ("fixed", -1))).ShouldHaveSingleItem().ShouldContain("MinConfidenceByOutcome:fixed must be between 0 and 1");
        Problems(new() { Judge = new() { EvidenceChars = 5 } }).Count.ShouldBe(2);
        Problems(Bar(0.8, ("fixed", 0.9), ("question", null))).ShouldBeEmpty();
    }

    [Test]
    public async Task A_score_below_the_bar_is_decided_by_the_judge_and_both_readings_are_kept()
    {
        var models = new Models { ["first"] = ("fixed", 0.6), ["strong"] = ("will_fix", 0.7) };

        var (evt, signal, finding) = await ReplyAsync(Reply, Bar(0.8), models);

        models.Asked.Select(a => a.Provider).ShouldBe(["first", "strong"]);
        (evt.Intent, evt.IntentConfidence, finding.Status).ShouldBe((ReviewReplyIntent.WillFix, 0.7, ReviewFindingStatus.WillFix));
        (signal.Outcome, signal.Chain, signal.Provider).ShouldBe((ReviewReplyIntent.WillFix, "judge", "strong"));
        var judged = ReviewReplyJudgement.Parse(evt.IntentJudgementJson)!;
        judged.ShouldBe(new(0.8, new("fixed", ReviewReplyIntent.Fixed, 0.6, "first", "first-1"), true,
            new("will_fix", ReviewReplyIntent.WillFix, 0.7, "strong", "strong-1"), "judge"));
        signal.JudgementJson.ShouldBe(evt.IntentJudgementJson);
        models.Asked[1].Request.State.ShouldNotContain("0.6", customMessage: "the judge is not told the first reading");
    }

    [Test]
    [Arguments("fixed", 0.9, 0.8, null, false)]
    [Arguments("fixed", 0.8, 0.8, null, false)]
    [Arguments("fixed", 0.79, 0.8, null, true)]
    [Arguments("fixed", 0.84, null, 0.85, true)]
    [Arguments("question", 0.1, null, 0.85, false)]
    [Arguments("question", 0.7, 0.8, 0.85, true)]
    [Arguments("fixed", 0.6, 0.8, 0.5, false)]
    public async Task Each_outcome_has_its_own_bar_or_the_general_one(string answer, double score, double? general, double? forFixed, bool escalates)
    {
        var models = new Models { ["first"] = (answer, score), ["strong"] = ("other", 0.9) };
        var settings = Bar(general, forFixed is { } own ? [("fixed", own)] : []);

        var (evt, _, _) = await ReplyAsync(Reply, settings, models);

        models.Asked.Count.ShouldBe(escalates ? 2 : 1);
        var held = ReviewReplyJudgement.Parse(evt.IntentJudgementJson);
        if (answer == "question" && general is null)
            held.ShouldBeNull("no bar applies to it");
        else
            (held!.Escalated, held.DecidedBy).ShouldBe((escalates, escalates ? "judge" : "first"));
    }

    [Test]
    public async Task The_bar_is_held_against_the_first_model_only()
    {
        // The provider's own threshold would send 0.85 on to the second entry; the reply bar replaces it.
        var sure = new Models { ["first"] = ("question", 0.85), ["second"] = ("fixed", 0.99), Threshold = 0.95 };
        (await ReplyAsync(Reply, Bar(0.8), sure)).Event.Intent.ShouldBe(ReviewReplyIntent.Question);
        sure.Asked.Select(a => a.Provider).ShouldNotContain("strong");

        // The first model refuses and the fallback is sure of itself: its score says nothing, so the judge decides.
        var fallback = new Models { ["first"] = (null, 0), ["second"] = ("fixed", 0.99), ["strong"] = ("will_fix", 0.9) };
        var (evt, _, _) = await ReplyAsync(Reply, Bar(0.8), fallback);
        evt.Intent.ShouldBe(ReviewReplyIntent.WillFix);
        ReviewReplyJudgement.Parse(evt.IntentJudgementJson)!.Reason.ShouldBe("The answer came from second, not the first model.");
    }

    [Test]
    [Arguments(null, "The judge refused to answer.")]
    [Arguments("down", "The judge failed: ")]
    public async Task A_judge_that_gives_no_answer_leaves_the_first_reading(string? judge, string why)
    {
        var models = new Models { ["first"] = ("question", 0.6), ["strong"] = (judge, 0) };

        var (evt, signal, _) = await ReplyAsync(Reply, Bar(0.8), models);

        (evt.Intent, evt.IntentConfidence, signal.Provider).ShouldBe((ReviewReplyIntent.Question, 0.6, "first"));
        var held = ReviewReplyJudgement.Parse(evt.IntentJudgementJson)!;
        (held.Escalated, held.Judge, held.DecidedBy).ShouldBe((true, null, "first"));
        held.Reason!.ShouldStartWith(why);
    }

    [Test]
    public async Task A_judge_that_is_down_is_asked_once_per_sync()
    {
        var models = new Models { ["first"] = ("question", 0.6), ["strong"] = ("down", 0) };
        var replies = Enumerable.Range(1, 3).Select(i => new ReviewPendingReply(Finding(), Said($"{i}", "dana", Reply))).ToList();
        var trace = new ReviewReplyIntentTrace();

        var read = await ReviewReplyIntents.ClassifyAsync(replies, Bar(0.8), models.Chain(), null, default, trace);

        models.Asked.Count(a => a.Provider == "strong").ShouldBe(1);
        read["3"].Judgement!.Reason!.ShouldStartWith("The judge was not asked: it had just failed");
        trace.Failure.ShouldBeNull("the first readings stand");
    }

    // ---- The evidence ----

    [Test]
    public async Task The_judge_reads_the_thread_the_later_commits_and_the_cited_commit()
    {
        var models = new Models { ["first"] = ("fixed", 0.6), ["strong"] = ("fixed", 0.9) };

        var (evt, _, _) = await ReplyAsync("I believe this is sorted by f1a5e11, and #77 has the rest of it.", Bar(0.8), models, host =>
            host.Open(77, "The rest", "dana", Base, OutsideSha, [], ""));

        var state = models.Asked.Single(a => a.Provider == "strong").Request.State;
        state.ShouldContain("The lease is released before the flush\nThe release runs while the flush is pending.");
        state.ShouldContain("hugo: Which push has it?");
        state.ShouldContain("hugo (after this reply): Thanks, I will look.");
        state.ShouldContain("### This pull request's commits after the finding\n`f1a5e11` Hold the lease\n");
        state.ShouldNotContain("The first version", customMessage: "a commit from before the finding");
        state.ShouldContain("#77: open, not merged");
        state.ShouldContain("`f1a5e11`: in this pull request. \"Hold the lease\". It changes the finding's file.");
        state.ShouldContain("+await lease.ReleaseAfterFlushAsync();");
        models.Asked[0].Request.State.ShouldNotContain("### Commits the reply names");
        evt.Intent.ShouldBe(ReviewReplyIntent.Fixed);
    }

    [Test]
    public async Task A_cited_commit_that_is_not_in_the_pull_request_is_shown_as_such_and_fixes_nothing()
    {
        var models = new Models { ["first"] = ("fixed", 0.6), ["strong"] = ("fixed", 0.99) };

        var (evt, _, _) = await ReplyAsync("I believe this is sorted by 0b51de11, on the other branch.", Bar(0.8), models, host =>
        {
            host.RangeCommits[("acme/widgets", "0b51de11^", "0b51de11")] = [new CodeHostCommit(OutsideSha, [Base], "Hold it elsewhere")];
            host.RangeDiffs[("acme/widgets", Base, OutsideSha)] = Change("src/Elsewhere.cs");
        });

        var state = models.Asked.Single(a => a.Provider == "strong").Request.State;
        state.ShouldContain("`0b51de11`: NOT in this pull request. \"Hold it elsewhere\". It does not change the finding's file.\ndiff --git a/src/Elsewhere.cs");
        (evt.Intent, evt.IntentPick).ShouldBe((ReviewReplyIntent.FixClaimed, ReviewReplyIntent.Fixed));
    }

    [Test]
    public async Task The_evidence_keeps_to_its_budget_and_says_what_it_left_out()
    {
        var reply = new ReviewPendingReply(Finding(), Said("2", "dana", "Sorted by f1a5e11, I think.")) { Thread = [Said("1", "bot", "F1"), Said("0", "hugo", new string('x', 90_000)), Said("2", "dana", "Sorted")] };
        var commits = Commits(Host(h => h.Pr(42).Ranges[(RaisedSha, FixSha)] = ([], Change(File) + string.Concat(Enumerable.Repeat("+more();\n", 9000)))));

        var state = await ReviewReplyJudge.StateAsync(reply, new() { Chain = "judge", EvidenceChars = 4000 }, null, commits, default);
        state.Length.ShouldBeLessThan(4000 + 2000);
        state.ShouldContain("[89");
        state.ShouldContain("lease.ReleaseAfterFlushAsync()");

        (await ReviewReplyJudge.StateAsync(reply, new() { Chain = "judge" }, maxInputTokens: 3000, commits, default)).Length.ShouldBeLessThan(9000 - 2000, "it fits the chain's smallest model");
        (await ReviewReplyJudge.StateAsync(reply, new() { Chain = "judge" }, null, null, default)).ShouldContain("could not be read, so nothing the reply points at was checked");
    }

    [Test]
    public void Pull_requests_are_read_from_links_on_the_same_host_and_from_numbers()
    {
        const string here = "https://github.example/acme/widgets/pull/42";
        ReviewReplyJudge.NamedPullRequests("See https://github.example/acme/other/pull/7#discussion_r99, #12, acme/docs#3 and https://evil.example/a/b/pull/5. > no", here)
            .ShouldBe([("acme/other", 7), (null, 12), ("acme/docs", 3)]);
        ReviewReplyJudge.NamedPullRequests("> #12\nThe colour is &#39; and F1.", here).ShouldBeEmpty();
    }

    // ---- The layers ----

    [Test]
    [Arguments("""{"minConfidence":0.9}""", null)]
    [Arguments("""{"minConfidence":0.7}""", "minConfidence (0.8 -> 0.7)")]
    [Arguments("""{"minConfidence":null}""", "minConfidence (0.8 -> unset)")]
    [Arguments("""{"minConfidenceByOutcome":{"fixed":0.95,"question":0.85}}""", null)]
    [Arguments("""{"minConfidenceByOutcome":{"fixed":0.85}}""", "minConfidenceByOutcome.fixed (0.9 -> 0.85)")]
    [Arguments("""{"minConfidenceByOutcome":{"question":0.5}}""", "minConfidenceByOutcome.question (0.8 -> 0.5)")]
    [Arguments("""{"enabled":false}""", "enabled false")]
    [Arguments("""{"judge":{"chain":"nobody"}}""", "judge.chain judge -> nobody")]
    [Arguments("""{"judge":{"evidenceChars":50000}}""", null)]
    public void A_layer_may_raise_a_bar_and_not_lower_it(string change, string? refused)
    {
        var instance = new ReviewPolicySettings { ReplyIntent = Bar(0.8, ("fixed", 0.9)) };
        var layer = """{"replyIntent":""" + change + "}";

        var resolved = ReviewPolicyLayering.Resolve(instance, "acme/widgets", [Layer(layer, admin: false)]);
        if (refused is null)
            resolved.Warnings.ShouldBeEmpty();
        else
            resolved.Warnings.ShouldContain(w => w.Contains(refused), string.Join('\n', resolved.Warnings));

        ReviewPolicyLayering.Resolve(instance, "acme/widgets", [Layer(layer, admin: true)]).Warnings.ShouldBeEmpty("a review policy administrator may");
    }

    // ---- The figures ----

    [Test]
    public void The_figures_count_escalations_agreement_and_flipped_fixes_per_model_and_list()
    {
        static ReviewReplyReading Read(string outcome, string? model = "cheap-1") =>
            new(outcome, ReviewReplyIntents.ParseOutcome(outcome)!.Value, 0.6, model is null ? null : "cheap", model);
        static ReviewReplyReadingRow Row(ReviewReplyJudgement? held, string? set = null, string classifier = "model") =>
            new(classifier, set, "cheap", "cheap-1", held?.ToJson(), [], null);
        ReviewReplyJudgement Judged(string first, string? judge) =>
            new(0.8, Read(first), true, judge is null ? null : Read(judge, "strong-1"), judge is null ? "first" : "judge");

        var groups = ReviewReplyReadingStats.Groups(
        [
            Row(null), Row(null, classifier: "regex"), Row(new(0.8, Read("fixed"), false, null, "first")),
            Row(Judged("fixed", "fixed")), Row(Judged("fixed", "will_fix")), Row(Judged("question", "other")), Row(Judged("fixed", null)),
            Row(Judged("fixed", "fixed"), set: "abc"), Row(new(0.8, Read("other", null), true, Read("fixed"), "judge"), classifier: "model"),
        ]);

        groups.Select(g => (g.OptionSet, g.Model, g.Replies, g.Checked, g.Escalated, g.Judged, g.Agreed, g.FixedFlipped, g.JudgeFailed)).ShouldBe(
        [
            (null, "cheap-1", 6, 5, 4, 3, 1, 1, 1),
            (null, null, 1, 1, 1, 1, 0, 0, 0),
            ("abc", "cheap-1", 1, 1, 1, 1, 1, 0, 0),
        ]);
        (groups[0].EscalationRate, groups[0].AgreementRate).ShouldBe((0.8, 0.3333));
    }

    // ---- The 66 replies of GitHub #382 ----

    [Test]
    public async Task The_audited_replies_are_a_valid_suite_and_the_rules_read_them_right()
    {
        var root = Path.Combine(DockerStackDocuments.RepoRoot, "docs", "features", "012-review-engine", "evals");
        var suite = ReviewEvals.Validate(root, "reply-intent");
        (suite.Valid, suite.Warnings).ShouldBe((true, 0), string.Join("; ", suite.Cases.SelectMany(c => c.Errors.Concat(c.Warnings)).Select(e => e.Message)));
        var cases = Directory.GetFiles(Path.Combine(root, "reply-intent"), "*.yaml").Order(StringComparer.Ordinal).Select(f => ReviewEvals.Parse(System.IO.File.ReadAllText(f)).ReplyIntent!).ToList();
        cases.Sum(c => c.Replies.Count).ShouldBe(66);
        cases.Sum(c => c.Replies.Count(r => r.TextJudgeable)).ShouldBe(62);

        // The rules read some of them with no model. Case 30 ("Have addressed F9 in PR B") is their one known misread: its commit is in
        // no list of this pull request, so it is recorded as a claim and the next fix check decides.
        var wrong = new List<string>();
        foreach (var c in cases)
        {
            var read = await ReviewReplyIntents.ClassifyAsync(ReviewReplyIntentEvals.Pending(c), new(), null, null, default);
            for (var i = 0; i < c.Replies.Count; i++)
                if (read[$"{i + 1}"] is { Classifier: ReviewReplyIntents.RegexClassifier } rule && c.Replies[i] is { TextJudgeable: true } reply
                    && !reply.OutcomeIn.Contains(ReviewReplyIntents.OutcomeName(rule.Outcome)))
                    wrong.Add($"{reply.Source}: read as {rule.Outcome}, means {string.Join(" or ", reply.OutcomeIn)}");
        }

        wrong.ShouldBe(["GitHub #382 case30: read as Fixed, means will_fix or deferred"]);
    }

    // ---- Support ----

    private static ReviewReplyIntentSettings Bar(double? general, params (string Name, double? Bar)[] own) => new()
    {
        MinConfidence = general, Judge = new() { Chain = "judge" },
        MinConfidenceByOutcome = own.Length == 0 ? null : own.ToDictionary(o => o.Name, o => o.Bar),
    };

    private static List<string> Problems(ReviewReplyIntentSettings settings) =>
        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings { ReplyIntent = settings }).ToList();

    private static ReviewPolicyLayerInput Layer(string json, bool admin) =>
        new(ReviewPolicyLayering.TeamLayer, "acme/leasing", JsonNode.Parse(json)!.AsObject(), MayLowerGates: admin);

    private static ReviewFinding Finding() => new()
    {
        Id = Guid.NewGuid(), Key = "F1", Severity = ReviewSeverity.Major, FilePath = File, LineStart = 12, Title = "The lease is released before the flush",
        Body = "The release runs while the flush is pending.", Status = ReviewFindingStatus.Open, ExternalCommentId = "c1", CreatedAt = Now.AddMinutes(-10),
    };

    private static CodeHostThreadComment Said(string id, string by, string text) => new(id, by, text, Now, null);

    private static string Change(string path) =>
        $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -12,1 +12,1 @@\n-lease.Release();\n+await lease.ReleaseAfterFlushAsync();\n";

    private static ScriptedCodeHost Host(Action<ScriptedCodeHost>? setup = null)
    {
        var host = new ScriptedCodeHost();
        var pr = host.Open(42, "Release the lease after the save", "dana", Base, FixSha, [], "");
        pr.Commits.Add(new CodeHostCommit(RaisedSha, [Base], "The first version") { Author = new("Dana", null, "dana") });
        pr.Commits.Add(new CodeHostCommit(FixSha, [RaisedSha], "Hold the lease") { Author = new("Dana", null, "dana") });
        pr.Ranges[(RaisedSha, FixSha)] = ([], Change(File));
        setup?.Invoke(host);
        return host;
    }

    private static ReviewPullRequestCommits Commits(ScriptedCodeHost host) =>
        new(host, new CodeHostTarget("github", ReviewHost.GitHub, "acme/widgets", 42),
            _ => Task.FromResult(new List<ReviewIteration> { new() { Iteration = 1, Round = 1, HeadSha = RaisedSha }, new() { Iteration = 2, Round = 2, HeadSha = FixSha } }));

    /// <summary>One reply on F1's thread through the whole path: classified, judged, settled against the pull request and applied.</summary>
    private static async Task<(ReviewFindingEvent Event, ReviewLearnSignal Signal, ReviewFinding Finding)> ReplyAsync(string reply, ReviewReplyIntentSettings settings,
        Models models, Action<ScriptedCodeHost>? setup = null)
    {
        var commits = Commits(Host(setup));
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Status = ReviewRunStatus.AwaitingFixes,
            Subject = new ReviewSubject { Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 42, AuthorLogin = "dana" },
        };
        var finding = Finding();
        finding.RunId = run.Id;
        var thread = new CodeHostReviewThread("T1", IsResolved: false, IsOutdated: false, File, 12,
            [Said("c1", "antiphon", "**F1**"), Said("800", "hugo", "Which push has it?"), Said("801", "dana", reply), Said("802", "hugo", "Thanks, I will look.")]);
        // Only dana's reply is new: hugo's comments are on the finding already.
        foreach (var id in new[] { "800", "802" })
            finding.Events.Add(new() { ActorLogin = "hugo", Text = "seen\n\n" + ReviewThreadSync.Marker(id) });
        var pending = ReviewThreadSync.PendingReplies([finding], [thread]).Select(p => p with { Role = ReviewReplyRole.Author }).ToList();
        var settled = await ReviewReplyClaims.SettleAsync(pending,
            await ReviewReplyIntents.ClassifyAsync(pending, settings, models.Chain(), null, default, commits: commits), settings, commits, default);
        var events = new List<ReviewFindingEvent>();
        var signals = new List<ReviewLearnSignal>();
        ReviewThreadSync.Apply(run, [finding], [thread], Now, _ => { }, events.Add, classified: settled, addSignal: signals.Add);
        return (events.First(e => e.ActorLogin == "dana"), signals.ShouldHaveSingleItem(), finding);
    }

    /// <summary>Scripted providers: <c>first</c> then <c>second</c> on the classifier's chain, <c>strong</c> on the judge's. A null outcome refuses; "down" fails.</summary>
    private sealed class Models : Dictionary<string, (string? Outcome, double Score)>, IDecisionModel
    {
        public double Threshold { get; init; }
        public List<(string Provider, DecisionRequest Request)> Asked { get; } = [];

        public bool Serves(string dialect) => dialect == "fake";

        public DecisionChain Chain() => new([this], Options.Create(new ReviewDecisionSettings
        {
            Providers = new[] { "first", "second", "strong" }.ToDictionary(p => p,
                p => new ReviewDecisionProvider { Dialect = "fake", Model = p + "-1", ConfidenceThreshold = p == "first" ? Threshold : 0 }),
            Chains = new() { ["decisions-default"] = [new() { Provider = "first" }, new() { Provider = "second" }], ["judge"] = [new() { Provider = "strong" }] },
        }), TimeProvider.System, NullLogger<DecisionChain>.Instance);

        public Task<DecisionResult> DecideAsync(DecisionRequest request, DecisionOptions options, CancellationToken ct)
        {
            Asked.Add((options.ProviderId, request));
            var (outcome, score) = this.GetValueOrDefault(options.ProviderId);
            if (outcome == "down")
                throw new DecisionProviderException(DecisionFailureKind.Unavailable, "down");
            var answers = request.Questions.ToDictionary(q => q.Name, q => q.Kind == DecisionQuestionKind.Noul
                ? new DecisionAnswer(q.Name, q.Kind, "no", 1, new Dictionary<string, double> { ["yes"] = 0, ["no"] = 1 }, false)
                : q.Name.EndsWith("_intent", StringComparison.Ordinal) ? new DecisionAnswer(q.Name, q.Kind, outcome, score, null, Refused: outcome is null)
                : new DecisionAnswer(q.Name, q.Kind, "pr", 1, null, false), StringComparer.Ordinal);
            return Task.FromResult(new DecisionResult(answers, new DecisionUsage(1, 1), 0m, "actual", new DecisionServedBy(options.ProviderId, "Http", options.Model ?? "m")));
        }
    }
}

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
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2412: a PR comment or submitted review body that names a summary-only finding is recorded as that finding's reply.
/// In-memory findings and a fake decision delegate. No database, no code host, no clock wait.
/// </summary>
[Category("Unit")]
public sealed class ReviewConversationRepliesTests
{
    private const string Chain = "decisions-default";
    private static readonly DateTime Created = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = Created.AddHours(1);

    private const string WitnessTitle = "unrelated package bump on a reference that is still declared twice";
    private const string WitnessBody = "F8: the dependency this PR adds needs the new version, and the duplicate entries are gone.";

    [Test]
    public async Task Pr_comment_that_names_a_summary_only_finding_is_recorded()
    {
        var f8 = Finding("F8", WitnessTitle);
        var f80 = Finding("F80", "second finding about an unrelated cache policy", "src/Other.cs", 4);
        var result = await Apply([f8, f80], [Comment(WitnessBody, id: "c-author")]);

        result.Events.Count.ShouldBe(1);
        var evt = result.Events.Single();
        evt.FindingId.ShouldBe(f8.Id);
        evt.ActorLogin.ShouldBe("author");
        evt.Text.ShouldContain("the dependency this PR adds needs the new version");
        evt.Text.ShouldContain("(pr comment ");
        evt.Text.ShouldNotContain("code host comment");
        evt.Action.ShouldBe(ReviewFindingAction.Reply);
        f8.Status.ShouldBe(ReviewFindingStatus.Open);
    }

    [Test]
    public async Task Fixed_sentence_in_a_pr_comment_is_will_fix_on_the_fast_path()
    {
        var finding = Finding("F8", WitnessTitle);
        var model = new FakeModel();
        var result = await Apply([finding], [Comment("F8: fixed in abc1234")], model: model, settings: Enabled());

        model.Requests.ShouldBeEmpty();
        var evt = result.Events.ShouldHaveSingleItem();
        (evt.Action, evt.Intent).ShouldBe((ReviewFindingAction.Reply, (ReviewReplyIntent?)ReviewReplyIntent.FixClaimed), "GitHub #382: no code host backs abc1234 here");
        evt.IntentSource.ShouldBe("regex");
        finding.Status.ShouldBe(ReviewFindingStatus.WillFix);
        var signal = result.Signals.ShouldHaveSingleItem();
        (signal.Kind, signal.Classifier).ShouldBe(("reply-intent", "regex"));
    }

    [Test]
    public async Task By_design_in_a_pr_comment_disputes_the_finding()
    {
        var finding = Finding("F8", WitnessTitle);
        var result = await Apply([finding], [Comment("F8: by design")], settings: Enabled());

        result.Events.ShouldHaveSingleItem().Action.ShouldBe(ReviewFindingAction.Dispute);
        finding.Status.ShouldBe(ReviewFindingStatus.Disputed);
    }

    [Test]
    public async Task Submitted_review_body_that_names_the_finding_is_recorded()
    {
        foreach (var state in new[] { "COMMENTED", "CHANGES_REQUESTED", "APPROVED" })
        {
            var finding = Finding("F2", "producer and consumer parity is missing from the suite");
            var review = Review("r-" + state, "F2: added exhaustive producer/consumer parity coverage (fixed in abc1234)", state);
            var result = await Apply([finding], [], [review]);
            var evt = result.Events.ShouldHaveSingleItem();
            (evt.Action, evt.Intent).ShouldBe((ReviewFindingAction.Reply, (ReviewReplyIntent?)ReviewReplyIntent.FixClaimed), "GitHub #382: no code host backs abc1234 here");
            evt.Text.ShouldContain("(pr review ");
            finding.Status.ShouldBe(ReviewFindingStatus.WillFix);
        }

        var pending = Finding("F2", "producer and consumer parity is missing from the suite");
        var skipped = await Apply([pending], [],
        [
            Review("r-pending", "F2: added exhaustive producer/consumer parity coverage (fixed in abc1234)", "PENDING"),
            Review("r-empty", "   ", "COMMENTED"),
        ]);
        skipped.Events.ShouldBeEmpty();
    }

    [Test]
    public async Task Unique_title_binds_without_a_decision_call()
    {
        var finding = Finding("F8", WitnessTitle);
        var other = Finding("F2", "short", "src/Other.cs", 4);
        var model = new FakeModel();
        var result = await Apply([finding, other], [Comment(WitnessTitle)], model: model);

        model.Requests.ShouldBeEmpty();
        result.Events.ShouldHaveSingleItem().FindingId.ShouldBe(finding.Id);
    }

    [Test]
    public async Task Unique_file_and_line_binds_without_a_decision_call()
    {
        var finding = Finding("F8", WitnessTitle, "src/App.csproj", 12);
        var other = Finding("F2", "another long title that is not quoted here", "src/App.csproj", 99);
        var model = new FakeModel();
        var result = await Apply([finding, other], [Comment("Please see src/App.csproj:12 for the duplicate.")], model: model);

        model.Requests.ShouldBeEmpty();
        result.Events.ShouldHaveSingleItem().FindingId.ShouldBe(finding.Id);
    }

    [Test]
    public async Task Ambiguous_title_is_one_decision_call_and_none_records_nothing()
    {
        const string title = "duplicate package reference in the project file";
        var f8 = Finding("F8", title);
        var f2 = Finding("F2", title, "src/Other.csproj", 4);
        var none = new FakeModel { Answer = (name, kind) => new DecisionAnswer(name, kind, "none", 0.9, null, false) };
        var unanswered = await Apply([f8, f2], [Comment(title)], model: none, settings: Enabled());

        unanswered.Events.ShouldBeEmpty();
        var question = none.Requests.ShouldHaveSingleItem().Questions.ShouldHaveSingleItem();
        question.Name.ShouldBe("map_1");
        question.Options.Select(o => o.Value).ShouldBe(["F8", "F2", "none"]);

        var chosen = new FakeModel { Answer = (name, kind) => new DecisionAnswer(name, kind, "F8", 0.9, null, false) };
        var recorded = await Apply([f8, f2], [Comment(title, id: "c-choice")], model: chosen, settings: Enabled());
        recorded.Events.ShouldHaveSingleItem().FindingId.ShouldBe(f8.Id);
    }

    [Test]
    public async Task Bot_command_stranger_and_older_comment_record_nothing()
    {
        var finding = Finding("F8", WitnessTitle);
        var result = await Apply([finding],
        [
            Comment("F8: fixed in abc1234", author: "acme-reviewer[bot]", id: "c-bot"),
            Comment("F8: fixed in abc1234", author: "stranger", association: "NONE", id: "c-stranger"),
            Comment("F8: fixed in abc1234", at: Created.AddMinutes(-1), id: "c-old"),
            Comment("thanks, looks good", id: "c-thanks"),
            Comment("/antiphon recheck\nF8: fixed in abc1234", id: "c-command"),
        ], postingLogin: "acme-reviewer");

        var evt = result.Events.ShouldHaveSingleItem();
        (evt.Action, evt.Intent).ShouldBe((ReviewFindingAction.Reply, (ReviewReplyIntent?)ReviewReplyIntent.FixClaimed), "GitHub #382: no code host backs abc1234 here");
        evt.ActorLogin.ShouldBe("author");
        evt.Text.ShouldContain("F8: fixed in abc1234");
        evt.Text.ShouldNotContain("recheck");
        finding.Status.ShouldBe(ReviewFindingStatus.WillFix);
    }

    [Test]
    public async Task One_comment_that_names_two_findings_records_both()
    {
        var f2 = Finding("F2", "the producer side has no parity coverage yet");
        var f8 = Finding("F8", WitnessTitle);
        var result = await Apply([f2, f8], [Comment("F2: the producer side is covered\nF8: the consumer side is covered")]);

        result.Events.Count.ShouldBe(2);
        result.Events.ShouldContain(e => e.FindingId == f2.Id);
        result.Events.ShouldContain(e => e.FindingId == f8.Id);
    }

    [Test]
    public async Task A_second_apply_does_not_record_the_same_statement_again()
    {
        var finding = Finding("F8", WitnessTitle);
        var comments = new[] { Comment(WitnessBody, id: "c-once") };
        var events = new List<ReviewFindingEvent>();
        await Apply([finding], comments, events: events);
        await Apply([finding], comments, events: events);

        events.Count.ShouldBe(1);
    }

    [Test]
    public void Summary_list_tells_the_author_to_answer_with_the_finding_key()
    {
        var policy = new ReviewPolicySettings { SummaryOnlyDetails = true };
        var one = Render(policy, [], [Summary("F4")]);
        var hint = "Answer a finding with no inline thread in a PR comment as `F4: <answer>`.";
        var at = one.IndexOf(hint, StringComparison.Ordinal);
        at.ShouldBeGreaterThanOrEqualTo(0);
        one[(at + hint.Length)..].TrimStart('\n').ShouldStartWith("Listed here only:");

        // GitHub #261: with several, the example is the first summary-only key of the run and the line names them all.
        var several = Render(policy, [], [Summary("F2"), Summary("F4")]);
        var literal = "Answer a finding with no inline thread (F2 or F4) in a PR comment as `F2: <answer>`.";
        var severalAt = several.IndexOf(literal, StringComparison.Ordinal);
        severalAt.ShouldBeGreaterThanOrEqualTo(0);
        several[(severalAt + literal.Length)..].TrimStart('\n').ShouldStartWith("Listed here only:");
        several.ShouldNotContain("F8");
        ReviewConversationReplies.AnswerHint([Summary("F1"), Summary("F3"), Summary("F5")])
            .ShouldBe("Answer a finding with no inline thread (F1, F3 or F5) in a PR comment as `F1: <answer>`.");
        ReviewConversationReplies.AnswerHint([.. Enumerable.Range(1, 9).Select(i => Summary($"F{i}"))])
            .ShouldBe("Answer a finding with no inline thread (F1, F2, F3, F4, F5 and 4 more) in a PR comment as `F1: <answer>`.");
        ReviewConversationReplies.AnswerHint([]).ShouldBeNull();
        Render(policy, [], []).ShouldNotContain("Answer a finding with no inline thread");

        var inline = Render(policy, [Summary("F1")], []);
        inline.ShouldNotContain("Answer a finding with no inline thread");
    }

    [Test]
    public void ParseSubmittedReview_keeps_a_submitted_body_and_skips_pending_and_empty()
    {
        var kept = Parse("""
            {"id":80,"user":{"login":"octocat"},"body":"F2: fixed in abc1234","state":"COMMENTED","html_url":"https://github.com/acme/widgets/pull/12#pullrequestreview-80","author_association":"OWNER","submitted_at":"2026-12-10T12:00:00Z"}
            """);
        kept.ShouldNotBeNull();
        (kept.Id, kept.AuthorLogin, kept.AuthorAssociation, kept.State, kept.PrNumber).ShouldBe(("80", "octocat", "OWNER", "COMMENTED", 12));
        kept.Body.ShouldContain("fixed in abc1234");
        kept.SubmittedAt.ShouldBe(new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc));

        Parse(ReviewJson("CHANGES_REQUESTED", "please change this")).ShouldNotBeNull().State.ShouldBe("CHANGES_REQUESTED");
        Parse(ReviewJson("APPROVED", "ship it")).ShouldNotBeNull().State.ShouldBe("APPROVED");
        Parse(ReviewJson("PENDING", "still writing")).ShouldBeNull();
        Parse(ReviewJson("COMMENTED", "  ")).ShouldBeNull();
        Parse(ReviewJson("DISMISSED", "no longer")).ShouldBeNull();
    }

    /// <summary>
    /// CARD-2154 (D-7): an APPROVED review is kept with its login and submitted time whatever its body (an approval usually has
    /// none); any other state, a missing time or an empty login is not an approval.
    /// </summary>
    [Test]
    public void ParseApproval_keeps_an_empty_approved_review_and_its_submitted_time()
    {
        var empty = ParseApproval("""{"id":90,"user":{"login":"octocat"},"body":"","state":"APPROVED","submitted_at":"2026-12-10T12:00:00Z"}""");
        empty.ShouldNotBeNull("an approval with an empty body is still an approval");
        (empty.Login, empty.SubmittedAt).ShouldBe(("octocat", new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc)));

        ParseApproval("""{"id":91,"user":{"login":"erin"},"body":"","state":"CHANGES_REQUESTED","submitted_at":"2026-12-10T12:00:00Z"}""").ShouldBeNull();
        ParseApproval("""{"id":92,"user":{"login":"erin"},"body":"a note","state":"COMMENTED","submitted_at":"2026-12-10T12:00:00Z"}""").ShouldBeNull();
        ParseApproval("""{"id":93,"user":{"login":"octocat"},"body":"","state":"APPROVED"}""").ShouldBeNull("no time is not an approval time");
        ParseApproval("""{"id":94,"user":{"login":""},"body":"","state":"APPROVED","submitted_at":"2026-12-10T12:00:00Z"}""").ShouldBeNull("no login");
        ParseApproval("""{"id":95,"user":{"login":"octocat"},"body":"","state":"APPROVED","created_at":"2026-12-09T08:30:00Z"}""")
            .ShouldNotBeNull().SubmittedAt.ShouldBe(new DateTime(2026, 12, 9, 8, 30, 0, DateTimeKind.Utc));
    }

    /// <summary>CARD-2154 (D-7): the approval list pages <c>pulls/{n}/reviews</c> and keeps only the APPROVED reviews, empty bodies included.</summary>
    [Test]
    public async Task ListApprovalsAsync_keeps_only_approved_reviews()
    {
        const string page = """
            [
              {"id":1,"user":{"login":"octocat"},"body":"","state":"APPROVED","submitted_at":"2026-12-10T12:00:00Z"},
              {"id":2,"user":{"login":"erin"},"body":"please change","state":"CHANGES_REQUESTED","submitted_at":"2026-12-10T12:01:00Z"},
              {"id":3,"user":{"login":"erin"},"body":"a note","state":"COMMENTED","submitted_at":"2026-12-10T12:02:00Z"},
              {"id":4,"user":{"login":"dana"},"body":"ship it","state":"APPROVED","submitted_at":"2026-12-10T12:03:00Z"}
            ]
            """;
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(page, Encoding.UTF8, "application/json") });
        var settings = new ReviewCodeHostSettings();
        settings.Hosts["ghe"] = new ReviewCodeHost { Kind = ReviewHost.GitHub, BaseUrl = "https://ghe.example/api/v3/", Token = "tok-ghe" };
        var host = new GitHubCodeHost(new HttpClient(handler), Options.Create(settings), new CodeHostResponseCache());
        var target = new CodeHostTarget("ghe", ReviewHost.GitHub, "acme/widgets", 42)
        {
            Repository = new CodeHostRepositoryIdentity(new Uri("https://ghe.example/api/v3/"), 501),
        };

        var approvals = await host.ListApprovalsAsync(target, CancellationToken.None);

        approvals.Select(a => a.Login).ShouldBe(["octocat", "dana"]);
        var request = handler.Requests.ShouldHaveSingleItem();
        request.AbsolutePath.ShouldEndWith("/pulls/42/reviews");
        request.Query.ShouldStartWith("?per_page=");
        request.Query.ShouldEndWith("&page=1");
    }

    /// <summary>GitHub #334: an approval carries the head it approved, its id and the approver's association; a later change request replaces it.</summary>
    [Test]
    public async Task GH334_approvals_carry_their_head_and_a_later_change_request_replaces_one()
    {
        ParseApproval("""{"id":96,"user":{"login":"dana"},"state":"APPROVED","commit_id":"abc123","author_association":"MEMBER","submitted_at":"2026-12-10T12:00:00Z"}""")
            .ShouldBe(new CodeHostApproval("dana", new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc), "abc123", "96", "MEMBER"));

        const string page = """
            [
              {"id":1,"user":{"login":"octocat"},"body":"","state":"APPROVED","commit_id":"c1","submitted_at":"2026-12-10T12:00:00Z"},
              {"id":2,"user":{"login":"octocat"},"body":"one more thing","state":"CHANGES_REQUESTED","submitted_at":"2026-12-10T12:05:00Z"},
              {"id":3,"user":{"login":"dana"},"body":"","state":"CHANGES_REQUESTED","submitted_at":"2026-12-10T11:00:00Z"},
              {"id":4,"user":{"login":"dana"},"body":"","state":"APPROVED","commit_id":"c2","submitted_at":"2026-12-10T12:10:00Z"}
            ]
            """;
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(page, Encoding.UTF8, "application/json") });
        var settings = new ReviewCodeHostSettings();
        settings.Hosts["ghe"] = new ReviewCodeHost { Kind = ReviewHost.GitHub, BaseUrl = "https://ghe.example/api/v3/", Token = "tok-ghe" };
        var host = new GitHubCodeHost(new HttpClient(handler), Options.Create(settings), new CodeHostResponseCache());
        var target = new CodeHostTarget("ghe", ReviewHost.GitHub, "acme/widgets", 42)
        {
            Repository = new CodeHostRepositoryIdentity(new Uri("https://ghe.example/api/v3/"), 501),
        };

        var approvals = await host.ListApprovalsAsync(target, CancellationToken.None);

        approvals.Select(a => (a.Login, a.CommitSha, a.Current)).ShouldBe([("octocat", "c1", false), ("dana", "c2", true)]);
    }

    private static CodeHostApproval? ParseApproval(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return GitHubCodeHost.ParseApproval(doc.RootElement);
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            var response = respond(request);
            response.RequestMessage ??= request;
            return Task.FromResult(response);
        }
    }

    private static CodeHostSubmittedReview? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return GitHubCodeHost.ParseSubmittedReview(doc.RootElement);
    }

    private static string ReviewJson(string state, string body) =>
        $$"""{"id":81,"user":{"login":"octocat"},"body":{{JsonSerializer.Serialize(body)}},"state":"{{state}}","html_url":"https://github.com/acme/widgets/pull/12#pullrequestreview-81","author_association":"OWNER","submitted_at":"2026-12-10T12:00:00Z"}""";

    private static ReviewReplyIntentSettings Enabled() => new() { Enabled = true };

    private static ReviewFinding Finding(string key, string title, string path = "src/App.csproj", int line = 12) => new()
    {
        Id = Guid.NewGuid(),
        Key = key,
        Title = title,
        FilePath = path,
        LineStart = line,
        Anchor = "a",
        Body = "b",
        Severity = ReviewSeverity.Major,
        Status = ReviewFindingStatus.Open,
        CreatedAt = Created,
        UpdatedAt = Created,
    };

    private static CodeHostConversationComment Comment(string body, string author = "author", string association = "OWNER",
        DateTime? at = null, string id = "c1") =>
        new(id, 12, author, association, body, at ?? Created.AddMinutes(10));

    private static CodeHostSubmittedReview Review(string id, string body, string state) =>
        new(id, 12, "author", "OWNER", body, state, Created.AddMinutes(10));

    private static Task<Applied> Apply(IReadOnlyList<ReviewFinding> findings, IReadOnlyList<CodeHostConversationComment> comments,
        IReadOnlyList<CodeHostSubmittedReview>? reviews = null, FakeModel? model = null, ReviewReplyIntentSettings? settings = null,
        string? postingLogin = null, List<ReviewFindingEvent>? events = null) =>
        ApplyCore(findings, comments, reviews ?? [], model, settings, postingLogin, events);

    private static async Task<Applied> ApplyCore(IReadOnlyList<ReviewFinding> findings, IReadOnlyList<CodeHostConversationComment> comments,
        IReadOnlyList<CodeHostSubmittedReview> reviews, FakeModel? model, ReviewReplyIntentSettings? settings, string? postingLogin,
        List<ReviewFindingEvent>? events)
    {
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(),
            Status = ReviewRunStatus.AwaitingFixes,
            Subject = new ReviewSubject { Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 12 },
        };
        foreach (var finding in findings)
            finding.RunId = run.Id;
        events ??= [];
        var signals = new List<ReviewLearnSignal>();
        await ReviewConversationReplies.ApplyAsync(run, findings, comments, reviews, postingLogin, "author", true,
            settings ?? new ReviewReplyIntentSettings { Enabled = false }, ChainOf(model), null, Now, evt =>
            {
                events.Add(evt);
                var finding = findings.First(f => f.Id == evt.FindingId);
                if (!finding.Events.Contains(evt))
                    finding.Events.Add(evt);
            }, signals.Add, CancellationToken.None);
        return new Applied(events, signals);
    }

    private static DecisionChain? ChainOf(FakeModel? model)
    {
        if (model is null)
            return null;
        var settings = new ReviewDecisionSettings
        {
            Providers = { ["cheap"] = new ReviewDecisionProvider { Dialect = "fake", Model = "cheap-1" } },
            Chains = { [Chain] = [new() { Provider = "cheap" }] },
        };
        return new DecisionChain([model], Options.Create(settings), TimeProvider.System, NullLogger<DecisionChain>.Instance);
    }

    private static ReviewFinding Summary(string key) => new()
    {
        Key = key,
        Severity = ReviewSeverity.Major,
        FilePath = "src/Lease.cs",
        LineStart = 5,
        Title = "The constructor never takes the lock",
        Body = "The lease is usable before it holds the lock.",
    };

    private static string Render(ReviewPolicySettings policy, IReadOnlyList<ReviewFinding> inline, IReadOnlyList<ReviewFinding> summaryOnly)
    {
        var services = new ServiceCollection().AddSingleton(Options.Create(policy)).BuildServiceProvider();
        var walk = new ReviewWalk(services, null!, null!, new ReviewRun { Round = 1, Subject = new ReviewSubject { Repo = "acme/widgets" } },
            new ReviewIteration { Iteration = 1 }, ReviewWorkflowYaml.LoadDefault(), TimeProvider.System);
        var node = walk.Workflow.Node("publish")!;
        return ReviewSummaryRenderer.Render(walk, node, null, null, inline, summaryOnly, 0, null, false).Body.ReplaceLineEndings("\n");
    }

    private sealed record Applied(List<ReviewFindingEvent> Events, List<ReviewLearnSignal> Signals);

    /// <summary>Answers from <see cref="Answer"/>; a missing answer is a refusal.</summary>
    private sealed class FakeModel : IDecisionModel
    {
        public Func<string, DecisionQuestionKind, DecisionAnswer?> Answer { get; init; } = (_, _) => null;
        public List<DecisionRequest> Requests { get; } = [];

        public bool Serves(string dialect) => dialect == "fake";

        public Task<DecisionResult> DecideAsync(DecisionRequest request, DecisionOptions options, CancellationToken ct)
        {
            Requests.Add(request);
            var answers = request.Questions.Select(q => Answer(q.Name, q.Kind)).Where(a => a is not null)
                .ToDictionary(a => a!.Name, a => a!, StringComparer.Ordinal);
            return Task.FromResult(new DecisionResult(answers, new DecisionUsage(10, 2), 0.001m, "actual",
                new DecisionServedBy(options.ProviderId, "Http", options.Model ?? "m")));
        }
    }
}

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Web;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Review;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2412: <see cref="ReviewService.SyncThreadsAsync"/> records a PR comment that names a summary-only finding
/// when the thread list is empty or the thread read fails, and a listing failure keeps a thread reply already added.
/// </summary>
[Category("Integration")]
[NotInParallel("c2412-reply-sync")]
[ParallelLimiter<ProcessSpawnLimit>]
[ClassDataSource<ReviewConversationReplySyncTests.Factory>(Shared = SharedType.PerClass)]
public sealed class ReviewConversationReplySyncTests(ReviewConversationReplySyncTests.Factory factory)
{
    // GitHub #382, #385: claims no fix, so no commit is looked up and the request lists below are the reply reads alone.
    private const string Body = "F8: the consumer side is covered";
    private static readonly DateTime Stamp = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task C2574_no_own_findings_still_imports_and_tracks_external_threads_without_conversation_reads(CancellationToken ct)
    {
        var run = NewRun(257401, Stamp);
        await using var scope = factory.Services.CreateAsyncScope();
        using var github = new ReplyHandler(run);
        using var client = new HttpClient(github);
        var sync = await PrepareSyncAsync(scope.ServiceProvider, run, client, ct);
        github.Threads = [new
        {
            id = "external-thread", path = "file.cs", line = 7,
            comments = new { nodes = new[] { new { databaseId = 99, author = new { login = "peer" }, body = "Check this", createdAt = Stamp } } }
        }];
        var first = await sync(ct);
        (first.Threads, first.Imported).ShouldBe((1, 1));
        var imported = run.Findings.ShouldHaveSingleItem();
        imported.ExternalCommentId.ShouldBe("99");
        imported.Flags.ShouldContain(ReviewThreadSync.ExternalFlag);
        var second = await sync(ct);
        (second.Threads, second.Imported).ShouldBe((1, 0));
        github.Paths.ShouldBe(new[] { github.Pull, "/api/graphql", github.Pull, "/api/graphql" });
    }

    [Test]
    public async Task C2574_mixed_findings_list_from_the_oldest_own_finding_and_trusted_replies_need_no_author_read(CancellationToken ct)
    {
        var run = NewRun(257402, Stamp);
        run.Findings.Add(new ReviewFinding
        {
            Id = Guid.NewGuid(), RunId = run.Id, Key = "F1", Flags = ["EXTERNAL"], CreatedAt = Stamp, UpdatedAt = Stamp,
        });
        var first = Stamp.AddMinutes(2);
        run.Findings.Add(NewFinding(run, first));
        run.Findings.Add(NewFinding(run, Stamp.AddMinutes(4), "F9"));
        await using var scope = factory.Services.CreateAsyncScope();
        using var github = new ReplyHandler(run);
        using var client = new HttpClient(github);
        var sync = await PrepareSyncAsync(scope.ServiceProvider, run, client, ct);
        github.Comments =
        [
            github.Comment(11, "team", "MEMBER"),
            github.Comment(12, "robot", "NONE"),
            github.Comment(14, "peer", "MEMBER", created: first),
            // An edit can put an older comment in the listing without making it a reply to F8.
            github.Comment(15, "early", "MEMBER", created: first.AddSeconds(-1), updated: first.AddSeconds(1)),
            github.Comment(16, "robot", "MEMBER"),
        ];
        github.Reviews = [github.Review(13, "maintainer", "COLLABORATOR")];
        await sync(ct);
        await AssertRepliesAsync(run, [("comment", 11, "team"), ("comment", 14, "peer"), ("review", 13, "maintainer")], ct);
        github.Paths.ShouldBe(new[] { github.Pull, "/api/graphql", github.IssueComments, github.Pull + "/reviews" });
        github.CommentQueries.ShouldHaveSingleItem().ShouldContain("since=2026-12-10T12:01:59Z");
    }

    [Test]
    public async Task C2574_author_only_replies_require_a_live_read_after_both_listings_and_fail_closed(CancellationToken ct)
    {
        var run = NewRun(257403, Stamp);
        run.Findings.Add(NewFinding(run, Stamp));
        await using var scope = factory.Services.CreateAsyncScope();
        using var github = new ReplyHandler(run);
        using var client = new HttpClient(github);
        var sync = await PrepareSyncAsync(scope.ServiceProvider, run, client, ct);
        github.Reviews = [github.Review(21, "live", "NONE"), github.Review(22, "author", "NONE")];
        await sync(ct);
        await AssertRepliesAsync(run, [("review", 21, "live")], ct);
        github.Reviews = [];
        github.Comments = [github.Comment(23, "live", "CONTRIBUTOR"), github.Comment(24, "author", "NONE")];
        await sync(ct);
        await AssertRepliesAsync(run, [("comment", 23, "live"), ("review", 21, "live")], ct);
        // Both reads use the same endpoint. Allow the thread node lookup, then deny the author lookup.
        github.PullResponses.Enqueue(HttpStatusCode.OK);
        github.PullResponses.Enqueue(HttpStatusCode.Forbidden);
        github.Comments = [github.Comment(25, "live", "NONE"), github.Comment(26, "owner", "OWNER"), github.Comment(29, "author", "NONE")];
        await sync(ct);
        await AssertRepliesAsync(run, [("comment", 23, "live"), ("comment", 26, "owner"), ("review", 21, "live")], ct);
        var listing = new[] { github.Pull, "/api/graphql", github.IssueComments, github.Pull + "/reviews" };
        github.PullResponses.ShouldBeEmpty();
        github.FailReviews = true;
        github.Comments = [github.Comment(27, "live", "NONE"), github.Comment(28, "owner", "OWNER")];
        await sync(ct);
        await AssertRepliesAsync(run, [("comment", 23, "live"), ("comment", 26, "owner"), ("review", 21, "live")], ct);
        github.Paths.ShouldBe(Enumerable.Range(0, 3).SelectMany(_ => listing.Append(github.Pull)).Concat(listing));
    }

    [Test]
    [Arguments(257404, "comment", "author", HttpStatusCode.OK, "accept", ReviewFindingStatus.Disputed, "escalated")]
    [Arguments(257405, "review", "opener", HttpStatusCode.Forbidden, "accept", ReviewFindingStatus.Disputed, "escalated")]
    [Arguments(257406, "comment", "LIVE", HttpStatusCode.OK, "accept", ReviewFindingStatus.Accepted, "author-accepted")]
    [Arguments(257407, "comment", "author", HttpStatusCode.ServiceUnavailable, "hold", ReviewFindingStatus.Disputed, "escalated")]
    [Arguments(257408, "review", "live", HttpStatusCode.OK, "hold", ReviewFindingStatus.Disputed, "author-held")]
    public async Task C2574_author_settlement_requires_live_proof_even_for_collaborators(int number, string kind, string actor,
        HttpStatusCode lookup, string mode, ReviewFindingStatus status, string settlement, CancellationToken ct)
    {
        const string dispute = "F8: by design";
        var run = NewRun(number, Stamp);
        run.Subject.OpenedByLogin = "opener";
        run.Findings.Add(NewFinding(run, Stamp));
        await using var scope = factory.Services.CreateAsyncScope();
        using var github = new ReplyHandler(run);
        using var client = new HttpClient(github);
        // Route ordinary disputes straight to the gate so no adjudicator decision can mask author settlement.
        var policy = Options.Create(new ReviewPolicySettings { Disputes = new() { AuthorAcceptsRisk = mode, MaxHolds = 0 } });
        var sync = await PrepareSyncAsync(scope.ServiceProvider, run, client, policy, ct);
        github.PullResponses.Enqueue(HttpStatusCode.OK);
        github.PullResponses.Enqueue(lookup);
        if (kind == "comment")
            github.Comments = [github.Comment(31, actor, "COLLABORATOR", body: dispute)];
        else
            github.Reviews = [github.Review(31, actor, "COLLABORATOR", dispute)];
        // Force the failed reads even on the old path that skipped association-trusted batches.
        if (lookup != HttpStatusCode.OK)
            github.Comments = [.. github.Comments, github.Comment(32, "live", "NONE")];

        await sync(ct);

        await using var read = factory.Services.CreateAsyncScope();
        var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
        var saved = await db.ReviewFindings.AsNoTracking().Include(f => f.Events).SingleAsync(f => f.RunId == run.Id, ct);
        saved.Events.Count.ShouldBe(2);
        var reply = saved.Events.Single(e => e.Action == ReviewFindingAction.Dispute);
        reply.ActorLogin.ShouldBe(actor);
        reply.Intent.ShouldBe(ReviewReplyIntent.ByDesign);
        reply.Text.ShouldBe($"{dispute}\n\n(pr {kind} 31 F8)");
        var settled = saved.Events.Single(e => e.Action == ReviewFindingAction.Reply);
        settled.ActorLogin.ShouldBe(ReviewWalk.BotLogin);
        saved.Status.ShouldBe(status);
        settled.Text!.ShouldEndWith($"<!-- antiphon:dispute:{settlement} -->");
        github.PullResponses.ShouldBeEmpty();
        github.Paths.ShouldBe(new[] { github.Pull, "/api/graphql", github.IssueComments, github.Pull + "/reviews", github.Pull });
    }

    [Test]
    [Arguments(257409, "accept", ReviewFindingStatus.Accepted, "author-accepted")]
    [Arguments(257410, "hold", ReviewFindingStatus.Disputed, "author-held")]
    public async Task C2574_author_settlement_survives_an_earlier_collaborator_dispute(int number, string mode,
        ReviewFindingStatus status, string decision, CancellationToken ct)
    {
        var run = NewRun(number, Stamp);
        using var github = new ReplyHandler(run);
        // The collaborator matches the stored author, but only the submitted review has live author proof.
        github.Comments = [github.Comment(41, "author", "COLLABORATOR", Stamp.AddMinutes(2), body: "F8: by design")];
        github.Reviews = [github.Review(42, "live", "MEMBER", "F8: by design")];

        await AssertDecisionAndReplayAsync(run, github, mode, status, decision,
            [("comment 41", "author", Stamp.AddMinutes(2)), ("review 42", "live", Stamp.AddMinutes(3))], ct);
    }

    [Test]
    [Arguments(257411, false)]
    [Arguments(257412, true)]
    public async Task C2574_author_settlement_holds_once_when_a_review_arrives_during_sync(int number, bool mixed, CancellationToken ct)
    {
        var run = NewRun(number, Stamp);
        using var github = new ReplyHandler(run);
        var submitted = Stamp.AddHours(2).AddSeconds(1);
        github.Reviews = [github.Review(51, "live", "NONE", "F8: by design", submitted)];
        if (mixed)
        {
            github.Comments = [github.Comment(52, "live", "MEMBER", body: "F8: by design")];
            github.Reviews = [.. github.Reviews, github.Review(53, "peer", "COLLABORATOR", "F8: by design", submitted.AddSeconds(1))];
        }

        await AssertDecisionAndReplayAsync(run, github, "hold", ReviewFindingStatus.Disputed, "author-held",
            mixed ? [("comment 52", "live", Stamp.AddMinutes(3)), ("review 51", "live", submitted), ("review 53", "peer", submitted.AddSeconds(1))]
                  : [("review 51", "live", submitted)], ct);
    }

    [Test]
    [Arguments(257417, HttpStatusCode.OK)]
    [Arguments(257418, HttpStatusCode.Forbidden)]
    public async Task C2574_author_settlement_escalates_once_when_a_late_collaborator_is_unverified(int number,
        HttpStatusCode lookup, CancellationToken ct)
    {
        var run = NewRun(number, Stamp);
        var finding = NewFinding(run, Stamp);
        finding.ExternalCommentId = "inline-8";
        run.Findings.Add(finding);
        using var github = new ReplyHandler(run);
        var submitted = Stamp.AddHours(2).AddSeconds(1);
        github.Reviews = [github.Review(71, "author", "COLLABORATOR", "F8: by design", submitted)];
        // Both passes read the thread node first, then see a different live author or a denial.
        foreach (var response in new[] { HttpStatusCode.OK, lookup, HttpStatusCode.OK, lookup })
            github.PullResponses.Enqueue(response);

        var replayed = await AssertSyncAndReplayAsync(run, github, "accept", saved =>
        {
            saved.Status.ShouldBe(ReviewFindingStatus.Disputed);
            var dispute = saved.Events.Single(e => e.Action == ReviewFindingAction.Dispute);
            dispute.ActorLogin.ShouldBe("author");
            dispute.Intent.ShouldBe(ReviewReplyIntent.ByDesign);
            dispute.CreatedAt.ShouldBe(submitted);
            dispute.Text.ShouldBe("F8: by design\n\n(pr review 71 F8)");
            var reply = saved.Events.Where(e => e.SyncState == ReviewSyncState.Pending).ShouldHaveSingleItem();
            reply.ActorLogin.ShouldBe(ReviewWalk.BotLogin);
            reply.Action.ShouldBe(ReviewFindingAction.Reply);
            reply.Text!.ShouldEndWith("<!-- antiphon:dispute:escalated -->");
            saved.Events.Count.ShouldBe(2);
        }, expectGate: true, ct);
        replayed.Events.Single(e => e.Action == ReviewFindingAction.Reply).CreatedAt.ShouldBe(submitted);
        github.PullResponses.ShouldBeEmpty();
    }

    [Test]
    [Arguments(257413, "accept", false)]
    [Arguments(257414, "hold", false)]
    [Arguments(257415, "accept", true)]
    [Arguments(257416, "hold", true)]
    public async Task C2574_author_settlement_respects_an_intervening_member_deferral(int number, string mode,
        bool deferInReview, CancellationToken ct)
    {
        const string dispute = "F4: by design";
        const string defer = "F4: Agreed. Deferred to TICKET-12.";
        var run = NewRun(number, Stamp);
        run.Findings.Add(NewFinding(run, Stamp, "F4"));
        using var github = new ReplyHandler(run);
        var first = github.Comment(61, "peer", "COLLABORATOR", Stamp.AddMinutes(1), body: dispute);
        if (deferInReview)
        {
            // The comment listing arrives first, but the review predates the author's comment.
            github.Comments = [first, github.Comment(63, "live", "NONE", Stamp.AddMinutes(3), body: dispute)];
            github.Reviews = [github.Review(62, "team", "MEMBER", defer, Stamp.AddMinutes(2))];
        }
        else
        {
            github.Comments = [first, github.Comment(62, "team", "MEMBER", Stamp.AddMinutes(2), body: defer)];
            github.Reviews = [github.Review(63, "live", "NONE", dispute, Stamp.AddMinutes(3))];
        }

        await AssertSyncAndReplayAsync(run, github, mode, saved =>
        {
            var memberSource = deferInReview ? "review" : "comment";
            var authorSource = deferInReview ? "comment" : "review";
            saved.Events.ShouldContain(e => e.ActorLogin == "peer" && e.CreatedAt == Stamp.AddMinutes(1)
                && e.Action == ReviewFindingAction.Dispute && e.Text == $"{dispute}\n\n(pr comment 61 F4)");
            saved.Events.ShouldContain(e => e.ActorLogin == "team" && e.CreatedAt == Stamp.AddMinutes(2)
                && e.Intent == ReviewReplyIntent.Deferred && e.Action == ReviewFindingAction.Defer
                && e.ReasonCategory == ReviewReasonCategory.FixLater && e.Text == $"{defer}\n\n(pr {memberSource} 62 F4)");
            saved.Events.ShouldContain(e => e.ActorLogin == "live" && e.CreatedAt == Stamp.AddMinutes(3)
                && e.Action == ReviewFindingAction.Dispute && e.Intent == ReviewReplyIntent.ByDesign
                && e.Text == $"{dispute}\n\n(pr {authorSource} 63 F4)");
            saved.Status.ShouldBe(ReviewFindingStatus.Deferred);
            saved.Events.ShouldNotContain(e => e.Text!.Contains("<!-- antiphon:dispute:author-"));
            saved.Events.Count.ShouldBe(3);
        }, expectGate: false, ct);
    }

    private Task AssertDecisionAndReplayAsync(ReviewRun run, ReplyHandler github, string mode, ReviewFindingStatus status,
        string decision, (string Source, string Actor, DateTime At)[] disputes, CancellationToken ct)
    {
        run.Findings.Add(NewFinding(run, Stamp));
        return AssertSyncAndReplayAsync(run, github, mode, saved =>
        {
            foreach (var dispute in disputes)
                saved.Events.ShouldContain(e => e.Action == ReviewFindingAction.Dispute && e.Intent == ReviewReplyIntent.ByDesign
                    && e.ActorLogin == dispute.Actor && e.CreatedAt == dispute.At && e.Text == $"F8: by design\n\n(pr {dispute.Source} F8)");
            var settlement = saved.Events.Where(e => e.ActorLogin == ReviewWalk.BotLogin).ShouldHaveSingleItem();
            settlement.Action.ShouldBe(ReviewFindingAction.Reply);
            settlement.Text!.ShouldEndWith($"<!-- antiphon:dispute:{decision} -->");
            if (mode == "accept")
                settlement.Text!.ShouldContain("live says this is by design");
            saved.Events.Count.ShouldBe(disputes.Length + 1);
            saved.Status.ShouldBe(status);
        }, expectGate: false, ct);
    }

    private async Task<ReviewFinding> AssertSyncAndReplayAsync(ReviewRun run, ReplyHandler github, string mode,
        Action<ReviewFinding> assertFinding, bool expectGate, CancellationToken ct)
    {
        using var client = new HttpClient(github, disposeHandler: false);
        var policy = Options.Create(new ReviewPolicySettings { Disputes = new() { AuthorAcceptsRisk = mode, MaxHolds = 0 } });
        await using (var first = factory.Services.CreateAsyncScope())
        {
            var sync = await PrepareSyncAsync(first.ServiceProvider, run, client, policy, ct);
            await sync(ct);
        }
        var original = await ReadDecisionAsync();

        // Reload the run in a fresh scope so only persisted markers can prevent a duplicate decision.
        await using (var replay = factory.Services.CreateAsyncScope())
        {
            var db = replay.ServiceProvider.GetRequiredService<AppDbContext>();
            var reloaded = await db.ReviewRuns.Include(r => r.Subject).SingleAsync(r => r.Id == run.Id, ct);
            var service = CreateService(replay.ServiceProvider, client, policy);
            (await service.SyncThreadsAsync(reloaded, Stamp.AddHours(3), ct)).ShouldNotBeNull();
            await db.SaveChangesAsync(ct);
        }
        var replayed = await ReadDecisionAsync();
        replayed.Events.Select(e => e.Id).Order().ShouldBe(original.Events.Select(e => e.Id).Order());
        var requests = new[] { github.Pull, "/api/graphql", github.IssueComments, github.Pull + "/reviews", github.Pull };
        github.Paths.ShouldBe(requests.Concat(requests));
        return replayed;

        async Task<ReviewFinding> ReadDecisionAsync()
        {
            await using var read = factory.Services.CreateAsyncScope();
            var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
            var saved = await db.ReviewFindings.AsNoTracking().Include(f => f.Events).SingleAsync(f => f.RunId == run.Id, ct);
            assertFinding(saved);
            var gates = await db.ReviewGates.Where(g => g.RunId == run.Id && g.Kind == ReviewGateKind.DisputedFindings).ToListAsync(ct);
            if (expectGate)
                ReviewDisputes.GateFindingKeys(gates.ShouldHaveSingleItem()).ShouldBe(new[] { saved.Key });
            else
                gates.ShouldBeEmpty();
            return saved;
        }
    }

    private static Task<Func<CancellationToken, Task<ReviewThreadSyncResult>>> PrepareSyncAsync(
        IServiceProvider services, ReviewRun run, HttpClient client, CancellationToken ct) =>
        PrepareSyncAsync(services, run, client, services.GetRequiredService<IOptions<ReviewPolicySettings>>(), ct);

    private static async Task<Func<CancellationToken, Task<ReviewThreadSyncResult>>> PrepareSyncAsync(
        IServiceProvider services, ReviewRun run, HttpClient client, IOptions<ReviewPolicySettings> policy, CancellationToken ct)
    {
        var db = services.GetRequiredService<AppDbContext>();
        run.Subject.ProviderRepositoryKey = "https://ghe.example/api/v3/|501";
        db.ReviewRuns.Add(run);
        await db.SaveChangesAsync(ct);
        var service = CreateService(services, client, policy);
        return async token =>
        {
            var result = await service.SyncThreadsAsync(run, Stamp.AddHours(2), token);
            await db.SaveChangesAsync(token);
            return result.ShouldNotBeNull();
        };
    }

    private static ReviewService CreateService(IServiceProvider services, HttpClient client, IOptions<ReviewPolicySettings> policy)
    {
        var options = Options.Create(new ReviewCodeHostSettings());
        options.Value.Hosts["github"] = new ReviewCodeHost { BaseUrl = "https://ghe.example/api/v3/", PostingLogin = "robot[bot]" };
        var router = new CodeHostRouter([new GitHubCodeHost(client, options, new CodeHostResponseCache())], options);
        return ActivatorUtilities.CreateInstance<ReviewService>(services, new ReviewViewer("ops", null, []), router, policy);
    }

    private async Task AssertRepliesAsync(ReviewRun run, (string Kind, int Id, string Actor)[] expected, CancellationToken ct)
    {
        // The synthetic id is transient. Its marker in the reply text survives the save.
        var ids = run.Findings.SelectMany(f => f.Events).Select(e => e.ImportedCommentId).Order(StringComparer.Ordinal);
        ids.ShouldBe(expected.Select(r => $"pr-{r.Kind}:{r.Id}:F8"));
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var saved = await db.ReviewFindings.Where(f => f.RunId == run.Id).SelectMany(f => f.Events).AsNoTracking().ToListAsync(ct);
        saved.Count.ShouldBe(expected.Length);
        var findingId = run.Findings.Single(f => f.Key == "F8").Id;
        foreach (var reply in expected)
            saved.ShouldContain(e => e.FindingId == findingId && e.ActorLogin == reply.Actor
                && e.Text == $"{Body}\n\n(pr {reply.Kind} {reply.Id} F8)");
    }

    private sealed class ReplyHandler(ReviewRun run) : HttpMessageHandler
    {
        public string Pull => $"/api/v3/repositories/501/pulls/{run.Subject.PrNumber}";
        public string IssueComments => $"/api/v3/repositories/501/issues/{run.Subject.PrNumber}/comments";
        public List<string> Paths { get; } = [];
        public List<string> CommentQueries { get; } = [];
        public object[] Threads { get; set; } = [];
        public JsonElement[] Comments { get; set; } = [];
        public object[] Reviews { get; set; } = [];
        public Queue<HttpStatusCode> PullResponses { get; } = new();
        public bool FailReviews { get; set; }

        public JsonElement Comment(int id, string login, string association, DateTime? created = null, DateTime? updated = null, string body = Body)
        {
            var at = created ?? Stamp.AddMinutes(3);
            return JsonSerializer.SerializeToElement(new
            {
                id, user = new { login }, author_association = association, body, created_at = at, updated_at = updated ?? at,
                html_url = $"https://ghe.example/acme/widgets/pull/{run.Subject.PrNumber}#issuecomment-{id}",
            });
        }

        private JsonElement[] ListComments(string query)
        {
            CommentQueries.Add(query);
            var since = DateTimeOffset.Parse(HttpUtility.ParseQueryString(query)["since"]!, CultureInfo.InvariantCulture);
            return Comments.Where(c => c.GetProperty("updated_at").GetDateTimeOffset() > since).ToArray();
        }

        public object Review(int id, string login, string association, string body = Body, DateTime? submitted = null) => new
        {
            id, user = new { login }, author_association = association, body, submitted_at = submitted ?? Stamp.AddMinutes(3), state = "COMMENTED",
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            var status = path == Pull && PullResponses.TryDequeue(out var next) ? next
                : path == Pull + "/reviews" && FailReviews ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK;
            object body = path switch
            {
                "/api/graphql" => new { data = new { node = new { reviewThreads = new { nodes = Threads, pageInfo = new { hasNextPage = false } } } } },
                _ when path == Pull => new { number = run.Subject.PrNumber, node_id = "pr", user = new { login = "live" }, @base = new { }, head = new { } },
                _ when path == IssueComments => ListComments(request.RequestUri.Query),
                _ when path == Pull + "/reviews" => Reviews,
                _ => throw new InvalidOperationException(path),
            };
            return Task.FromResult(new HttpResponseMessage(status) { RequestMessage = request, Content = JsonContent.Create(body) });
        }
    }

    [Test]
    public async Task Empty_thread_list_still_records_the_named_comment()
    {
        var empty = await Sync(241210, Stamp, host =>
            host.Comment(241210, "c-empty", "author", "OWNER", Body, Stamp.AddMinutes(5)));
        empty.Count.ShouldBe(1, string.Join(" | ", empty.Select(e => $"{e.ActorLogin} {e.Action} {e.ImportedCommentId} {e.CreatedAt:O}: {e.Text}")));
        empty[0].ActorLogin.ShouldBe("author");
        empty[0].Text.ShouldContain("F8: the consumer side is covered");
        empty[0].Text.ShouldContain("(pr comment ");

        var thrown = await Sync(241211, Stamp.AddHours(1), host =>
        {
            host.ListReviewThreadsFailure = new CodeHostException(CodeHostFailureKind.Unavailable, "threads down");
            host.Comment(241211, "c-threads-down", "author", "OWNER", Body, Stamp.AddHours(1).AddMinutes(5));
        });
        thrown.Count.ShouldBe(1);
        thrown[0].Text.ShouldContain("(pr comment ");

        var login = await Sync(241212, Stamp.AddHours(2), host =>
        {
            host.PostingLoginFailure = new CodeHostException(CodeHostFailureKind.Unavailable, "login down");
            host.Comment(241212, "c-login-down", "author", "OWNER", Body, Stamp.AddHours(2).AddMinutes(5));
        });
        login.Count.ShouldBe(0);

        var prDown = await Sync(241213, Stamp.AddHours(3), host =>
        {
            host.PullRequestFailure = new CodeHostException(CodeHostFailureKind.Unavailable, "pr down");
            var at = Stamp.AddHours(3).AddMinutes(5);
            host.Comment(241213, "c-owner", "owner", "OWNER", Body, at);
            host.Comment(241213, "c-none", "stranger", "NONE", Body, at);
            host.Comment(241213, "c-contrib", "contributor", "CONTRIBUTOR", Body, at);
        });
        prDown.Count.ShouldBe(1);
        prDown[0].ActorLogin.ShouldBe("owner");
    }

    [Test]
    public async Task Review_list_failure_keeps_the_thread_reply()
    {
        var reviewDown = await Sync(241214, Stamp.AddHours(4), host => ArmThread(host, 241214, Stamp.AddHours(4), reviewsFail: true));
        AssertThreadOnly(reviewDown);

        var commentDown = await Sync(241215, Stamp.AddHours(5), host => ArmThread(host, 241215, Stamp.AddHours(5), commentsFail: true));
        AssertThreadOnly(commentDown);
    }

    private static void ArmThread(ScriptedCodeHost host, int number, DateTime created, bool reviewsFail = false, bool commentsFail = false)
    {
        host.Threads[number] =
        [
            new CodeHostReviewThread("t-" + number, false, false, "src/App.csproj", 12,
            [
                new CodeHostThreadComment("c-bot-" + number, "antiphon[bot]", "**F8** package bump", created, null),
                new CodeHostThreadComment("c-human-" + number, "author", "Fixed in abc1234", created.AddMinutes(1), null),
            ]),
        ];
        host.Comment(number, "c-named-" + number, "author", "OWNER", Body, created.AddMinutes(5));
        host.SubmittedReview(number, "r-named-" + number, "author", "OWNER", Body, "COMMENTED", created.AddMinutes(5));
        if (reviewsFail)
            host.ListSubmittedReviewsFailure = new CodeHostException(CodeHostFailureKind.Unavailable, "reviews down");
        if (commentsFail)
            host.ListConversationCommentsFailure = new CodeHostException(CodeHostFailureKind.Unavailable, "comments down");
    }

    private static void AssertThreadOnly(IReadOnlyList<ReviewFindingEvent> events)
    {
        var evt = events.ShouldHaveSingleItem();
        evt.Text.ShouldContain("Fixed in abc1234");
        evt.Text.ShouldNotContain("(pr review ");
        evt.Text.ShouldNotContain("(pr comment ");
    }

    private async Task<IReadOnlyList<ReviewFindingEvent>> Sync(int number, DateTime created, Action<ScriptedCodeHost> arrange)
    {
        var host = factory.Host;
        host.ListReviewThreadsFailure = null;
        host.PostingLoginFailure = null;
        host.PullRequestFailure = null;
        host.ListConversationCommentsFailure = null;
        host.ListSubmittedReviewsFailure = null;
        host.Open(number, "widgets", "author", new string('a', 40), new string('b', 40), [], "");
        arrange(host);

        var run = NewRun(number, created);
        var finding = NewFinding(run, created);
        finding.ExternalCommentId = host.Threads.ContainsKey(number) ? "c-bot-" + number : null;
        run.Findings.Add(finding);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.ReviewRuns.Add(run);
        await db.SaveChangesAsync();
        var service = ActivatorUtilities.CreateInstance<ReviewService>(scope.ServiceProvider, new ReviewViewer("ops", null, []));
        try
        {
            await service.SyncThreadsAsync(run, created.AddHours(2), CancellationToken.None);
            if (db.ChangeTracker.HasChanges())
                await db.SaveChangesAsync();
        }
        catch (CodeHostException)
        {
            // A listing exception that leaves SyncThreadsAsync is not saved, so a thread reply added before it is gone.
        }

        await using var read = factory.Services.CreateAsyncScope();
        var readDb = read.ServiceProvider.GetRequiredService<AppDbContext>();
        return await readDb.ReviewFindingEvents.AsNoTracking().Where(e => e.FindingId == finding.Id).ToListAsync();
    }

    private static ReviewRun NewRun(int number, DateTime created) => new()
    {
        Id = Guid.NewGuid(),
        Status = ReviewRunStatus.AwaitingFixes,
        Stage = ReviewStage.Review,
        DryRun = false,
        Round = 1,
        StartedAt = created,
        UpdatedAt = created,
        Subject = new ReviewSubject
        {
            Id = Guid.NewGuid(),
            Host = ReviewHost.GitHub,
            Repo = "acme/widgets",
            PrNumber = number,
            Title = "widgets",
            AuthorLogin = "author",
            CreatedAt = created,
            BaseSha = new string('a', 40),
            HeadSha = new string('b', 40),
        },
    };

    private static ReviewFinding NewFinding(ReviewRun run, DateTime created, string key = "F8") => new()
    {
        Id = Guid.NewGuid(),
        RunId = run.Id,
        Key = key,
        Severity = ReviewSeverity.Major,
        FilePath = "src/App.csproj",
        LineStart = 12,
        Anchor = "PackageReference",
        Title = "unrelated package bump on a reference that is still declared twice",
        Body = "The duplicate entries are still declared.",
        Status = ReviewFindingStatus.Open,
        CreatedAt = created,
        UpdatedAt = created,
    };

    public sealed class Factory : AntiphonWebAppFactory
    {
        internal ScriptedCodeHost Host { get; } = new();

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(Host);
            // Only the TICKET-12 reply needs the model. Both disputes use the by-design fast path.
            services.RemoveAll<IDecisionModel>();
            services.AddSingleton<IDecisionModel>(new ScriptedDecisions().Pick(ReviewReplyIntents.IntentName(0), "deferred", DecisionQuestionKind.Choice));
            services.PostConfigure<ReviewExecutorSettings>(options => options.Enabled = false);
            services.PostConfigure<ReviewPollingSettings>(options => options.Enabled = false);
            services.PostConfigure<ReviewSettings>(options =>
            {
                options.AllowViewerHeader = true;
                options.DefaultViewerLogin = "ops";
            });
        }
    }
}

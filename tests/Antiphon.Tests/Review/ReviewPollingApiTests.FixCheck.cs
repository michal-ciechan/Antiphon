using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    [Test]
    public async Task C2571_same_head_checks_open_and_claimed_together_without_a_round_and_resolves_confirmed_threads()
    {
        const int number = 25711;
        var (client, poller, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        await AcceptWithReplyAsync(number, poller, client, id);
        await AddFindingAsync(id, "F2", ReviewFindingStatus.Open);
        await AddFindingAsync(id, "F3", ReviewFindingStatus.Deferred);
        factory.Host.Comment(number, "257113", "dana", "NONE", "F3: Fixed in deadbeef.");
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", "fixed", DecisionQuestionKind.Choice).Pick("fix_f2", "not-fixed", DecisionQuestionKind.Choice)
            .Pick("fix_f3", "fixed", DecisionQuestionKind.Choice).Pick("fix_cite_f3", "src/Lease.cs:2", DecisionQuestionKind.Choice)
            .Pick("fix_cite_f1", "src/Lease.cs:2", DecisionQuestionKind.Choice).Pick("fix_cite_f2", "src/Lease.cs:2", DecisionQuestionKind.Choice);
        factory.Reviewer.Reset();
        var capabilities = factory.Host.Capabilities;
        factory.Host.Capabilities = capabilities with { CanReadFiles = true };
        factory.Host.FileContents[(HeadSha, "src/Lease.cs")] = "await FlushPendingWrites();\n" + LeaseAnchor;
        try
        {
            using var response = await client.PostAsJsonAsync($"/api/review-runs/{id}/fix-check", new { steerPrompt = "focus on the flush" });
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            var report = (await response.Content.ReadFromJsonAsync<FixVerifyReport>()).ShouldNotBeNull();
            report.Head.ShouldBe(HeadSha);
            report.Verdicts.Select(v => (v.Key, v.Verdict)).ShouldBe([("F1", "fixed"), ("F2", "not-fixed"), ("F3", "fixed")], ignoreOrder: true);
            var ask = factory.Decisions.Requests.ShouldHaveSingleItem();
            ask.State.ShouldContain("focus on the flush");
            ask.State.ShouldContain("await FlushPendingWrites();");
            ask.State.ShouldContain("Fixed in abc1234");
            ask.State.ShouldContain("Fixed in deadbeef");
            ask.Questions.Select(q => q.Name).ShouldContain("fix_f1");
            ask.Questions.Select(q => q.Name).ShouldContain("fix_f2");
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            run.GetProperty("iterations").GetArrayLength().ShouldBe(1);
            run.GetProperty("status").GetString().ShouldBe("AwaitingFixes");
            Node(run, 0, "fix-check").GetProperty("model").GetString().ShouldBe(ScriptedDecisions.Model);
            factory.Reviewer.Requests.ShouldBeEmpty();
            pr.Read(p => p.Reviews.Count).ShouldBe(1);
            pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem()).ShouldContain("F2 still present");
            (await FindingAsync(client, id, "F2")).GetProperty("status").GetString().ShouldBe("Open");
            (await FindingAsync(client, id, "F3")).GetProperty("status").GetString().ShouldBe("Fixed");
            await CheckThreadAsync(client, id, pr, "Fixed", resolved: true);
        }
        finally
        {
            factory.Host.Capabilities = capabilities;
            factory.Host.FileContents.TryRemove((HeadSha, "src/Lease.cs"), out _);
        }
    }

    [Test]
    public async Task C2571_check_fixes_command_is_trusted_claimed_once_and_never_queues_a_round()
    {
        const int number = 25712;
        var (client, poller, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", "not-fixed", DecisionQuestionKind.Choice);
        factory.Reviewer.Reset();
        factory.Host.Comment(number, "257120", "mallory", "NONE", "/antiphon check-fixes");
        factory.Host.Comment(number, "257121", "lee", "COLLABORATOR", "/antiphon check-fixes mind the lock");
        (await PassAsync(poller)).CommandsHandled.ShouldBe(1);
        (await PassAsync(poller)).CommandsHandled.ShouldBe(0);
        factory.Decisions.Requests.ShouldHaveSingleItem().State.ShouldContain("mind the lock");
        factory.Reviewer.Requests.ShouldBeEmpty();
        var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
        run.GetProperty("iterations").GetArrayLength().ShouldBe(1);
        Node(run, 0, "fix-check").GetProperty("summary").GetString()!.ShouldContain("lee");
        var summary = pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem());
        summary.ShouldContain("F1 still present");
        summary.ShouldContain(ReviewCommand.AnswerTag("257121"));
        pr.Read(p => p.Reactions.ToList()).ShouldBe([("257121", "eyes")]);
        await CheckThreadAsync(client, id, pr, "Open", resolved: false);
    }

    [Test]
    public async Task C2571_only_author_fix_replies_with_commit_evidence_wake_settled_findings_on_push()
    {
        const int number = 25713;
        var (client, poller, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        await AcceptWithReplyAsync(number, poller, client, id);
        await AddFindingAsync(id, "F2", ReviewFindingStatus.Deferred, "F2: Addressed in abcdef1. See the new test.");
        await AddFindingAsync(id, "F3", ReviewFindingStatus.Accepted, "Agreed.");
        await AddFindingAsync(id, "F4", ReviewFindingStatus.Deferred, "Not fixed in abc1234.");
        await AddFindingAsync(id, "F5", ReviewFindingStatus.Accepted, "Fixed.\n\n(code host comment 1234567)");
        await AddFindingAsync(id, "F6", ReviewFindingStatus.Accepted, "> Fixed in abc1234\n\nAgreed.");
        await AddFindingAsync(id, "F7", ReviewFindingStatus.Deferred, "Fixed in abc1234.", "other[bot]");
        await AddFindingAsync(id, "F8", ReviewFindingStatus.Accepted, "Fixed in abc1234.", "mallory");
        await AddFindingAsync(id, "F9", ReviewFindingStatus.Accepted, "Fixed in abc1234.", external: true);
        await AddFindingAsync(id, "F10", ReviewFindingStatus.Deferred, "Fixed.\n\n(pr comment 1234567 F10)");
        factory.Decisions.Pick("fix_f1", "fixed", DecisionQuestionKind.Choice).Pick("fix_f2", "fixed", DecisionQuestionKind.Choice);
        pr.Push(FixedHeadSha, FixFiles, FixDiff);
        await PassAsync(poller);
        var run = await WaitForAsync(client, id, "AtGate", iterations: 2);
        Node(run, 2, "fix-verify").GetProperty("summary").GetString()!.ShouldContain("2 fixed");
        var asks = factory.Decisions.Requests.SelectMany(r => r.Questions).Select(q => q.Name)
            .Where(q => q.StartsWith("fix_f", StringComparison.Ordinal)).ToList();
        asks.ShouldBe(["fix_f1", "fix_f2"], ignoreOrder: true);
        await CheckThreadAsync(client, id, pr, "Fixed", resolved: true);
        (await FindingAsync(client, id, "F2")).GetProperty("status").GetString().ShouldBe("Fixed");
        (await FindingAsync(client, id, "F3")).GetProperty("status").GetString().ShouldBe("Accepted");
        (await FindingAsync(client, id, "F4")).GetProperty("status").GetString().ShouldBe("Deferred");
    }

    [Test]
    public async Task C2571_unseen_fix_on_an_accepted_finding_replies_once_at_the_live_head_and_keeps_the_disposition()
    {
        const int number = 25714;
        var (client, poller, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        await AcceptWithReplyAsync(number, poller, client, id);
        pr.Push(FixedHeadSha, FixFiles, FixDiff);
        factory.Decisions.Pick("fix_f1", "not-fixed", DecisionQuestionKind.Choice);
        for (var i = 0; i < 2; i++)
        {
            using var response = await client.PostAsync($"/api/review-runs/{id}/fix-check", null);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            var report = (await response.Content.ReadFromJsonAsync<FixVerifyReport>()).ShouldNotBeNull();
            report.Head.ShouldBe(FixedHeadSha);
            report.Verdicts.ShouldHaveSingleItem().Verdict.ShouldBe("not-fixed");
        }
        await CheckThreadAsync(client, id, pr, "Accepted", resolved: false);
        pr.Read(p => p.Replies.Single().Body).ShouldContain(FixedHeadSha[..7]);
        pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem()).ShouldContain("F1 still present");
        var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
        Iteration(run, 1).GetProperty("headSha").GetString().ShouldBe(HeadSha);
        run.GetProperty("iterations").GetArrayLength().ShouldBe(1);
    }

    [Test]
    public async Task C2571_a_closed_run_refuses_manual_checks_without_calls_or_posts()
    {
        var (client, _, id, pr) = await DisputableRunAsync(25715);
        using var http = client;
        using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "done" });
        closed.EnsureSuccessStatusCode();
        factory.Decisions.Reset();
        var posts = pr.Read(p => p.ConversationReplies.Count);
        using var response = await client.PostAsync($"/api/review-runs/{id}/fix-check", null);
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        factory.Decisions.Requests.ShouldBeEmpty();
        pr.Read(p => p.ConversationReplies.Count).ShouldBe(posts);
    }

    private async Task AcceptWithReplyAsync(int number, ReviewPoller poller, HttpClient client, string id)
    {
        factory.Host.Threads[number] =
        [
            new CodeHostReviewThread("t1", IsResolved: true, IsOutdated: false, "src/Lease.cs", 13,
            [
                new CodeHostThreadComment("c1", "antiphon-bot", "**F1** The lock is released", DateTime.UtcNow.AddMinutes(-3), null),
                new CodeHostThreadComment($"{number}01", "dana", "Fixed in abc1234.", DateTime.UtcNow, null),
            ]),
        ];
        await PassAsync(poller);
        (await FindingAsync(client, id, "F1")).GetProperty("status").GetString().ShouldBe("Accepted");
    }

    private async Task AddFindingAsync(string id, string key, ReviewFindingStatus status, string? text = null, string actor = "dana", bool external = false)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        var finding = new ReviewFinding
        {
            Id = Guid.NewGuid(), RunId = Guid.Parse(id), Key = key, Status = status, FilePath = "src/Lease.cs", Anchor = LeaseAnchor,
            LineStart = 13, Title = "Release " + key, Body = "Flush before releasing.", Severity = ReviewSeverity.Minor,
            Flags = external ? [ReviewThreadSync.ExternalFlag] : [], CreatedAt = now, UpdatedAt = now,
        };
        if (text is not null)
            finding.Events.Add(new ReviewFindingEvent
            {
                Id = Guid.NewGuid(), FindingId = finding.Id, Text = text, ActorLogin = actor, Action = ReviewFindingAction.Reply,
                SyncState = ReviewSyncState.NotApplicable, CreatedAt = now,
            });
        db.ReviewFindings.Add(finding);
        await db.SaveChangesAsync();
    }

    private static async Task CheckThreadAsync(HttpClient client, string id, ScriptedPr pr, string status, bool resolved, string? expected = null)
    {
        var deadline = DateTime.UtcNow + StepTimeout;
        while (true)
        {
            var f1 = await FindingAsync(client, id, "F1");
            var outgoing = f1.GetProperty("events").EnumerateArray()
                .Where(e => e.GetProperty("actorLogin").GetString() == ReviewWalk.BotLogin
                    && e.GetProperty("syncState").GetString() != "NotApplicable").ToList();
            if (outgoing.Count > 0 && outgoing.All(e => e.GetProperty("syncState").GetString() != "Pending"))
            {
                outgoing.ShouldHaveSingleItem().GetProperty("syncState").GetString().ShouldBe("Synced");
                f1.GetProperty("syncState").GetString().ShouldBe("Synced");
                f1.GetProperty("status").GetString().ShouldBe(status);
                break;
            }
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"Finding F1 of {id} has no completed outgoing sync");
            await Task.Delay(100);
        }
        pr.Read(p => p.Replies.ShouldHaveSingleItem().Body).ToLowerInvariant().ShouldContain(expected ?? (resolved ? "fixed" : "still present"));
        pr.Read(p => p.Resolved.ToList()).ShouldBe(resolved ? ["t1"] : Array.Empty<string>());
    }
}

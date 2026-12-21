using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    [Test]
    public async Task C2571_profile_covers_both_calls_and_records_fingerprints_and_spend()
    {
        var (client, _, id, pr) = await DisputableRunAsync(25716);
        using var http = client;
        const string profile = "fix-check-test", url = "https://review.example.invalid";
        var profiles = factory.Services.GetRequiredService<IOptionsMonitor<ReviewCredentialSettings>>().CurrentValue.Profiles;
        var chains = factory.Services.GetRequiredService<IOptions<ReviewDecisionSettings>>().Value.Chains;
        var oldStrong = chains.GetValueOrDefault("decisions-strong");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.ReviewRuns.Where(r => r.Id == Guid.Parse(id)).ExecuteUpdateAsync(u => u.SetProperty(r => r.CredentialProfile, profile));
        factory.Decisions.Reset();
        var calls = new List<(string? Profile, string? Url)>();
        try
        {
            profiles.Add(profile, new() { BaseUrl = url, SpendCapUsd = 1m });
            chains["decisions-strong"] = [chains["decisions-default"][0]];
            factory.Decisions.BeforeDecision = options =>
            {
                var current = ReviewCredentialScope.Current;
                calls.Add((current?.Profile, current?.BaseUrlFor(options.ProviderId)));
                current?.Record($"fixture-{calls.Count}");
                factory.Decisions.Pick("fix_f1", "not-fixed", DecisionQuestionKind.Choice, calls.Count == 1 ? 0.55 : 0.9);
            };
            var report = await RequestFixCheckAsync(client, id);
            calls.ShouldBe([(profile, url), (profile, url)]);
            report.Verdicts.ShouldHaveSingleItem().Escalated.ShouldBeTrue();
            var node = await db.ReviewNodeExecutions.SingleAsync(n => n.RunId == Guid.Parse(id) && n.NodeId == "fix-check");
            node.CredentialProfile.ShouldBe(profile);
            node.CredentialFingerprint.ShouldBe($"{ReviewKeyFingerprint.Of("fixture-1")}, {ReviewKeyFingerprint.Of("fixture-2")}");
            node.CostUsd.ShouldBe(factory.Decisions.Requests.Sum(r => r.Questions.Count) * 0.0001m);
            node.CostUsd.ShouldBeGreaterThan(0m);
            (await ReviewCredentialSpendQuery.SpentAsync(db, profile, null, DateTime.UtcNow, default)).ShouldBe(node.CostUsd);
            await CheckThreadAsync(client, id, pr, "Open", false);
            pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem()).ShouldContain("F1 still present");
        }
        finally
        {
            factory.Decisions.BeforeDecision = null;
            profiles.Remove(profile);
            if (oldStrong is null)
                chains.Remove("decisions-strong");
            else
                chains["decisions-strong"] = oldStrong;
        }
    }

    [Test]
    public async Task C2571_refused_profile_stops_the_api_and_command_before_the_provider()
    {
        const int number = 25717;
        var (client, poller, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.ReviewRuns.Where(r => r.Id == Guid.Parse(id)).ExecuteUpdateAsync(u => u.SetProperty(r => r.CredentialProfile, "removed-profile"));
        factory.Decisions.Reset();
        using var response = await client.PostAsync($"/api/review-runs/{id}/fix-check", null);
        factory.Host.Comment(number, "257171", "lee", "COLLABORATOR", "/antiphon check-fixes");
        (await PassAsync(poller)).CommandsHandled.ShouldBe(1);
        factory.Decisions.Requests.ShouldBeEmpty();
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).ShouldContain("removed-profile");
        pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem()).ShouldStartWith("Fix check refused:");
        pr.Read(p => p.Replies.Count).ShouldBe(0);
        pr.Read(p => p.Resolved.Count).ShouldBe(0);
        (await db.ReviewNodeExecutions.AnyAsync(n => n.RunId == Guid.Parse(id) && n.NodeId == "fix-check")).ShouldBeFalse();
    }

    [Test]
    public async Task C2571_deleted_then_restored_defect_is_checked_at_the_live_head()
    {
        const int number = 25718;
        var (client, poller, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        await AcceptWithReplyAsync(number, poller, client, id);
        var removed = new string('d', 40);
        pr.Commits.AddRange([new(removed, [HeadSha], "delete"), new(FixedHeadSha, [removed], "restore")]);
        pr.Ranges[(HeadSha, removed)] = ([], $"diff --git a/src/Lease.cs b/src/Lease.cs\n--- a/src/Lease.cs\n+++ /dev/null\n@@ -1 +0,0 @@\n-{LeaseAnchor}\n");
        pr.Ranges[(removed, FixedHeadSha)] = ([], Diff);
        pr.Push(FixedHeadSha, Files, Diff);
        var capabilities = factory.Host.Capabilities;
        factory.Host.Capabilities = capabilities with { CanReadFiles = true };
        factory.Host.FileContents[(FixedHeadSha, "src/Lease.cs")] = LeaseAnchor;
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", "not-fixed", DecisionQuestionKind.Choice)
            .Pick("fix_cite_f1", "src/Lease.cs:1", DecisionQuestionKind.Choice);
        try
        {
            var report = await RequestFixCheckAsync(client, id);
            report.Method.ShouldBe("interdiff");
            var verdict = report.Verdicts.ShouldHaveSingleItem();
            verdict.Evidence!.Anchor.Line.ShouldBe(1);
            verdict.Verdict.ShouldBe("not-fixed");
            verdict.Citation.ShouldBe("src/Lease.cs:1");
            factory.Decisions.Requests.ShouldHaveSingleItem().State.ShouldContain(LeaseAnchor);
            await CheckThreadAsync(client, id, pr, "Accepted", false);
            pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem()).ShouldContain("F1 still present");
        }
        finally
        {
            factory.Host.Capabilities = capabilities;
            factory.Host.FileContents.TryRemove((FixedHeadSha, "src/Lease.cs"), out _);
        }
    }

    [Test]
    [Arguments(25719, false)]
    [Arguments(25720, true)]
    public async Task C2571_only_completed_claims_tied_to_a_commit_qualify(int number, bool fresh)
    {
        var (client, _, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        string[] excluded =
        [
            "Not resolved in abc1234", "Will be fixed after abc1234", "Fixed the defaced page",
            "Is it fixed in abc1234?", "Not yet addressed in abc1234", "This wasn't resolved in abc1234",
            "Will be fixed in abc1234", "I plan to get this fixed in abc1234", "Fixed in abc123",
            "Fixed in " + new string('a', 41), "Fixed it. See the earlier abc1234", "Fixed in xabc1234y",
            "Not\nfixed in abc1234", "Not yet\r\n  addressed in abc1234", "This wasn't\nresolved in abc1234",
            "It will be\nfixed in abc1234", "I plan to get this\ndone in abc1234",
        ];
        string[] included = ["Fixed in abc1234", "Resolved in deadbee.", "Addressed in `" + new string('F', 40) + "`.", "Fixed\nin abc1234"];
        var expected = new List<string> { "F1" };
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", "not-fixed", DecisionQuestionKind.Choice);
        var index = 1;
        foreach (var body in excluded.Concat(included))
        {
            var key = $"F{++index}";
            await AddFindingAsync(id, key, ReviewFindingStatus.Deferred, fresh ? null : body);
            if (fresh)
                factory.Host.Comment(number, $"{number}{index}", "dana", "NONE", $"{key}: {body}");
            if (included.Contains(body))
            {
                expected.Add(key);
                factory.Decisions.Pick($"fix_{key.ToLowerInvariant()}", "not-fixed", DecisionQuestionKind.Choice);
            }
        }
        var report = await RequestFixCheckAsync(client, id);
        report.Verdicts.Select(v => v.Key).ShouldBe(expected, ignoreOrder: true);
        factory.Decisions.Requests.SelectMany(r => r.Questions).Where(q => q.Name.StartsWith("fix_f", StringComparison.Ordinal))
            .Select(q => q.Name).ShouldBe(expected.Select(k => $"fix_{k.ToLowerInvariant()}"), ignoreOrder: true);
        await CheckThreadAsync(client, id, pr, "Open", false);
        pr.Read(p => p.ConversationReplies.Count).ShouldBe(1);
    }

    [Test]
    public async Task C2571_after_commit_a_fresh_scope_recovers_the_summary_without_rechecking()
    {
        var (client, _, id, pr) = await DisputableRunAsync(25721);
        using var http = client;
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", "not-fixed", DecisionQuestionKind.Choice);
        // Exit after the unit of work commits, before the HTTP caller can publish anything.
        using (var scope = factory.Services.CreateScope())
        {
            var service = ActivatorUtilities.CreateInstance<ReviewService>(scope.ServiceProvider, new ReviewViewer("ops", null, []));
            var check = await service.CheckFixesCoreAsync(Guid.Parse(id), null, default);
            check.Report.Verdicts.ShouldHaveSingleItem().Verdict.ShouldBe("not-fixed");
        }
        await CheckThreadAsync(client, id, pr, "Open", false);
        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<ReviewFindingSync>().SyncAsync(default);
        pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem()).ShouldContain("F1 still present");
        factory.Decisions.Requests.ShouldHaveSingleItem();
    }

    [Test]
    [Arguments(25731, ReviewWalk.BotLogin, ReviewWalk.BotLogin, false, true)]
    [Arguments(25732, "", ReviewWalk.BotLogin, false, false)]
    [Arguments(25733, ReviewWalk.BotLogin, "new-writer[bot]", false, false)]
    [Arguments(25734, ReviewWalk.BotLogin, ReviewWalk.BotLogin, true, true)]
    [Arguments(25773, "antiphon", ReviewWalk.BotLogin, false, false)]
    public async Task C2571_an_accepted_summary_is_never_reposted_after_interruption(
        int number, string author, string login, bool delayedHttp, bool acknowledge)
    {
        var (client, _, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        var runId = Guid.Parse(id);
        var prefix = $"{IReviewPollingStore.FixSummaryPrefix}{runId:N}:";
        using var observer = factory.Services.CreateScope();
        var claims = observer.ServiceProvider.GetRequiredService<AppDbContext>().Set<ReviewPollingCommandClaim>().AsNoTracking()
            .Where(c => c.RepositoryKey == DefaultIdentity.Key && c.PrNumber == number && c.CommentId.StartsWith(prefix));
        var log = new RecordingLogger<ReviewPublications>();
        var executor = factory.Services.GetRequiredService<IOptions<ReviewExecutorSettings>>().Value;
        var enabled = executor.Enabled;
        var originalLogin = factory.Host.PostingLogin;
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", "not-fixed", DecisionQuestionKind.Choice);
        executor.Enabled = false;
        factory.Host.PostingLogin = _ => ReviewWalk.BotLogin;
        factory.Host.AfterConversationReply = (target, commentId, body) =>
        {
            target.PrNumber.ShouldBe(number);
            // GitHub's REST adapter returns an empty login when the comment has no user.
            factory.Host.Comment(number, commentId, author, "NONE", body);
            throw new IOException("Interrupted after summary acceptance");
        };
        try
        {
            using var request = factory.Services.CreateScope();
            var viewer = new ReviewViewer("ops", null, []);
            if (delayedHttp)
            {
                // The run-changed event follows the verdict commit and precedes the HTTP sender.
                var events = new OnRunChanged(() => InterruptAsync(RecoverAsync));
                var service = ActivatorUtilities.CreateInstance<ReviewService>(request.ServiceProvider, viewer, events);
                await service.CheckFixesAsync(runId, null, default);
            }
            else
            {
                var service = ActivatorUtilities.CreateInstance<ReviewService>(request.ServiceProvider, viewer);
                await InterruptAsync(() => service.CheckFixesAsync(runId, null, default));
                await RecoverAsync();
            }

            var receipt = await claims.SingleAsync();
            pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem()).ShouldContain(ReviewCommand.AnswerTag(receipt.CommentId));
            receipt.AckAttempts.ShouldBe(2, "one interrupted send and one reconciliation under the claim lock");
            receipt.AcknowledgedAt.HasValue.ShouldBe(acknowledge);
            if (!acknowledge)
                log.Entries.ShouldContain(e => e.Level == LogLevel.Warning && e.Message.Contains("ambiguous ownership"));
            pr.Read(p => p.Resolved.Count).ShouldBe(0);
            factory.Decisions.Requests.ShouldHaveSingleItem();
        }
        finally
        {
            factory.Host.AfterConversationReply = null;
            factory.Host.PostingLogin = originalLogin;
            try
            {
                // Keep this case's pending claim out of later passes against a different scripted PR.
                await claims.Where(c => c.AcknowledgedAt == null).ExecuteDeleteAsync();
            }
            finally
            {
                executor.Enabled = enabled;
            }
        }

        async Task InterruptAsync(Func<Task> send)
        {
            await Should.ThrowAsync<IOException>(send);
            factory.Host.AfterConversationReply = null;
            var pending = await claims.SingleAsync();
            pending.AcknowledgedAt.ShouldBeNull();
            pending.AckAttempts.ShouldBe(1, "a lost response consumes the send attempt without granting a receipt");
            pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem()).ShouldContain("F1 still present");
            factory.Host.PostingLogin = _ => login;
        }

        async Task RecoverAsync()
        {
            using var worker = factory.Services.CreateScope();
            var sp = worker.ServiceProvider;
            var publications = new ReviewPublications(sp.GetRequiredService<IReviewPollingStore>(),
                sp.GetRequiredService<IReviewFindingSyncStore>(), sp.GetRequiredService<IUnitOfWork>(),
                sp.GetRequiredService<CodeHostRouter>(), sp.GetRequiredService<TimeProvider>(), log);
            await publications.RecoverAsync(default);
        }
    }

    private sealed class OnRunChanged(Func<Task> publish) : IEventBus
    {
        public Task PublishToAllAsync(string eventName, object payload, CancellationToken ct = default) =>
            eventName == ReviewService.RunChangedEvent ? publish() : Task.CompletedTask;

        public Task PublishToGroupAsync(string group, string eventName, object payload, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    [Test]
    [Arguments(25726, "not-fixed", "still present")]
    [Arguments(25727, "partly", "partly fixed")]
    [Arguments(25728, "fixed", "fixed")]
    public Task C2571_a_fresh_scope_recovers_a_reply_accepted_before_interruption(int number, string verdict, string expected) =>
        RecoverInterruptedReplyAsync(number, verdict, "antiphon", ReviewWalk.BotLogin, expected);

    [Test]
    [Arguments(25729, "ghost", ReviewWalk.BotLogin)]
    [Arguments(25730, "antiphon", "new-writer[bot]")]
    public Task C2571_an_ambiguous_reply_marker_prevents_reposting_and_acknowledgement(int number, string author, string login) =>
        RecoverInterruptedReplyAsync(number, "fixed", author, login, expectedReply: null);

    private async Task RecoverInterruptedReplyAsync(int number, string verdict, string author, string recoveryLogin, string? expectedReply)
    {
        var (client, _, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", verdict, DecisionQuestionKind.Choice);
        var executor = factory.Services.GetRequiredService<IOptions<ReviewExecutorSettings>>().Value;
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var originalLogin = factory.Host.PostingLogin;
        factory.Host.PostingLogin = _ => ReviewWalk.BotLogin;
        pr.AfterReplyAccepted = (parent, body) =>
        {
            // The host has retained the write, but the worker never receives its response.
            factory.Host.Threads[number] =
            [
                new("t1", false, false, "src/Lease.cs", 13,
                [
                    new(parent, "antiphon", "**F1** The lock is released", DateTime.UtcNow.AddMinutes(-3), null),
                    // GitHubCodeHost maps a missing GraphQL author to "ghost".
                    new("reply1", author, body, DateTime.UtcNow, null),
                ]),
            ];
            executor.Enabled = false;
            accepted.SetResult();
            throw new IOException("Interrupted after host acceptance");
        };
        try
        {
            (await RequestFixCheckAsync(client, id)).Verdicts.ShouldHaveSingleItem().Verdict.ShouldBe(verdict);
            await accepted.Task.WaitAsync(StepTimeout);
            pr.Read(p => p.Replies.ShouldHaveSingleItem().CommentId).ShouldBe("c1");
            pr.AfterReplyAccepted = null;
            factory.Host.PostingLogin = _ => recoveryLogin;
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var pending = await db.ReviewFindings.AsNoTracking().Where(f => f.RunId == Guid.Parse(id))
                .SelectMany(f => f.Events).SingleAsync(e => e.SyncState == ReviewSyncState.Pending);
            var key = $"thread-reply:{pending.Id:N}";
            var receipts = db.Set<ReviewPollingCommandClaim>().AsNoTracking()
                .Where(c => c.RepositoryKey == DefaultIdentity.Key && c.CommentId == key);
            (await receipts.SingleAsync()).AcknowledgedAt.ShouldBeNull();
            (await scope.ServiceProvider.GetRequiredService<ReviewFindingSync>().SyncAsync(default)).ShouldBe(1);
            var receipt = await receipts.SingleAsync();
            receipt.AckAttempts.ShouldBe(2);
            pr.Read(p => p.Replies.ShouldHaveSingleItem().Body).ShouldContain($"<!-- antiphon-{key} -->");
            if (expectedReply is null)
            {
                receipt.AcknowledgedAt.ShouldBeNull();
                pr.Read(p => p.Resolved.Count).ShouldBe(0);
                var finding = await db.ReviewFindings.AsNoTracking().Include(f => f.Events).SingleAsync(f => f.Id == pending.FindingId);
                finding.Events.Single(e => e.Id == pending.Id).SyncState.ShouldBe(ReviewSyncState.Failed);
                finding.SyncState.ShouldBe(ReviewSyncState.Failed);
            }
            else
            {
                var resolved = verdict == "fixed";
                await CheckThreadAsync(client, id, pr, resolved ? "Fixed" : "Open", resolved, expectedReply);
                receipt.AcknowledgedAt.ShouldNotBeNull();
            }
            factory.Decisions.Requests.ShouldHaveSingleItem();
        }
        finally
        {
            pr.AfterReplyAccepted = null;
            factory.Host.PostingLogin = originalLogin;
            executor.Enabled = true;
        }
    }

    [Test]
    public async Task C2571_a_failed_resolution_retries_only_the_resolution()
    {
        var (client, _, id, pr) = await DisputableRunAsync(25722);
        using var http = client;
        factory.Decisions.Pick("fix_f1", "fixed", DecisionQuestionKind.Choice);
        var attempts = 0;
        pr.ResolveFailure = () => Interlocked.Increment(ref attempts) == 1
            ? new CodeHostException(CodeHostFailureKind.Unavailable, "temporary resolution failure") : null;
        (await RequestFixCheckAsync(client, id)).Verdicts.ShouldHaveSingleItem().Verdict.ShouldBe("fixed");
        await CheckThreadAsync(client, id, pr, "Fixed", true);
        attempts.ShouldBe(2);
        pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem()).ShouldContain("F1 fixed");
    }

    /// <summary>
    /// GitHub #363: a refused resolve after the "Fixed." reply posted leaves the finding Failed with the reason in the findings API
    /// (operation resolve, kind, message); Retry now (<c>POST /api/review-findings/{id}/sync/retry</c>) resolves the thread without a
    /// second reply.
    /// </summary>
    [Test]
    public async Task C363_a_refused_resolve_shows_its_reason_and_retry_now_resolves_without_a_second_reply()
    {
        var (client, _, id, pr) = await DisputableRunAsync(36301);
        using var http = client;
        factory.Decisions.Pick("fix_f1", "fixed", DecisionQuestionKind.Choice);
        var refuse = true;
        pr.ResolveFailure = () => refuse ? new CodeHostException(CodeHostFailureKind.Rejected, "no permission to execute ResolveReviewThread") : null;
        (await RequestFixCheckAsync(client, id)).Verdicts.ShouldHaveSingleItem().Verdict.ShouldBe("fixed");

        var deadline = DateTime.UtcNow + StepTimeout;
        JsonElement f1;
        while ((f1 = await FindingAsync(client, id, "F1")).GetProperty("syncState").GetString() != "Failed")
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"F1 of {id} did not fail its sync: {f1}");
            await Task.Delay(100);
        }
        var issue = f1.GetProperty("syncIssue");
        issue.GetProperty("operation").GetString().ShouldBe("resolve");
        issue.GetProperty("kind").GetString().ShouldBe("Rejected");
        issue.GetProperty("message").GetString().ShouldBe("no permission to execute ResolveReviewThread");
        issue.GetProperty("attempts").GetInt32().ShouldBe(1);
        pr.Read(p => p.Replies.Count).ShouldBe(1);

        refuse = false;
        using var retry = await client.PostAsync($"/api/review-findings/{f1.GetProperty("id").GetString()}/sync/retry", null);
        retry.StatusCode.ShouldBe(HttpStatusCode.OK, await retry.Content.ReadAsStringAsync());
        (await retry.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reset").GetInt32().ShouldBe(1);
        await CheckThreadAsync(client, id, pr, "Fixed", true);
        (await FindingAsync(client, id, "F1")).TryGetProperty("syncIssue", out var cleared).ShouldBeTrue();
        cleared.ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Test]
    [Arguments(25723, "partly", 0.9, "partly", "only partly fixed", false)]
    [Arguments(25724, "not-fixed", 0.55, "unverified", "probably not fixed", true)]
    public async Task C2571_settled_partial_and_inconclusive_keep_disposition_and_respect_publish_template(
        int number, string answer, double confidence, string verdict, string reply, bool suppress)
    {
        var (client, poller, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        await AcceptWithReplyAsync(number, poller, client, id);
        if (suppress)
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var snapshot = JsonSerializer.Serialize(new ReviewTemplateSnapshot(new() { ["publish"] = new("Review only", "test") }, [], []), ReviewWalk.Json);
            await db.ReviewRuns.Where(r => r.Id == Guid.Parse(id)).ExecuteUpdateAsync(u => u.SetProperty(r => r.TemplateSnapshotJson, snapshot));
        }
        factory.Decisions.Pick("fix_f1", answer, DecisionQuestionKind.Choice, confidence);
        var report = await RequestFixCheckAsync(client, id);
        var result = report.Verdicts.ShouldHaveSingleItem();
        result.Verdict.ShouldBe(verdict);
        result.RetainedStatus.ShouldBe("Accepted");
        await CheckThreadAsync(client, id, pr, "Accepted", false, reply);
        if (suppress)
            pr.Read(p => p.ConversationReplies.Count).ShouldBe(0);
        else
            pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem()).ShouldContain("still Accepted");
        report.Describe().ShouldNotContain("open findings");
        ReviewFixVerifySteps.PackSection(report).ShouldNotContain("still open");
        ReviewFixVerifySteps.PackSection(report).ShouldContain("Accepted");
    }

    [Test]
    public async Task C2571_priced_manual_check_preserves_the_next_automatic_push_budget()
    {
        var (client, poller, id, pr) = await DisputableRunAsync(25725);
        using var http = client;
        using var scope = factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var snapshot = factory.Services.GetRequiredService<ReviewTriggerSnapshot>();
        var day = DateOnly.FromDateTime(DateTime.UtcNow);
        var key = DefaultIdentity.Key;
        var before = await store.SpentTodayAsync("Repo", key, day, default);
        var rounds = await store.RoundsTodayAsync("Repo", key, day, default);
        var cost = await db.ReviewRuns.Where(r => r.Id == Guid.Parse(id)).Select(r => r.CostUsd).SingleAsync();
        try
        {
            await store.WriteRuleAsync(ReviewTriggerScope.Repo, key,
                new() { MaxUsdPerDay = before + 0.0001m, Updates = ReviewUpdateMode.Auto, UpdateDebounceSeconds = 0 }, "ops", DateTimeOffset.UtcNow, default);
            await snapshot.ReloadAsync(default);
            factory.Decisions.Pick("fix_f1", "not-fixed", DecisionQuestionKind.Choice);
            await RequestFixCheckAsync(client, id);
            var manual = await db.ReviewNodeExecutions.SingleAsync(n => n.RunId == Guid.Parse(id) && n.NodeId == "fix-check");
            manual.CostUsd.ShouldBeGreaterThanOrEqualTo(0.0001m);
            manual.InputTokens.ShouldBeGreaterThan(0);
            (await db.ReviewRuns.Where(r => r.Id == Guid.Parse(id)).Select(r => r.CostUsd).SingleAsync()).ShouldBe(cost + manual.CostUsd);
            var billed = await store.SpentTodayAsync("Repo", key, day, default);
            await CheckThreadAsync(client, id, pr, "Open", false);
            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            factory.Decisions.Pick("fix_f1", "fixed", DecisionQuestionKind.Choice);
            await PassAsync(poller);
            (await store.RoundsTodayAsync("Repo", key, day, default)).ShouldBe(rounds + 1);
            billed.ShouldBe(before);
            var run = await WaitForAsync(client, id, "AtGate", iterations: 2);
            Iteration(run, 2).GetProperty("trigger").GetString().ShouldBe("push");
        }
        finally
        {
            await store.WriteRuleAsync(ReviewTriggerScope.Repo, key, null, "ops", DateTimeOffset.UtcNow, default);
            await snapshot.ReloadAsync(default);
        }
    }

    private static async Task<FixVerifyReport> RequestFixCheckAsync(HttpClient client, string id)
    {
        using var response = await client.PostAsync($"/api/review-runs/{id}/fix-check", null);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<FixVerifyReport>()).ShouldNotBeNull();
    }
}

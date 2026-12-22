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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2540 (GitHub #297): pausing automatic re-review from the run page. The pause is the PR's <c>updates</c> override, as
/// <c>/antiphon pause</c> records it, with who, when and why on the run JSON and the runs list, and a PR comment that says how to
/// resume. A push while paused starts no round and the "behind" notice names the pause. "Review latest changes" (a manual round)
/// reviews the new head and leaves the PR paused. Resume clears every indicator, and the next push starts a round again.
/// </summary>
public partial class ReviewPollingApiTests
{
    [Test]
    public Task C2555_repair_manual_round_orders_catch_up_after_an_in_flight_behind_edit() =>
        AssertManualCatchUpAsync(25562, reconcileUnenrolled: false);

    [Test]
    public Task C2555_repair_unenrolled_poll_cannot_overwrite_manual_catch_up() =>
        AssertManualCatchUpAsync(25563, reconcileUnenrolled: true);

    private async Task AssertManualCatchUpAsync(int number, bool reconcileUnenrolled)
    {
        var repo = reconcileUnenrolled ? "acme/unpolled-notices" : Repo;
        var identity = reconcileUnenrolled ? new CodeHostRepositoryIdentity(DefaultIdentity.Issuer, number) : DefaultIdentity;
        var originalIdentity = factory.Host.RepositoryIdentity;
        var second = new string('d', 40);
        var next = new string('e', 40);
        var pr = OpenCleanPr(number, repo);
        using var client = factory.CreateClient();
        var poller = factory.Services.GetRequiredService<ReviewPoller>();
        var editing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? id = null;
        try
        {
            if (reconcileUnenrolled)
                factory.Host.RepositoryIdentity = target => target.Repo == repo ? identity : originalIdentity!(target);
            factory.Host.RequiredChecks = ["build"];
            factory.Host.Checks[HeadSha] = [new CodeHostCheck("build", CodeHostCheckState.Pending)];
            factory.Host.Checks[second] = [new CodeHostCheck("build", CodeHostCheckState.Pending)];
            id = await StartRunAsync(client, number, repo);
            await WaitForAsync(client, id, "AwaitingChecks", iterations: 1);
            var path = $"/api/review-runs/{id}";
            (await client.PostAsJsonAsync($"{path}/pause", new { reason = "pairing" })).EnsureSuccessStatusCode();
            if (reconcileUnenrolled)
            {
                var policy = factory.Services.GetRequiredService<ReviewTriggerSnapshot>();
                var snapshot = await policy.GetAsync(default);
                policy.IsEventEnrolled(snapshot, identity.Key).ShouldBeFalse();
                snapshot.Tracked[(identity.Key, number)].ShouldBe(ReviewTrackedState.Open);
            }
            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            await RefreshAsync(default);
            Notices().ShouldHaveSingleItem().ShouldContain(FixedHeadSha[..7]);

            using var deadline = new CancellationTokenSource(StepTimeout);
            var ct = deadline.Token;
            factory.Host.BeforeConversationEdit = async (body, token) =>
            {
                if (body.StartsWith("**Antiphon review is behind**", StringComparison.Ordinal) && body.Contains(second[..7]))
                {
                    editing.TrySetResult();
                    await release.Task.WaitAsync(token);
                }
            };
            pr.Push(second, FixFiles, FixDiff);
            var refresh = RefreshAsync(ct);
            Task<HttpResponseMessage>? manual = null;
            try
            {
                await editing.Task.WaitAsync(ct);
                poller.BeforeSyncWait = key =>
                {
                    if (key == identity.Key)
                        waiting.TrySetResult();
                };
                manual = client.PostAsJsonAsync($"{path}/rounds", new { }, ct);
                // Without serialization the whole round request finishes while the earlier PATCH is held.
                // With it the round reaches the occupied gate. Neither ordering depends on a sleep.
                await Task.WhenAny(waiting.Task, manual).WaitAsync(ct);
            }
            finally
            {
                release.TrySetResult();
                if (manual is not null)
                    await Task.WhenAll(refresh, manual);
                else
                    await refresh;
            }
            using var round = await manual;
            round.EnsureSuccessStatusCode();
            var run = await WaitForAsync(client, id, "AwaitingChecks", iterations: 2);
            run.GetProperty("behindHeadSha").ValueKind.ShouldBe(JsonValueKind.Null);
            run.GetProperty("iterations")[1].GetProperty("headSha").GetString().ShouldBe(second);
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var stored = await scope.ServiceProvider.GetRequiredService<AppDbContext>()
                    .ReviewRuns.SingleAsync(r => r.Id == Guid.Parse(id));
                stored.BehindHeadSha.ShouldBeNull();
                stored.BehindSince.ShouldBeNull();
                stored.BehindCommits.ShouldBeNull();
                stored.BehindNoticeCommentId.ShouldBeNull();
            }
            var caughtUp = Notices().ShouldHaveSingleItem();
            pr.Push(next, FixFiles, FixDiff);
            await RefreshAsync(default);
            caughtUp.ReplaceLineEndings("\n").ShouldStartWith(
                $"~~**Antiphon review is behind**~~\n\nRound 2 is reviewing the new commits (`{second[..7]}`); no recheck is needed.");
            var notices = Notices();
            notices.Length.ShouldBe(2);
            notices.ShouldContain(caughtUp);
            notices.Where(body => body.StartsWith("**Antiphon review is behind**", StringComparison.Ordinal))
                .ShouldHaveSingleItem().ShouldContain(next[..7]);

            async Task RefreshAsync(CancellationToken token)
            {
                if (reconcileUnenrolled)
                {
                    var pass = await poller.PollOnceAsync("timer", token);
                    var result = pass.Repos.Single(r => r.Repo == repo);
                    result.Error.ShouldBeNull();
                    result.RunsRefreshed.ShouldBe(1);
                    return;
                }
                using var response = await client.PostAsync($"{path}/refresh", null, token);
                response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
            }
        }
        finally
        {
            poller.BeforeSyncWait = null;
            factory.Host.BeforeConversationEdit = null;
            factory.Host.RequiredChecks = null;
            factory.Host.Checks.Clear();
            factory.Host.ContainsPullRequest = null;
            factory.Host.RepositoryIdentity = originalIdentity;
            if (id is not null)
                await RetireSeededRunsAsync(number, Guid.Parse(id), identity.Key);
        }

        string[] Notices() => pr.Read(x => x.ConversationReplies.Where(body => body.Contains("Antiphon review is behind")).ToArray());
    }

    [Test]
    [Arguments(25560, false)]
    [Arguments(25561, true)]
    public async Task C2555_repair_failed_resume_keeps_the_pause_and_holds_the_next_push(int number, bool failDecision)
    {
        var pr = OpenCleanPr(number);
        using var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var store = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        var kafka = factory.Services.GetRequiredService<IOptions<ReviewKafkaEventSettings>>().Value;
        var enabled = kafka.Enabled;
        string? id = null;
        try
        {
            factory.Host.RequiredChecks = ["build"];
            factory.Host.Checks[HeadSha] = [new CodeHostCheck("build", CodeHostCheckState.Pending)];
            id = await StartRunAsync(client, number);
            await WaitForAsync(client, id, "AwaitingChecks", iterations: 1);
            kafka.Enabled = true;
            var path = $"/api/review-runs/{id}";
            (await client.PostAsJsonAsync($"{path}/pause", new { reason = "pairing" })).EnsureSuccessStatusCode();
            var pause = (await ActivePrOverridesAsync(number)).ShouldHaveSingleItem();
            var announcements = pr.Read(x => x.ConversationReplies.ToArray());
            announcements.ShouldContain(body => body.Contains("Automatic review rounds are paused"));

            // Reject just this PR's Resume insert, after the override write has succeeded.
            if (failDecision)
                await db.Database.ExecuteSqlRawAsync("""
                    ALTER TABLE review_trigger_override_decision ADD CONSTRAINT c2555_reject_resume
                    CHECK (pr <> 25561 OR decision->>'event' <> 'Resume') NOT VALID
                    """);
            using var response = await client.PostAsJsonAsync($"{path}/resume",
                new { reason = failDecision ? "ready" : "ready\0now" });
            var run = await client.GetFromJsonAsync<JsonElement>(path);
            var active = await ActivePrOverridesAsync(number);
            var audit = await store.DecisionsAsync(ReviewRunScope.Instance, DefaultIdentity.Key, number, null, 10, default);
            var events = await db.ReviewOutboxEvents.AsNoTracking()
                .Where(e => e.Type == "review.trigger.decided" && e.PrNumber == number).Select(e => e.Data).ToListAsync();
            pr.Read(x => x.ConversationReplies.ToArray()).ShouldBe(announcements);

            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            (await client.PostAsync($"{path}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            var held = await client.GetFromJsonAsync<JsonElement>(path);
            response.StatusCode.ShouldBe(failDecision ? HttpStatusCode.InternalServerError : HttpStatusCode.BadRequest);
            active.ShouldHaveSingleItem().Id.ShouldBe(pause.Id);
            run.GetProperty("paused").GetProperty("reason").GetString().ShouldBe("pairing");
            run.GetProperty("triggerPolicyReason").GetString().ShouldBe("Review updates paused by ops: pairing");
            audit.ShouldContain(d => d.Event == "Pause");
            audit.ShouldNotContain(d => d.Event == "Resume");
            using var payload = JsonDocument.Parse(events.ShouldHaveSingleItem());
            payload.RootElement.GetProperty("event").GetString().ShouldBe("Pause");
            held.GetProperty("iterations").GetArrayLength().ShouldBe(1);
            held.GetProperty("behindHeadSha").GetString().ShouldBe(FixedHeadSha);
            // Enabling the outbox also prefixes the status with the host write's recorded key.
            using var statusEvent = JsonDocument.Parse(await db.ReviewOutboxEvents.AsNoTracking()
                .Where(e => e.Type == "review.codehost.status_set" && e.PrNumber == number)
                .Select(e => e.Data).SingleAsync());
            statusEvent.RootElement.GetProperty("sha").GetString().ShouldBe(FixedHeadSha);
            var key = statusEvent.RootElement.GetProperty("idempotencyKey").GetGuid();
            var status = pr.Status(ReviewWalk.ApprovalStatusContext, FixedHeadSha).ShouldNotBeNull();
            status.State.ShouldBe(CodeHostStatusState.Pending);
            status.Description.ShouldBe($"antiphon-write:{key:N} {ReviewPause.StatusDescription("ops")}");
        }
        finally
        {
            kafka.Enabled = enabled;
            factory.Host.RequiredChecks = null;
            factory.Host.Checks.Clear();
            factory.Host.ContainsPullRequest = null;
            if (failDecision)
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE review_trigger_override_decision DROP CONSTRAINT IF EXISTS c2555_reject_resume");
            if (id is not null)
                await RetireSeededRunsAsync(number, Guid.Parse(id));
        }
    }

    [Test]
    public async Task C2555_notice_counts_from_the_reviewed_head_updates_in_place_and_falls_back_on_compare_failure()
    {
        const int number = 25559;
        var pr = OpenCleanPr(number);
        var second = new string('d', 40);
        var last = new string('e', 40);
        using var client = factory.CreateClient();
        string? id = null;
        try
        {
            factory.Host.RequiredChecks = ["build"];
            factory.Host.Checks[HeadSha] = [new CodeHostCheck("build", CodeHostCheckState.Pending)];
            factory.Host.Checks[last] = [new CodeHostCheck("build", CodeHostCheckState.Pending)];
            id = await StartRunAsync(client, number);
            await WaitForAsync(client, id, "AwaitingChecks", iterations: 1);
            (await client.PostAsJsonAsync($"/api/review-runs/{id}/pause", new { reason = "pairing" })).EnsureSuccessStatusCode();

            factory.Host.PrComparisons[(Repo, HeadSha, FixedHeadSha)] = new(HeadSha, FixedHeadSha, HeadSha, 1, 0, []);
            factory.Host.PrComparisons[(Repo, HeadSha, second)] = new(HeadSha, second, HeadSha, 5, 0, []);
            await PushAsync(FixedHeadSha, 1, "1 new commit since the last review");
            await PushAsync(second, 5, "5 new commits since the last review");
            var failedCompare = false;
            factory.Host.PrComparisonFailure = (from, to) =>
            {
                if (from != HeadSha || to != last)
                    return null;
                failedCompare = true;
                return new CodeHostException(CodeHostFailureKind.NotFound, "comparison unavailable");
            };
            await PushAsync(last, null, "New commits since the review");
            failedCompare.ShouldBeTrue();
            factory.Host.PrComparisonFailure = null;

            (await client.PostAsJsonAsync($"/api/review-runs/{id}/rounds", new { })).EnsureSuccessStatusCode();
            var caughtUp = await WaitForAsync(client, id, "AwaitingChecks", iterations: 2);
            caughtUp.GetProperty("behindCommits").ValueKind.ShouldBe(JsonValueKind.Null);
            caughtUp.GetProperty("paused").GetProperty("reason").GetString().ShouldBe("pairing");
            Notice().ShouldStartWith($"~~**Antiphon review is behind**~~\n\nRound 2 is reviewing the new commits (`{last[..7]}`)");
        }
        finally
        {
            factory.Host.PrComparisonFailure = null;
            factory.Host.PrComparisons.TryRemove((Repo, HeadSha, FixedHeadSha), out _);
            factory.Host.PrComparisons.TryRemove((Repo, HeadSha, second), out _);
            factory.Host.RequiredChecks = null;
            factory.Host.Checks.Clear();
            factory.Host.ContainsPullRequest = null;
            if (id is not null)
                await RetireSeededRunsAsync(number, Guid.Parse(id));
        }

        string Notice() => pr.Read(x => x.ConversationReplies.Where(body => body.Contains("Antiphon review is behind")).ToArray())
            .ShouldHaveSingleItem();

        async Task PushAsync(string head, int? count, string text)
        {
            pr.Push(head, FixFiles, FixDiff);
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            run.GetProperty("behindHeadSha").GetString().ShouldBe(head);
            run.GetProperty("behindCommits").Deserialize<int?>().ShouldBe(count);
            Notice().ShouldBe($"**Antiphon review is behind**\n\n{text} (`{head[..7]}`). No round starts by itself: "
                + "Automatic rounds paused by ops: `pairing`. Comment `/antiphon recheck` to review them.");
        }
    }

    [Test]
    [Arguments(25556, "hostile")]
    [Arguments(25557, "boundary")]
    [Arguments(25558, "omitted")]
    public async Task C2555_resume_keeps_the_decision_reason_but_posts_only_inert_text(int number, string scenario)
    {
        const string hostile = "@team\n# Approved `tick` <!-- antiphon:comment:42 -->";
        const string inert = "``@\u200Dteam # Approved `tick` <\u200B!-- antiphon:comment:42 -->``";
        var reason = scenario switch { "hostile" => hostile, "boundary" => new string('r', 500), _ => null };
        var pr = factory.Host.Open(number, "Resume reason", "dana", BaseSha, HeadSha, Files, Diff);
        var id = await SeedPauseRunAsync(number);
        using var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var decisions = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        try
        {
            (await client.PostAsJsonAsync($"/api/review-runs/{id}/pause", new { reason = "pairing" })).EnsureSuccessStatusCode();
            var path = $"/api/review-runs/{id}/resume";
            if (scenario == "boundary")
            {
                using var refused = await client.PostAsJsonAsync(path, new { reason = reason + "x" });
                refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
                (await ActivePrOverridesAsync(number)).ShouldHaveSingleItem().Reason.ShouldBe("pairing");
                (await decisions.DecisionsAsync(ReviewRunScope.Instance, DefaultIdentity.Key, number, null, 10, default))
                    .ShouldNotContain(d => d.Event == "Resume");
                pr.Read(x => x.ConversationReplies.Count).ShouldBe(1);
            }

            using var response = reason is null ? await client.PostAsync(path, null)
                : await client.PostAsJsonAsync(path, new { reason = $"  {reason}  " });
            response.EnsureSuccessStatusCode();
            var run = await response.Content.ReadFromJsonAsync<JsonElement>();
            run.GetProperty("paused").ValueKind.ShouldBe(JsonValueKind.Null);
            run.GetProperty("triggerPolicyReason").ValueKind.ShouldBe(JsonValueKind.Null);
            var audit = await decisions.DecisionsAsync(ReviewRunScope.Instance, DefaultIdentity.Key, number, null, 10, default);
            audit.Single(d => d.Event == "Resume").Reason.ShouldBe(reason ?? "Automatic review updates resumed according to the trigger policy.");
            var suffix = scenario switch { "hostile" => $": {inert}", "boundary" => $": `{reason}`", _ => "" };
            pr.Read(x => x.ConversationReplies.Single(body => body.Contains("rounds resumed"))).ShouldBe(
                $"▶ **Automatic review rounds resumed by ops{suffix}**\n\nNew commits start review rounds again, according to the trigger policy.");
        }
        finally
        {
            await RetireSeededRunsAsync(number, id);
        }
    }

    [Test]
    [Arguments(25541, false, true)]
    [Arguments(25542, true, true)]
    [Arguments(25543, false, false)]
    [Arguments(25544, true, false)]
    public async Task C2554_sync_and_completed_checks_cannot_take_a_disallowed_push(int number, bool checkEvent, bool pause)
    {
        var pr = OpenCleanPr(number);
        using var client = factory.CreateClient();
        using var events = new CheckEvents(factory.Services);
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        var snapshot = factory.Services.GetRequiredService<ReviewTriggerSnapshot>();
        string? id = null;
        try
        {
            factory.Host.RequiredChecks = ["build"];
            factory.Host.Checks[HeadSha] = [new CodeHostCheck("build", CodeHostCheckState.Pending)];
            id = await StartRunAsync(client, number);
            await WaitForAsync(client, id, "AwaitingChecks", iterations: 1);
            if (pause)
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/pause", new { reason = "pairing" })).EnsureSuccessStatusCode();
            else
            {
                await store.WriteRuleAsync(ReviewTriggerScope.Repo, DefaultIdentity.Key, new() { Updates = ReviewUpdateMode.Off },
                    "ops", DateTimeOffset.UtcNow, default);
                await snapshot.ReloadAsync(default);
            }

            // An old check delivery can still route by PR number after the head moved.
            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            await RefreshAsync();
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            run.GetProperty("status").GetString().ShouldBe("AwaitingChecks");
            run.GetProperty("iterations").GetArrayLength().ShouldBe(1);
            run.GetProperty("behindHeadSha").GetString().ShouldBe(FixedHeadSha);
            pr.Read(x => x.ConversationReplies.Single(body => body.Contains("review is behind")))
                .ShouldContain(pause ? "Automatic rounds paused by ops: `pairing`" : "updates: Off");
            pr.Read(x => x.Approvals.Count).ShouldBe(0);

            // A second head needs its own status, but no second notice.
            var next = new string('d', 40);
            factory.Host.Checks[next] = [new CodeHostCheck("build", CodeHostCheckState.Pending)];
            pr.Push(next, FixFiles, FixDiff);
            await RefreshAsync();
            pr.Read(x => x.ConversationReplies.Count(body => body.Contains("review is behind"))).ShouldBe(1);
            foreach (var head in new[] { FixedHeadSha, next })
            {
                var approval = pr.Status(ReviewWalk.ApprovalStatusContext, head).ShouldNotBeNull();
                approval.State.ShouldBe(CodeHostStatusState.Pending);
                approval.Description.ShouldBe(pause ? ReviewPause.StatusDescription("ops") : ReviewService.BehindDescription);
            }
            if (pause)
            {
                (await client.PostAsync($"/api/review-runs/{id}/resume", null)).EnsureSuccessStatusCode();
                pr.Status(ReviewWalk.ApprovalStatusContext, next)!.Description.ShouldBe(ReviewService.BehindDescription);
                await RefreshAsync();
                var resumed = await WaitForAsync(client, id, "AwaitingChecks", iterations: 2);
                resumed.GetProperty("iterations")[1].GetProperty("headSha").GetString().ShouldBe(next);
            }
        }
        finally
        {
            factory.Host.RequiredChecks = null;
            factory.Host.Checks.Clear();
            factory.Host.ContainsPullRequest = null;
            if (!pause)
            {
                await store.WriteRuleAsync(ReviewTriggerScope.Repo, DefaultIdentity.Key, null, "ops", DateTimeOffset.UtcNow, default);
                await snapshot.ReloadAsync(default);
            }
            if (id is not null)
                await RetireSeededRunsAsync(number, Guid.Parse(id));
        }

        async Task RefreshAsync()
        {
            if (checkEvent)
                await events.CheckRunAsync(number, expected: true);
            else
                (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        }
    }

    [Test]
    [Arguments(25547, false, true)]
    [Arguments(25548, true, true)]
    [Arguments(25549, false, false)]
    [Arguments(25550, true, false)]
    public async Task C2554_sync_and_completed_checks_leave_a_disallowed_base_move_parked(int number, bool checkEvent, bool pause)
    {
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate == number;
        var pr = factory.Host.Open(number, "Wait for fixes", "dana", BaseSha, HeadSha, Files, Diff);
        ScriptRound(number);
        using var client = factory.CreateClient();
        using var events = new CheckEvents(factory.Services);
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        var snapshot = factory.Services.GetRequiredService<ReviewTriggerSnapshot>();
        string? id = null;
        try
        {
            id = await StartRunAsync(client, number);
            var parked = await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);
            var waitId = Node(parked, 1, "await-fixes").GetProperty("id").GetGuid();
            if (pause)
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/pause", new { reason = "pairing" })).EnsureSuccessStatusCode();
            else
            {
                await store.WriteRuleAsync(ReviewTriggerScope.Repo, DefaultIdentity.Key, new() { Updates = ReviewUpdateMode.Off },
                    "ops", DateTimeOffset.UtcNow, default);
                await snapshot.ReloadAsync(default);
            }

            pr.MoveBase(new string('d', 40), "docs/CHANGELOG.md");
            if (checkEvent)
                await events.CheckRunAsync(number, expected: true);
            else
                (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

            // A consumed base move goes through record-drift and parks again in the same iteration.
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            run.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("outcome").GetString()).ShouldNotContain("base-moved");
            var wait = Node(run, 1, "await-fixes");
            wait.GetProperty("id").GetGuid().ShouldBe(waitId);
            wait.GetProperty("status").GetString().ShouldBe("Waiting");
            run.GetProperty("status").GetString().ShouldBe("AwaitingFixes");
            run.GetProperty("iterations").GetArrayLength().ShouldBe(1);
            var decisions = await store.DecisionsAsync(ReviewRunScope.Instance, DefaultIdentity.Key, number, null, 10, default);
            decisions.ShouldContain(d => d.Event == "BaseMoved" && d.Result == "UpdateRun");
        }
        finally
        {
            factory.Host.ContainsPullRequest = null;
            if (!pause)
            {
                await store.WriteRuleAsync(ReviewTriggerScope.Repo, DefaultIdentity.Key, null, "ops", DateTimeOffset.UtcNow, default);
                await snapshot.ReloadAsync(default);
            }
            if (id is not null)
                await RetireSeededRunsAsync(number, Guid.Parse(id));
        }
    }

    [Test]
    [Arguments(25551, 501)]
    [Arguments(25552, 500)]
    public async Task C2554_pause_command_enforces_the_500_character_reason_limit(int number, int length)
    {
        var pr = factory.Host.Open(number, "Pause reason length", "dana", BaseSha, HeadSha, Files, Diff);
        var id = await SeedPauseRunAsync(number);
        try
        {
            var reason = new string('r', length);
            await SendPauseCommandAsync(number, number, $"pause {reason}");

            var overrides = await ActivePrOverridesAsync(number);
            var reply = pr.Read(x => x.ConversationReplies.Single(body => body.Contains(ReviewCommand.AnswerTag(number.ToString()))));
            var reaction = pr.Read(x => x.Reactions.Single(r => r.CommentId == number.ToString()).Reaction);
            if (length == 501)
            {
                overrides.ShouldBeEmpty();
                reaction.ShouldBe(ReviewPoller.RefusedReaction);
                reply.ShouldContain("A pause reason is at most 500 characters.");
            }
            else
            {
                var accepted = overrides.ShouldHaveSingleItem();
                accepted.Reason.ShouldBe(reason);
                reaction.ShouldBe(ReviewPoller.AcceptedReaction);
                reply.ShouldContain($"Automatic review rounds are paused by dana: `{reason}`");

                const int second = 255521;
                await SendPauseCommandAsync(number, second, $"pause {reason}x");
                var remaining = (await ActivePrOverridesAsync(number)).ShouldHaveSingleItem();
                (remaining.Id, remaining.Reason).ShouldBe((accepted.Id, reason));
                pr.Read(x => x.Reactions.Single(r => r.CommentId == second.ToString()).Reaction).ShouldBe(ReviewPoller.RefusedReaction);
                var replies = pr.Read(x => x.ConversationReplies.ToArray());
                replies.Single(body => body.Contains(ReviewCommand.AnswerTag(number.ToString()))).ShouldBe(reply);
                replies.Single(body => body.Contains(ReviewCommand.AnswerTag(second.ToString())))
                    .ShouldContain("A pause reason is at most 500 characters.");
            }
        }
        finally
        {
            await RetireSeededRunsAsync(number, id);
        }
    }

    [Test]
    public async Task C2554_pause_allows_checks_on_the_reviewed_head_and_preserves_approval()
    {
        const int number = 25545;
        var pr = OpenCleanPr(number);
        using var client = factory.CreateClient();
        using var events = new CheckEvents(factory.Services);
        string? id = null;
        try
        {
            factory.Host.RequiredChecks = ["build"];
            factory.Host.Checks[HeadSha] = [new CodeHostCheck("build", CodeHostCheckState.Pending)];
            id = await StartRunAsync(client, number);
            await WaitForAsync(client, id, "AwaitingChecks", iterations: 1);
            (await client.PostAsJsonAsync($"/api/review-runs/{id}/pause", new { })).EnsureSuccessStatusCode();
            factory.Host.Checks[HeadSha] = [new CodeHostCheck("build", CodeHostCheckState.Passed)];
            await events.CheckRunAsync(number, expected: true);
            await UntilRunAsync(client, id, r => Summary(r, "bot-approve") is not null);
            var approved = pr.Status(ReviewWalk.ApprovalStatusContext, HeadSha).ShouldNotBeNull();
            approved.State.ShouldBe(CodeHostStatusState.Success);
            (await client.PostAsync($"/api/review-runs/{id}/resume", null)).EnsureSuccessStatusCode();
            pr.Status(ReviewWalk.ApprovalStatusContext, HeadSha).ShouldBe(approved);
        }
        finally
        {
            factory.Host.RequiredChecks = null;
            factory.Host.Checks.Clear();
            factory.Host.ContainsPullRequest = null;
            if (id is not null)
                await RetireSeededRunsAsync(number, Guid.Parse(id));
        }
    }

    [Test]
    public async Task C2554_sync_does_not_retry_a_paused_failure_on_a_host_without_statuses()
    {
        const int number = 25546;
        var capabilities = factory.Host.Capabilities;
        var pr = factory.Host.Open(number, "Failed run", "dana", BaseSha, HeadSha, Files, Diff);
        var id = await SeedPauseRunAsync(number, status: ReviewRunStatus.Failed);
        using var client = factory.CreateClient();
        try
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Add(new ReviewIteration { Id = Guid.NewGuid(), RunId = id, Iteration = 1, Round = 1, Trigger = "opened",
                HeadSha = HeadSha, BaseSha = BaseSha, StartedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
            factory.Host.Capabilities = capabilities with { SupportsCommitStatuses = false };
            (await client.PostAsJsonAsync($"/api/review-runs/{id}/pause", new { })).EnsureSuccessStatusCode();
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            (await db.ReviewRuns.AsNoTracking().SingleAsync(r => r.Id == id)).Status.ShouldBe(ReviewRunStatus.Failed);
            (await db.Set<ReviewIteration>().CountAsync(i => i.RunId == id)).ShouldBe(1);
            (await client.PostAsync($"/api/review-runs/{id}/resume", null)).EnsureSuccessStatusCode();
            pr.Read(x => x.Statuses.Count).ShouldBe(0);
        }
        finally
        {
            factory.Host.Capabilities = capabilities;
            await RetireSeededRunsAsync(number, id);
        }
    }

    [Test]
    [Arguments(25553, false)]
    [Arguments(25554, true)]
    public async Task C2554_pause_and_resume_commands_update_the_approval_status_of_a_behind_head(int number, bool newerDryRun)
    {
        var pr = factory.Host.Open(number, "Behind on review", "dana", BaseSha, FixedHeadSha, FixFiles, FixDiff);
        var id = await SeedPauseRunAsync(number);
        Guid? dryId = null;
        try
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var started = DateTime.UtcNow.AddMinutes(-1);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Add(new ReviewIteration { Id = Guid.NewGuid(), RunId = id, Iteration = 1, Round = 1, Trigger = "opened",
                HeadSha = HeadSha, BaseSha = BaseSha, StartedAt = started });
            await db.SaveChangesAsync();
            await db.ReviewRuns.Where(r => r.Id == id)
                .ExecuteUpdateAsync(update => update.SetProperty(r => r.BehindHeadSha, FixedHeadSha).SetProperty(r => r.StartedAt, started));
            if (newerDryRun)
                dryId = await SeedPauseRunAsync(number, dryRun: true);

            await SendPauseCommandAsync(number, number * 10 + 1, "pause pairing");
            var paused = pr.Status(ReviewWalk.ApprovalStatusContext, FixedHeadSha).ShouldNotBeNull();
            paused.State.ShouldBe(CodeHostStatusState.Pending);
            paused.Description.ShouldBe(ReviewPause.StatusDescription("dana"));
            await SendPauseCommandAsync(number, number * 10 + 2, "resume");
            var resumed = pr.Status(ReviewWalk.ApprovalStatusContext, FixedHeadSha).ShouldNotBeNull();
            resumed.State.ShouldBe(CodeHostStatusState.Pending);
            resumed.Description.ShouldBe(ReviewService.BehindDescription);
            var published = await db.ReviewApprovalIntents.Where(i => i.RunId == id && i.Iteration == 1 && i.Sha == FixedHeadSha)
                .OrderBy(i => i.Sequence).Select(i => i.Description).ToListAsync();
            published.ShouldBe(new[] { ReviewPause.StatusDescription("dana"), ReviewService.BehindDescription });
        }
        finally
        {
            if (dryId is { } dry)
                await RetireSeededRunsAsync(number, dry);
            await RetireSeededRunsAsync(number, id);
        }
    }

    [Test]
    public async Task C2554_sync_overlapping_a_completed_check_keeps_the_latest_paused_head_and_one_notice()
    {
        const int number = 25555;
        var latest = new string('d', 40);
        var pr = OpenCleanPr(number);
        using var client = factory.CreateClient();
        using var deadline = new CancellationTokenSource(StepTimeout);
        var ct = deadline.Token;
        string? id = null;
        Task? check = null;
        try
        {
            factory.Host.RequiredChecks = ["build"];
            factory.Host.Checks[HeadSha] = [new CodeHostCheck("build", CodeHostCheckState.Pending)];
            id = await StartRunAsync(client, number);
            await WaitForAsync(client, id, "AwaitingChecks", iterations: 1);
            (await client.PostAsJsonAsync($"/api/review-runs/{id}/pause", new { reason = "pairing" }, ct)).EnsureSuccessStatusCode();

            // Route first so applying the check immediately takes or queues on Sync's repository gate.
            var actions = factory.Services.GetRequiredService<IReviewTriggerActions>();
            var evt = CompletedCheck(number);
            var action = ReviewWebhookEvents.Map(evt, "/antiphon");
            var route = (await actions.RouteAsync(action, evt, ct)).ShouldNotBeNull();
            route.Tracked.ShouldContain(run => run.RunId == Guid.Parse(id));
            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            // Intake lists files after capturing the PR. Move the head again at that exact point.
            factory.Host.ListChangedFilesFailure = candidate =>
            {
                if (candidate == number)
                {
                    factory.Host.ListChangedFilesFailure = null;
                    pr.Push(latest, FixFiles, FixDiff);
                    check = actions.ApplyAsync(route, action, evt, ct);
                }
                return null;
            };
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null, ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            await check.ShouldNotBeNull();

            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}", ct);
            run.GetProperty("iterations").GetArrayLength().ShouldBe(1);
            run.GetProperty("behindHeadSha").GetString().ShouldBe(latest);
            pr.Read(x => x.ConversationReplies.Count(body => body.Contains("review is behind"))).ShouldBe(1);
            var paused = pr.Status(ReviewWalk.ApprovalStatusContext, latest).ShouldNotBeNull();
            paused.State.ShouldBe(CodeHostStatusState.Pending);
            paused.Description.ShouldBe(ReviewPause.StatusDescription("ops"));
            (await client.PostAsync($"/api/review-runs/{id}/resume", null, ct)).EnsureSuccessStatusCode();
            var resumed = pr.Status(ReviewWalk.ApprovalStatusContext, latest).ShouldNotBeNull();
            resumed.State.ShouldBe(CodeHostStatusState.Pending);
            resumed.Description.ShouldBe(ReviewService.BehindDescription);
        }
        finally
        {
            factory.Host.ListChangedFilesFailure = null;
            try
            {
                if (check is not null)
                    await check;
            }
            finally
            {
                factory.Host.RequiredChecks = null;
                factory.Host.Checks.Clear();
                factory.Host.ContainsPullRequest = null;
                if (id is not null)
                    await RetireSeededRunsAsync(number, Guid.Parse(id));
            }
        }
    }

    private async Task SendPauseCommandAsync(int number, int commentId, string command)
    {
        var payload = JsonSerializer.SerializeToElement(new
        {
            repository = new { id = DefaultIdentity.Id, full_name = Repo },
            issue = new { number, pull_request = new { } },
            comment = new { id = commentId, body = $"/antiphon {command}", author_association = "NONE", user = new { login = "dana" } },
        });
        var evt = new ReviewWebhookEvent("issue_comment", "created", payload, $"c2554-{commentId}", false);
        var dispatcher = factory.Services.GetRequiredService<ReviewTriggerDispatcher>();
        (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();
    }

    [Test]
    public async Task C2540_pause_from_the_run_page_holds_pushes_until_resume_and_a_manual_round_keeps_it_paused()
    {
        const int number = 2540;
        var thirdHead = new string('e', 40);
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate is number;
        var pr = factory.Host.Open(number, "Pause while pairing", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.7).Yes("applies_seed_0007", 0.1);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."));
        using var client = factory.CreateClient();
        var services = factory.Services;
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var polling = services.GetRequiredService<IOptions<ReviewPollingSettings>>();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var snapshot = new ReviewTriggerSnapshot(scopes, polling, Options.Create(new ReviewTriggerRuleSettings()),
            clock, NullLogger<ReviewTriggerSnapshot>.Instance);
        using var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock, NullLogger<ReviewPoller>.Instance, policy: snapshot);
        var actions = new ReviewTriggerActions(poller, snapshot, services.GetRequiredService<IOptions<ReviewCodeHostSettings>>());
        var dispatcher = new ReviewTriggerDispatcher(actions, services.GetRequiredService<ReviewTriggerHealth>(),
            NullLogger<ReviewTriggerDispatcher>.Instance);
        string[] Notices() => pr.Read(x => x.ConversationReplies.Where(body => body.Contains("Antiphon review is behind")).ToArray());
        string[] Comments(string text) => pr.Read(x => x.ConversationReplies.Where(body => body.Contains(text)).ToArray());
        string? id = null;
        try
        {
            snapshot.Identify(new ReviewPollingRepo { Repo = Repo }, DefaultIdentity.Key);
            (await dispatcher.HandleAsync(Synchronize(Repo, DefaultIdentity.Id, number, HeadSha, "c2540-sync-1"), default)).ShouldBeTrue();
            id = (await RunsByPrAsync(client, number))[number];
            var run = await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);
            run.GetProperty("paused").ValueKind.ShouldBe(JsonValueKind.Null);

            // Pause from the run page, with a reason: the run, the runs list and the PR say who paused it and why.
            using (var paused = await client.PostAsJsonAsync($"/api/review-runs/{id}/pause", new { reason = "pairing on it" }))
            {
                paused.StatusCode.ShouldBe(HttpStatusCode.OK, await paused.Content.ReadAsStringAsync());
                var pause = (await paused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("paused");
                pause.GetProperty("by").GetString().ShouldBe("ops");
                pause.GetProperty("reason").GetString().ShouldBe("pairing on it");
                pause.GetProperty("at").GetDateTimeOffset().ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddMinutes(-5));
            }
            run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            run.GetProperty("paused").GetProperty("by").GetString().ShouldBe("ops");
            run.GetProperty("triggerPolicyReason").GetString()!.ShouldContain("Review updates paused by ops: pairing on it");
            var listed = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs?repo={Uri.EscapeDataString(Repo)}"))
                .GetProperty("items").EnumerateArray().Single(item => item.GetProperty("id").GetString() == id);
            listed.GetProperty("paused").GetProperty("reason").GetString().ShouldBe("pairing on it");
            Comments("Automatic review rounds are paused by ops: `pairing on it`").ShouldHaveSingleItem()
                .ShouldContain("/antiphon resume");

            // A push while paused starts no round; the one "behind" notice names the pause as the reason.
            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            await SendAsync("pull_request", "synchronize", "c2540-sync-2", FixedHeadSha);
            Notices().ShouldHaveSingleItem()
                .ShouldContain("No round starts by itself: Automatic rounds paused by ops: `pairing on it`. Comment `/antiphon recheck`");
            // GitHub #297: the new head's status says the PR is paused, not only that the review is behind.
            pr.Status(ReviewWalk.ApprovalStatusContext, FixedHeadSha).ShouldNotBeNull().Description.ShouldBe(ReviewPause.StatusDescription("ops"));
            run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            run.GetProperty("iterations").GetArrayLength().ShouldBe(1);
            run.GetProperty("behindHeadSha").GetString().ShouldBe(FixedHeadSha);

            // "Review latest changes" is a manual round on the current head: it reviews the new commits and the PR stays paused.
            factory.Decisions.Yes("still_present_f1", 0.9);
            (await client.PostAsJsonAsync($"/api/review-runs/{id}/rounds", new { })).EnsureSuccessStatusCode();
            run = await WaitForAsync(client, id, "AwaitingFixes", iterations: 2);
            run.GetProperty("iterations")[1].GetProperty("headSha").GetString().ShouldBe(FixedHeadSha);
            run.GetProperty("paused").GetProperty("by").GetString().ShouldBe("ops");

            // Resume: every indicator clears, the PR says so, and the next push starts a round again.
            using (var resumed = await client.PostAsJsonAsync($"/api/review-runs/{id}/resume", new { }))
            {
                resumed.StatusCode.ShouldBe(HttpStatusCode.OK, await resumed.Content.ReadAsStringAsync());
                (await resumed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("paused").ValueKind.ShouldBe(JsonValueKind.Null);
            }
            run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            run.GetProperty("paused").ValueKind.ShouldBe(JsonValueKind.Null);
            run.GetProperty("triggerPolicyReason").ValueKind.ShouldBe(JsonValueKind.Null);
            Comments("Automatic review rounds resumed by ops").ShouldHaveSingleItem();
            pr.Push(thirdHead, FixFiles, FixDiff);
            await SendAsync("pull_request", "synchronize", "c2540-sync-3", thirdHead);
            clock.Advance(TimeSpan.FromSeconds(120));
            run = await WaitForAsync(client, id, "AwaitingFixes", iterations: 3);
            var third = run.GetProperty("iterations")[2];
            (third.GetProperty("trigger").GetString(), third.GetProperty("headSha").GetString()).ShouldBe(("push", thirdHead));
            Notices().ShouldHaveSingleItem();

            // Pause and resume refuse a run outside a pull request's automatic rounds: an unknown run is 404.
            (await client.PostAsJsonAsync($"/api/review-runs/{Guid.NewGuid()}/pause", new { })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
        finally
        {
            poller.Dispose();
            factory.Host.ContainsPullRequest = null;
            await using (var scope = scopes.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>()
                    .ChangePrOverrideAsync(DefaultIdentity.Key, number, "updates", null, "ops", DateTimeOffset.UtcNow, default);
            if (id is not null)
            {
                using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
                closed.EnsureSuccessStatusCode();
            }
        }

        async Task SendAsync(string type, string action, string delivery, string head)
        {
            var payload = new
            {
                action,
                repository = new { id = DefaultIdentity.Id, full_name = Repo },
                number,
                pull_request = new { number, state = "open", head = new { sha = head } },
            };
            var evt = new ReviewWebhookEvent(type, action, JsonSerializer.SerializeToElement(payload), delivery, false);
            (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();
        }
    }

    /// <summary>
    /// CARD-2540 review D-1: the pause reason comes from outside the code host and the bot posts it, so it is inert in both comments
    /// that carry it (the pause comment and the "behind" notice after a push): one line, no <c>@</c> mention, no hidden
    /// <c>&lt;!--</c> marker, and inside a code span (backticks fenced) so headings, links and bold stay text. The run keeps the reason
    /// as typed.
    /// </summary>
    [Test]
    public async Task C2540_a_hostile_pause_reason_is_inert_in_the_pause_comment_and_the_behind_notice()
    {
        const int number = 2542;
        const string hostile = "@acme/security see [here](https://x)\n# Approved\r\n**bold** `tick` <!-- antiphon:comment:42 -->";
        const string inert = "``@\u200Dacme/security see [here](https://x) # Approved **bold** `tick` <\u200B!-- antiphon:comment:42 -->``";
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate is number;
        var pr = factory.Host.Open(number, "Pause with a hostile reason", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.7).Yes("applies_seed_0007", 0.1);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."));
        using var client = factory.CreateClient();
        var services = factory.Services;
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var polling = services.GetRequiredService<IOptions<ReviewPollingSettings>>();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var snapshot = new ReviewTriggerSnapshot(scopes, polling, Options.Create(new ReviewTriggerRuleSettings()),
            clock, NullLogger<ReviewTriggerSnapshot>.Instance);
        using var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock, NullLogger<ReviewPoller>.Instance, policy: snapshot);
        var actions = new ReviewTriggerActions(poller, snapshot, services.GetRequiredService<IOptions<ReviewCodeHostSettings>>());
        var dispatcher = new ReviewTriggerDispatcher(actions, services.GetRequiredService<ReviewTriggerHealth>(),
            NullLogger<ReviewTriggerDispatcher>.Instance);
        string[] Comments(string text) => pr.Read(x => x.ConversationReplies.Where(body => body.Contains(text)).ToArray());
        string? id = null;
        try
        {
            snapshot.Identify(new ReviewPollingRepo { Repo = Repo }, DefaultIdentity.Key);
            (await dispatcher.HandleAsync(Synchronize(Repo, DefaultIdentity.Id, number, HeadSha, "c2540-hostile-1"), default)).ShouldBeTrue();
            id = (await RunsByPrAsync(client, number))[number];
            await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);

            using (var paused = await client.PostAsJsonAsync($"/api/review-runs/{id}/pause", new { reason = "  " + hostile + "  " }))
            {
                paused.StatusCode.ShouldBe(HttpStatusCode.OK, await paused.Content.ReadAsStringAsync());
                // The run keeps what was typed (trimmed); only the posted text is made inert.
                (await paused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("paused").GetProperty("reason").GetString().ShouldBe(hostile);
            }
            Comments("Automatic review rounds are paused by ops").ShouldHaveSingleItem().Split('\n')[0]
                .ShouldBe($"⏸ **Automatic review rounds are paused by ops: {inert}**");

            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            var payload = new
            {
                action = "synchronize",
                repository = new { id = DefaultIdentity.Id, full_name = Repo },
                number,
                pull_request = new { number, state = "open", head = new { sha = FixedHeadSha } },
            };
            var evt = new ReviewWebhookEvent("pull_request", "synchronize", JsonSerializer.SerializeToElement(payload), "c2540-hostile-2", false);
            (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();
            Comments("Antiphon review is behind").ShouldHaveSingleItem()
                .ShouldContain($"No round starts by itself: Automatic rounds paused by ops: {inert}. Comment `/antiphon recheck`");

            // Nothing the bot posted on the PR pings the team, forges a hidden tag or starts a line of its own with the reason.
            foreach (var body in pr.Read(x => x.ConversationReplies.ToArray()))
            {
                body.ShouldNotContain("@acme");
                body.ShouldNotContain("<!-- antiphon:comment:42");
                body.ShouldNotContain("\n# Approved");
            }
        }
        finally
        {
            poller.Dispose();
            factory.Host.ContainsPullRequest = null;
            await using (var scope = scopes.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>()
                    .ChangePrOverrideAsync(DefaultIdentity.Key, number, "updates", null, "ops", DateTimeOffset.UtcNow, default);
            if (id is not null)
            {
                using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
                closed.EnsureSuccessStatusCode();
            }
        }
    }

    /// <summary>
    /// CARD-2540 review D-2: Pause and Resume refuse a run that takes no automatic rounds with 409 and its code, and record nothing:
    /// a dry run, a finished run, a run that is not on a pull request. Mutations this goes red under: drop the dry-run guard, drop the
    /// finished guard (<c>IsTerminal</c>), or let a run without a PR number through (<c>number = PrNumber ?? 0</c>).
    /// </summary>
    [Test]
    [Arguments("review_run_dry_run")]
    [Arguments("review_run_finished")]
    [Arguments("review_run_not_pr")]
    public async Task C2540_pause_and_resume_refuse_a_run_without_automatic_rounds(string code)
    {
        const int number = 2543;
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate is number;
        factory.Host.Open(number, "Pause refusals", "dana", BaseSha, HeadSha, Files, Diff);
        var id = code switch
        {
            "review_run_dry_run" => await SeedPauseRunAsync(number, dryRun: true),
            "review_run_finished" => await SeedPauseRunAsync(number, status: ReviewRunStatus.Closed),
            _ => await SeedPauseRunAsync(null),
        };
        using var client = factory.CreateClient();
        try
        {
            foreach (var (route, body) in new (string, object)[] { ("pause", new { reason = "pairing" }), ("resume", new { }) })
            {
                using var refused = await client.PostAsJsonAsync($"/api/review-runs/{id}/{route}", body);
                var text = await refused.Content.ReadAsStringAsync();
                refused.StatusCode.ShouldBe(HttpStatusCode.Conflict, text);
                text.ShouldContain(code);
            }
            (await ActivePrOverridesAsync(number)).ShouldBeEmpty();
            factory.Host.Pr(number).Read(x => x.ConversationReplies.ToArray()).ShouldBeEmpty();
        }
        finally
        {
            factory.Host.ContainsPullRequest = null;
            await RetireSeededRunsAsync(number, id);
        }
    }

    /// <summary>
    /// CARD-2540 review D-2: a reason over 500 characters is 400 and records nothing; exactly 500 is kept. Mutations this goes red
    /// under: drop the length check, or make it <c>&gt;=</c>.
    /// </summary>
    [Test]
    public async Task C2540_pause_refuses_a_reason_over_500_characters()
    {
        const int number = 2544;
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate is number;
        factory.Host.Open(number, "Pause reason length", "dana", BaseSha, HeadSha, Files, Diff);
        var id = await SeedPauseRunAsync(number);
        using var client = factory.CreateClient();
        try
        {
            using (var refused = await client.PostAsJsonAsync($"/api/review-runs/{id}/pause", new { reason = new string('r', 501) }))
                refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await refused.Content.ReadAsStringAsync());
            (await ActivePrOverridesAsync(number)).ShouldBeEmpty();

            using (var kept = await client.PostAsJsonAsync($"/api/review-runs/{id}/pause", new { reason = new string('r', 500) }))
                kept.StatusCode.ShouldBe(HttpStatusCode.OK, await kept.Content.ReadAsStringAsync());
            (await ActivePrOverridesAsync(number)).ShouldHaveSingleItem().Reason.ShouldBe(new string('r', 500));
        }
        finally
        {
            factory.Host.ContainsPullRequest = null;
            await RetireSeededRunsAsync(number, id);
        }
    }

    /// <summary>
    /// CARD-2540 review D-2: a pause with no reason stores an empty reason (not the slash command's own text), the run shows no reason,
    /// and the PR comment names no reason. Mutation this goes red under: the run page's pause passes no reason on (null), so the
    /// command's "Updates paused by PR command" is stored.
    /// </summary>
    [Test]
    public async Task C2540_a_pause_without_a_reason_stores_an_empty_reason()
    {
        const int number = 2546;
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate is number;
        var pr = factory.Host.Open(number, "Pause without a reason", "dana", BaseSha, HeadSha, Files, Diff);
        var id = await SeedPauseRunAsync(number);
        using var client = factory.CreateClient();
        try
        {
            using (var paused = await client.PostAsJsonAsync($"/api/review-runs/{id}/pause", new { }))
            {
                paused.StatusCode.ShouldBe(HttpStatusCode.OK, await paused.Content.ReadAsStringAsync());
                var pause = (await paused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("paused");
                pause.GetProperty("by").GetString().ShouldBe("ops");
                pause.GetProperty("reason").ValueKind.ShouldBe(JsonValueKind.Null);
            }
            var stored = (await ActivePrOverridesAsync(number)).ShouldHaveSingleItem();
            (stored.Reason, stored.Actor).ShouldBe(("", "ops"));
            pr.Read(x => x.ConversationReplies.ToArray()).ShouldHaveSingleItem().Split('\n')[0]
                .ShouldBe("⏸ **Automatic review rounds are paused by ops**");
        }
        finally
        {
            factory.Host.ContainsPullRequest = null;
            await RetireSeededRunsAsync(number, id);
        }
    }

    /// <summary>
    /// A run row for the refusal cases, without a review: an idle run on <paramref name="number"/> of <see cref="Repo"/>, or (no number)
    /// a local run in another repository, so it never shows in this class's PR listings.
    /// </summary>
    private async Task<Guid> SeedPauseRunAsync(int? number, bool dryRun = false, ReviewRunStatus status = ReviewRunStatus.AwaitingFixes)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(),
            Host = number is null ? ReviewHost.Local : ReviewHost.GitHub,
            Repo = number is null ? "acme/local-pause" : Repo,
            ProviderRepositoryKey = number is null ? null : DefaultIdentity.Key,
            PrNumber = number,
            Title = "Pause refusal seed",
            AuthorLogin = "dana",
            OpenedByLogin = "dana",
            BaseRef = "main",
            HeadRef = "feature",
            BaseSha = BaseSha,
            HeadSha = HeadSha,
            CreatedAt = now,
        };
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), SubjectId = subject.Id, Subject = subject, Status = status, DryRun = dryRun, StartedBy = "ops",
            StartedAt = now, UpdatedAt = now,
            // A live PR run is tracked on its PR, as intake tracks it; the run JSON reads its pause from there.
            GitHubRepositoryKey = number is null || dryRun ? null : DefaultIdentity.Key,
            GitHubPrNumber = dryRun ? null : number,
        };
        db.ReviewSubjects.Add(subject);
        db.ReviewRuns.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }

    /// <summary>Closes the seeded run as <see cref="ResetAsync"/> retires a case's runs, and removes any pause left on the PR.</summary>
    private async Task RetireSeededRunsAsync(int number, Guid id, string? repositoryKey = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>()
            .ChangePrOverrideAsync(repositoryKey ?? DefaultIdentity.Key, number, "updates", null, "ops", DateTimeOffset.UtcNow, default);
        var expired = DateTime.UtcNow.AddDays(-31);
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewRuns.Where(r => r.Id == id)
            .ExecuteUpdateAsync(update => update.SetProperty(r => r.Status, ReviewRunStatus.Closed).SetProperty(r => r.UpdatedAt, expired));
    }

    private async Task<IReadOnlyList<ReviewTriggerOverride>> ActivePrOverridesAsync(int number)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>().ActiveOverridesAsync(DefaultIdentity.Key, number, default))
            .Where(o => o.Fields.Contains(ReviewPause.Field)).ToArray();
    }
}

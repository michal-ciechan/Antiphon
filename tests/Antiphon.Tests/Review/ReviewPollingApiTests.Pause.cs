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
            pr.Status(ReviewWalk.ApprovalStatusContext, FixedHeadSha).ShouldNotBeNull().Description.ShouldBe(ReviewService.BehindDescription);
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
        const string inert = "``@‍acme/security see [here](https://x) # Approved **bold** `tick` <​!-- antiphon:comment:42 -->``";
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
    /// CARD-2540 review D-2: a repository-scoped sign-in (here a BYOA key with <c>reviews.write</c>) gets 404 for an existing run in a
    /// repository outside its scope, for Pause and Resume, and nothing is recorded; the same key reaches the run while it is in scope.
    /// Mutation this goes red under: the routes read the run without the viewer's repository scope (drop the <c>RepositoryKeys</c>
    /// filter <c>GetRunAsync</c> applies).
    /// </summary>
    [Test]
    public async Task C2540_pause_and_resume_are_404_for_a_run_outside_a_repository_scoped_sign_in()
    {
        const int number = 2545;
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate is number;
        factory.Host.Open(number, "Pause out of scope", "dana", BaseSha, HeadSha, Files, Diff);
        var id = await SeedPauseRunAsync(number);
        using var client = factory.CreateClient();
        Guid? keyId = null;
        try
        {
            using var created = await client.PostAsJsonAsync("/api/byoa/keys",
                new { name = "c2540 scoped agent", scopes = new[] { "reviews.read", "reviews.write" } });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var body = await created.Content.ReadFromJsonAsync<JsonElement>();
            keyId = body.GetProperty("key").GetProperty("id").GetGuid();
            using var agent = factory.CreateClient();
            agent.DefaultRequestHeaders.Add(ByoaAuth.HeaderName, body.GetProperty("secret").GetString()!);

            // In scope, the key reaches the run: a reason that is too long is the 400 of a visible run.
            await ScopeKeyAsync(keyId.Value, DefaultIdentity.Key);
            using (var inScope = await agent.PostAsJsonAsync($"/api/review-runs/{id}/pause", new { reason = new string('r', 501) }))
                inScope.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await inScope.Content.ReadAsStringAsync());

            await ScopeKeyAsync(keyId.Value, new CodeHostRepositoryIdentity(DefaultIdentity.Issuer, 999).Key);
            using (var paused = await agent.PostAsJsonAsync($"/api/review-runs/{id}/pause", new { reason = "pairing" }))
                paused.StatusCode.ShouldBe(HttpStatusCode.NotFound, await paused.Content.ReadAsStringAsync());
            using (var resumed = await agent.PostAsJsonAsync($"/api/review-runs/{id}/resume", new { }))
                resumed.StatusCode.ShouldBe(HttpStatusCode.NotFound, await resumed.Content.ReadAsStringAsync());
            (await ActivePrOverridesAsync(number)).ShouldBeEmpty();
            factory.Host.Pr(number).Read(x => x.ConversationReplies.ToArray()).ShouldBeEmpty();
        }
        finally
        {
            factory.Host.ContainsPullRequest = null;
            if (keyId is { } key)
                (await client.PostAsJsonAsync($"/api/byoa/keys/{key}/revoke", new { })).Dispose();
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
        };
        db.ReviewSubjects.Add(subject);
        db.ReviewRuns.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }

    /// <summary>Closes the seeded run as <see cref="ResetAsync"/> retires a case's runs, and removes any pause left on the PR.</summary>
    private async Task RetireSeededRunsAsync(int number, Guid id)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>()
            .ChangePrOverrideAsync(DefaultIdentity.Key, number, "updates", null, "ops", DateTimeOffset.UtcNow, default);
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

    private async Task ScopeKeyAsync(Guid keyId, string repositoryKey)
    {
        var json = JsonSerializer.Serialize(new[] { repositoryKey });
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().ByoaKeys.Where(k => k.Id == keyId)
            .ExecuteUpdateAsync(set => set.SetProperty(k => k.RepositoryKeysJson, json));
    }
}

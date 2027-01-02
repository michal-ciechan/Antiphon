using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    private sealed class RequestPermissions : IReviewRepoAccess
    {
        public Task<ReviewRepositoryPermission?> GetPermissionAsync(string repo, GitHubSignInUser user, CancellationToken ct) =>
            Task.FromResult<ReviewRepositoryPermission?>(null);

        public Func<string, string?>? GatePermission { get; set; }

        public Task<string?> GetLoginPermissionAsync(string repo, string login, CancellationToken ct) =>
            Task.FromResult(repo == Repo ? GatePermission?.Invoke(login) : null);

        public Task<string?> GetLoginPermissionAsync(string repo, string repositoryKey, string login, CancellationToken ct) =>
            Task.FromResult<string?>(repo == Repo && repositoryKey == DefaultIdentity.Key && login == "lee" ? "write" : "read");
    }

    [Test]
    [Arguments(25601, false)]
    [Arguments(25602, true)]
    public async Task Bot_review_request_bypasses_four_hour_debounce_once_on_the_live_head(int number, bool missed)
    {
        using var client = factory.CreateClient();
        var pr = PrepareRequest(number);
        var services = factory.Services;
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var polling = services.GetRequiredService<IOptions<ReviewPollingSettings>>();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var snapshot = new ReviewTriggerSnapshot(scopes, polling, Options.Create(new ReviewTriggerRuleSettings()),
            clock, NullLogger<ReviewTriggerSnapshot>.Instance);
        using var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock, NullLogger<ReviewPoller>.Instance, policy: snapshot);
        var health = new ReviewTriggerHealth(Options.Create(new ReviewTriggerSettings()), polling, clock);
        var actions = new ReviewTriggerActions(poller, snapshot, services.GetRequiredService<IOptions<ReviewCodeHostSettings>>());
        var dispatcher = new ReviewTriggerDispatcher(actions, health, NullLogger<ReviewTriggerDispatcher>.Instance);
        await using var scope = scopes.CreateAsyncScope();
        var rules = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        try
        {
            snapshot.Identify(new ReviewPollingRepo { Repo = Repo }, DefaultIdentity.Key);
            (await dispatcher.HandleAsync(Synchronize(Repo, DefaultIdentity.Id, number, HeadSha, "initial"), default)).ShouldBeTrue();
            var id = (await RunsByPrAsync(client, number))[number];
            await WaitForAsync(client, id, "AwaitingFixes", 1);
            // The class shares daily counters. Exhaust the automatic budget only after the first round.
            await rules.WriteRuleAsync(ReviewTriggerScope.Repo, DefaultIdentity.Key,
                new() { Updates = ReviewUpdateMode.Auto, UpdateDebounceSeconds = 14400, MaxRoundsPerDay = 1 },
                "ops", clock.GetUtcNow(), default);
            await snapshot.ReloadAsync(default);
            factory.Decisions.Yes("still_present_f1", 0.9);
            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            var push = RequestEvent(number, "lee", "robot", "push", DateTime.UtcNow, "synchronize", FixedHeadSha);
            (await SendAsync(dispatcher, push)).ShouldBeTrue();
            clock.Advance(TimeSpan.FromMinutes(1));
            (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}")).GetProperty("iterations").GetArrayLength().ShouldBe(1);

            var at = clock.GetUtcNow().UtcDateTime;
            var request = RequestEvent(number, "lee", "ROBOT", "request", at);
            pr.RequestedReviewers = [new("robot")];
            pr.ReviewRequests = [new(new("robot"), "lee", at.AddDays(-1)), new(new("robot"), "lee", at)];
            if (missed)
                (await PassAsync(poller)).CommandsHandled.ShouldBe(1);
            else
            {
                (await SendAsync(dispatcher, request)).ShouldBeTrue();
                health.ToDto().Handled["pull_request/review_requested"].ShouldBe(1);
                (await SendAsync(dispatcher, request)).ShouldBeFalse();
            }

            var run = await WaitForAsync(client, id, "AwaitingFixes", 2);
            var second = Iteration(run, 2);
            second.GetProperty("headSha").GetString().ShouldBe(FixedHeadSha);
            second.GetProperty("round").GetInt32().ShouldBe(2);
            var trigger = second.GetProperty("trigger").GetString().ShouldNotBeNull();
            trigger.ShouldContain("lee");
            ReviewCostReport.KindOf(trigger).ShouldBe("command");
            pr.Read(p => p.Reviews.Last().Body).ShouldContain("requested by lee via Re-request review");

            // A late webhook and reconciliation see the same request. Neither may send a stale-head reply.
            await SendAsync(dispatcher, request with { DeliveryId = "late" });
            (await PassAsync(poller)).CommandsHandled.ShouldBe(0);
            pr.Read(p => p.ConversationReplies.ToList()).ShouldBeEmpty();
            var reads = 0;
            factory.Host.BeforeGetPullRequest = (_, _) => { Interlocked.Increment(ref reads); return Task.CompletedTask; };
            clock.Advance(TimeSpan.FromHours(4));
            reads.ShouldBe(0, "the pending timer must have been cancelled");
            (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}")).GetProperty("iterations").GetArrayLength().ShouldBe(2);
        }
        finally
        {
            factory.Host.BeforeGetPullRequest = null;
            factory.Host.PostingLogin = null;
            factory.Host.ContainsPullRequest = null;
            await rules.WriteRuleAsync(ReviewTriggerScope.Repo, DefaultIdentity.Key, null, "ops", clock.GetUtcNow(), default);
        }
    }

    [Test]
    public async Task Bot_review_request_checks_sender_and_target_and_obeys_same_head_setting()
    {
        const int number = 25603;
        using var client = factory.CreateClient();
        var pr = PrepareRequest(number);
        var services = factory.Services;
        var snapshot = services.GetRequiredService<ReviewTriggerSnapshot>();
        var dispatcher = services.GetRequiredService<ReviewTriggerDispatcher>();
        await using var scope = services.CreateAsyncScope();
        var rules = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        var at = DateTime.UtcNow;
        try
        {
            await rules.WriteRuleAsync(ReviewTriggerScope.Repo, DefaultIdentity.Key, new() { Start = ReviewStartMode.Command },
                "ops", DateTimeOffset.UtcNow, default);
            snapshot.Identify(new ReviewPollingRepo { Repo = Repo }, DefaultIdentity.Key);
            await snapshot.ReloadAsync(default);
            pr.AuthorAssociation = "OWNER";
            (await SendAsync(dispatcher, RequestEvent(number, "lee", "someone", "other", at))).ShouldBeFalse();
            (await SendAsync(dispatcher, RequestEvent(number, "lee", "robot", "removed", at, "review_request_removed"))).ShouldBeFalse();
            pr.Read(p => p.ConversationReplies.ToList()).ShouldBeEmpty();
            (await SendAsync(dispatcher, RequestEvent(number, "mallory", "robot", "denied", at))).ShouldBeTrue();
            pr.Read(p => p.ConversationReplies.Single()).ShouldStartWith("Not reviewed: write access to the repository is required");
            (await RunsByPrAsync(client, number)).ShouldBeEmpty();

            (await SendAsync(dispatcher, RequestEvent(number, "lee", "robot", "start", at.AddSeconds(1)))).ShouldBeTrue();
            var id = (await RunsByPrAsync(client, number))[number];
            var run = await WaitForAsync(client, id, "AwaitingFixes", 1);
            Iteration(run, 1).GetProperty("trigger").GetString()!.ShouldContain("lee");
            pr.Read(p => p.Reviews.Last().Body).ShouldContain("requested by lee via Re-request review");
            var again = RequestEvent(number, "lee", "robot", "again", at.AddSeconds(2));
            (await SendAsync(dispatcher, again)).ShouldBeTrue();
            await SendAsync(dispatcher, again with { DeliveryId = "again-duplicate" });
            pr.Read(p => p.ConversationReplies.Last()).ShouldStartWith($"Already reviewed at {HeadSha}; nothing new to review");
            pr.Read(p => p.ConversationReplies.Count).ShouldBe(2);
            (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}")).GetProperty("iterations").GetArrayLength().ShouldBe(1);

            // GitHub #307: reRequest is a trigger rule field, so the database changes it live.
            await rules.WriteRuleAsync(ReviewTriggerScope.Repo, DefaultIdentity.Key,
                new() { Start = ReviewStartMode.Command, ReRequest = ReviewReRequestModes.Rerun }, "ops", DateTimeOffset.UtcNow, default);
            await snapshot.ReloadAsync(default);
            (await SendAsync(dispatcher, RequestEvent(number, "lee", "robot", "rerun", at.AddSeconds(3)))).ShouldBeTrue();
            var rerun = await WaitForAsync(client, id, "AwaitingFixes", 2);
            Iteration(rerun, 2).GetProperty("headSha").GetString().ShouldBe(HeadSha);
            pr.Read(p => p.ConversationReplies.Count).ShouldBe(2);
            pr.Read(p => p.Reactions.ToList()).ShouldBeEmpty();
        }
        finally
        {
            factory.Host.PostingLogin = null;
            factory.Host.ContainsPullRequest = null;
            await rules.WriteRuleAsync(ReviewTriggerScope.Repo, DefaultIdentity.Key, null, "ops", DateTimeOffset.UtcNow, default);
            await snapshot.ReloadAsync(default);
        }
    }

    /// <summary>GitHub #397: an unenrolled repo whose team locks start on: only reviewRequests: off keeps the team's requests out.</summary>
    [Test]
    public async Task A_repo_that_turns_team_requests_off_gets_no_run_and_no_reply_from_them()
    {
        const int number = 25621;
        using var client = factory.CreateClient();
        var pr = PrepareRequest(number);
        var at = DateTime.UtcNow;
        await using var world = await TeamRequestWorldAsync(enrolled: false,
            new() { Start = ReviewStartMode.Off, Updates = ReviewUpdateMode.Off, ReviewRequests = ReviewRequestModes.Off });

        // dana has no write access, which must not draw a reply either.
        (await SendAsync(world.Dispatcher, TeamRequestEvent(number, "dana", "codeowners", at))).ShouldBeTrue();
        (await SendAsync(world.Dispatcher, TeamRequestEvent(number, "lee", "by-hand", at.AddMinutes(5)))).ShouldBeTrue();
        (await RunsByPrAsync(client, number)).ShouldBeEmpty();
        pr.Read(p => p.ConversationReplies.ToList()).ShouldBeEmpty();
        pr.Read(p => p.Reactions.ToList()).ShouldBeEmpty();
        var decisions = await world.Rules.DecisionsAsync(ReviewRunScope.Instance, DefaultIdentity.Key, number, null, 10, default);
        var decision = decisions.ShouldHaveSingleItem("the store folds one head's equal results");
        (decision.Result, decision.DecidingScope).ShouldBe(("Ignore", "Repo"));
        decision.Reason.ShouldStartWith("Team review requests are off");

        var requests = (await ExplainAsync(client, number)).GetProperty("requests");
        requests.GetProperty("teamRequest").GetProperty("result").GetString().ShouldBe("Ignore");
        requests.GetProperty("teamRequest").GetProperty("decidingRule").GetProperty("scope").GetString().ShouldBe("Repo");
        requests.GetProperty("mention").GetProperty("result").GetString().ShouldBe("StartRun");
        requests.GetProperty("startLock").GetString().ShouldBe(
            $"start is locked by the team rule {TeamName}; the repo rule's start: off is ignored");

        // One spelling, and never on the PR author's own rule, which would undo the repo's.
        foreach (var (rule, settings) in new (string, object)[]
            { ("org/acme", new { reviewRequests = "maybe" }), ("org/acme", new { reviewRequestSource = "bot" }), ("user/dana", new { reviewRequests = "on" }) })
        {
            using var refused = await client.PutAsJsonAsync($"/api/review-triggers/rules/{rule}", settings);
            refused.StatusCode.ShouldBe(System.Net.HttpStatusCode.BadRequest, rule);
        }

        // Without the opt-out the same request starts a review, although the repo is unenrolled and says start: off.
        await world.RepoRuleAsync(new() { Start = ReviewStartMode.Off, Updates = ReviewUpdateMode.Off });
        (await ExplainAsync(client, number)).GetProperty("requests").GetProperty("teamRequest").GetProperty("result").GetString().ShouldBe("StartRun");
        (await SendAsync(world.Dispatcher, TeamRequestEvent(number, "lee", "counts", at.AddMinutes(6)))).ShouldBeTrue();
        await WaitForAsync(client, (await RunsByPrAsync(client, number))[number], "AwaitingFixes", 1);
    }

    /// <summary>GitHub #397: a refusal is a comment on every PR when CODEOWNERS makes the request, so only a person who named the bot gets it.</summary>
    [Test]
    public async Task A_start_that_is_off_answers_a_request_for_the_bot_but_not_a_team_request()
    {
        const int number = 25622;
        using var client = factory.CreateClient();
        var pr = PrepareRequest(number);
        var at = DateTime.UtcNow;
        await using var world = await TeamRequestWorldAsync(enrolled: true, new() { Start = ReviewStartMode.Off }, lockStart: false);

        (await SendAsync(world.Dispatcher, TeamRequestEvent(number, "lee", "off-team", at))).ShouldBeTrue();
        pr.Read(p => p.ConversationReplies.ToList()).ShouldBeEmpty();
        (await SendAsync(world.Dispatcher, RequestEvent(number, "lee", "robot", "off-bot", at.AddSeconds(1)))).ShouldBeTrue();
        pr.Read(p => p.ConversationReplies.Single()).ShouldStartWith("Not reviewed: start is off");
        (await RunsByPrAsync(client, number)).ShouldBeEmpty();
    }

    /// <summary>GitHub #397: with reviewRequestSource: manual, what GitHub requests from CODEOWNERS at open or ready time does not count.</summary>
    [Test]
    [Arguments(25623, false)]
    [Arguments(25624, true)]
    public async Task A_manual_source_ignores_codeowners_requests_and_starts_on_one_a_person_adds(int number, bool ready)
    {
        using var client = factory.CreateClient();
        var pr = PrepareRequest(number);
        var opened = DateTime.UtcNow.AddMinutes(-30);
        pr.CreatedAt = ready ? opened.AddDays(-1) : opened;
        if (ready)
            pr.ReadyForReview = [new("lee", opened)];
        var capabilities = factory.Host.Capabilities;
        factory.Host.Capabilities = capabilities with { CanReadFiles = true };
        // A base of its own, so no other test's cached CODEOWNERS answers.
        pr.BaseSha = pr.BaseTip = pr.MergeBase = number.ToString("x40");
        factory.Host.FileContents[(pr.BaseSha, ".github/CODEOWNERS")] = $"* @{TeamName}";
        try
        {
            await using var world = await TeamRequestWorldAsync(enrolled: true, new() { ReviewRequestSource = ReviewRequestSources.Manual });
            (await SendAsync(world.Dispatcher, TeamRequestEvent(number, ready ? "lee" : "dana", "automatic", opened.AddSeconds(2)))).ShouldBeTrue();
            (await RunsByPrAsync(client, number)).ShouldBeEmpty();
            pr.Read(p => p.ConversationReplies.ToList()).ShouldBeEmpty();
            var requests = (await ExplainAsync(client, number)).GetProperty("requests");
            requests.GetProperty("codeOwnersRequest").GetProperty("result").GetString().ShouldBe("Ignore");
            requests.GetProperty("teamRequest").GetProperty("result").GetString().ShouldBe("StartRun");
            requests.TryGetProperty("startLock", out var startLock).ShouldBe(startLock.ValueKind == JsonValueKind.Null);

            (await SendAsync(world.Dispatcher, TeamRequestEvent(number, "lee", "by-hand", opened.AddMinutes(10)))).ShouldBeTrue();
            await WaitForAsync(client, (await RunsByPrAsync(client, number))[number], "AwaitingFixes", 1);
        }
        finally
        {
            factory.Host.Capabilities = capabilities;
        }
    }

    /// <summary>GitHub #397: polling takes the newest request; one the rules ignore must not hide the person who asked just before.</summary>
    [Test]
    [Arguments(25625, false)]
    [Arguments(25626, true)]
    public async Task Polling_skips_an_ignored_team_request_and_handles_the_bot_request_before_it(int number, bool onlyTeam)
    {
        using var client = factory.CreateClient();
        var pr = PrepareRequest(number);
        await using var world = await TeamRequestWorldAsync(enrolled: true,
            new() { Start = ReviewStartMode.Command, ReviewRequests = ReviewRequestModes.Off }, lockStart: false);
        var services = factory.Services;
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var poller = new ReviewPoller(services.GetRequiredService<IServiceScopeFactory>(), new ReviewPollingState(),
            services.GetRequiredService<IOptions<ReviewPollingSettings>>(), clock, NullLogger<ReviewPoller>.Instance,
            policy: services.GetRequiredService<ReviewTriggerSnapshot>());
        var at = clock.GetUtcNow().UtcDateTime;
        var team = new CodeHostReviewTarget(null, TeamName.Split('/')[1]);
        pr.RequestedReviewers = onlyTeam ? [team] : [new("robot"), team];
        pr.ReviewRequests = onlyTeam ? [new(team, "dana", at)] : [new(new("robot"), "lee", at), new(team, "dana", at.AddSeconds(2))];

        (await PassAsync(poller)).CommandsHandled.ShouldBe(onlyTeam ? 0 : 1);
        (await PassAsync(poller)).CommandsHandled.ShouldBe(0);
        (await RunsByPrAsync(client, number)).Count.ShouldBe(onlyTeam ? 0 : 1);
        pr.Read(p => p.ConversationReplies.ToList()).ShouldBeEmpty();
        if (!onlyTeam)
            await WaitForAsync(client, (await RunsByPrAsync(client, number))[number], "AwaitingFixes", 1);
    }

    /// <summary>GitHub #397: inside the opening minute, only the author's request for an owner of the files is GitHub's own.</summary>
    [Test]
    [Arguments(25627, "someone else asks", false)]
    [Arguments(25628, "the team owns other files", false)]
    [Arguments(25629, "no CODEOWNERS", false)]
    [Arguments(25630, "CODEOWNERS is unreadable", true)]
    [Arguments(25631, "the author asks for an owner", true)]
    public async Task A_manual_source_tells_githubs_requests_from_a_persons_at_opening(int number, string when, bool ignored)
    {
        using var client = factory.CreateClient();
        var pr = PrepareRequest(number);
        var opened = DateTime.UtcNow.AddMinutes(-30);
        pr.CreatedAt = opened;
        var (capabilities, readFailure, missing) = (factory.Host.Capabilities, factory.Host.ReadFailure, factory.Host.MissingFilesReadAsNull);
        factory.Host.Capabilities = capabilities with { CanReadFiles = true };
        factory.Host.MissingFilesReadAsNull = true;
        pr.BaseSha = pr.BaseTip = pr.MergeBase = number.ToString("x40");
        if (when != "no CODEOWNERS")
            factory.Host.FileContents[(pr.BaseSha, ".github/CODEOWNERS")] = when == "the team owns other files" ? $"nowhere/ @{TeamName}" : $"* @{TeamName}";
        if (when == "CODEOWNERS is unreadable")
            factory.Host.ReadFailure = path => ReviewCodeOwners.Locations.Contains(path) ? new CodeHostException(CodeHostFailureKind.Unavailable, "503") : null;
        try
        {
            await using var world = await TeamRequestWorldAsync(enrolled: true, new() { ReviewRequestSource = ReviewRequestSources.Manual });
            var actor = when == "someone else asks" ? "lee" : "dana";
            (await SendAsync(world.Dispatcher, TeamRequestEvent(number, actor, "opening", opened.AddSeconds(2)))).ShouldBeTrue();
            // A request that counts gets past the filter: lee's starts a review, and dana hears that write access is missing.
            (await RunsByPrAsync(client, number)).Count.ShouldBe(!ignored && actor == "lee" ? 1 : 0);
            pr.Read(p => p.ConversationReplies.Count).ShouldBe(!ignored && actor == "dana" ? 1 : 0);
            if (!ignored && actor == "lee")
                await WaitForAsync(client, (await RunsByPrAsync(client, number))[number], "AwaitingFixes", 1);
        }
        finally
        {
            (factory.Host.Capabilities, factory.Host.ReadFailure, factory.Host.MissingFilesReadAsNull) = (capabilities, readFailure, missing);
        }
    }

    /// <summary>GitHub #397: explain still answers when the code host refuses the team membership it now also looks up.</summary>
    [Test]
    public async Task Explain_answers_when_team_membership_cannot_be_read()
    {
        const int number = 25632;
        using var client = factory.CreateClient();
        PrepareRequest(number);
        var (capabilities, membership) = (factory.Host.Capabilities, factory.Host.TeamMembership);
        await using var world = await TeamRequestWorldAsync(enrolled: true, new(), lockStart: false);
        await world.Rules.WriteRuleAsync(ReviewTriggerScope.Instance, "default", new() { ReviewRequestTeams = [TeamName] },
            "ops", DateTimeOffset.UtcNow, default);
        await world.RepoRuleAsync(new());
        factory.Host.Capabilities = capabilities with { CanReadTeamMembership = true };
        factory.Host.TeamMembership = (_, _, _) => throw new CodeHostException(CodeHostFailureKind.Rejected, "403 needs read:org", 403);
        try
        {
            var explained = await ExplainAsync(client, number);
            explained.GetProperty("result").GetString().ShouldBe("StartRun");
            explained.GetProperty("requests").GetProperty("teamRequest").GetProperty("reason").GetString()!.ShouldStartWith("Could not check whether");
        }
        finally
        {
            (factory.Host.Capabilities, factory.Host.TeamMembership) = (capabilities, membership);
        }
    }

    private static readonly string TeamName = $"{Repo.Split('/')[0]}/reviewers";

    private sealed class TeamRequestWorld(AsyncServiceScope scope, ReviewTriggerSnapshot snapshot, ReviewTriggerDispatcher dispatcher,
        IReviewTriggerStore rules, ScriptedCodeHost host) : IAsyncDisposable
    {
        public ReviewTriggerDispatcher Dispatcher => dispatcher;
        public IReviewTriggerStore Rules => rules;

        public async Task RepoRuleAsync(ReviewTriggerRuleSettings? settings)
        {
            await rules.WriteRuleAsync(ReviewTriggerScope.Repo, DefaultIdentity.Key, settings, "ops", DateTimeOffset.UtcNow, default);
            await snapshot.ReloadAsync(default);
        }

        public Task EnrollAsync(bool enrolled) =>
            rules.SetEnrollmentAsync(Row(enrolled), default);

        public Task LayerTeamAsync(string? team) => rules.SetLayerTeamAsync(Row(true), team, "ops", default);

        private static ReviewTriggerRepository Row(bool enrolled) =>
            new(ReviewHost.GitHub, DefaultIdentity.Key, Repo, Repo.Split('/')[0], enrolled, "ops", DateTimeOffset.UtcNow);

        public async ValueTask DisposeAsync()
        {
            host.PostingLogin = null;
            host.ContainsPullRequest = null;
            await rules.WriteRuleAsync(ReviewTriggerScope.Instance, "default", null, "ops", DateTimeOffset.UtcNow, default);
            await rules.WriteRuleAsync(ReviewTriggerScope.Team, TeamName, null, "ops", DateTimeOffset.UtcNow, default);
            await LayerTeamAsync(null);
            // Clear enrolled, enrolled_by and enrolled_at. A leftover enrolled row stays on the
            // shared poller list, and a leftover enrolled_by still counts as enrollment.
            await rules.SetEnrollmentAsync(
                new(ReviewHost.GitHub, DefaultIdentity.Key, Repo, Repo.Split('/')[0], false), default);
            await RepoRuleAsync(null);
            await scope.DisposeAsync();
        }
    }

    /// <summary>The team is listed without membership and is the repo's layer team, whose rule may lock <c>start</c> on.</summary>
    private async Task<TeamRequestWorld> TeamRequestWorldAsync(bool enrolled, ReviewTriggerRuleSettings repo, bool lockStart = true)
    {
        var services = factory.Services;
        var scope = services.CreateAsyncScope();
        var rules = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        var snapshot = services.GetRequiredService<ReviewTriggerSnapshot>();
        snapshot.Identify(new ReviewPollingRepo { Repo = Repo }, DefaultIdentity.Key);
        var world = new TeamRequestWorld(scope, snapshot, services.GetRequiredService<ReviewTriggerDispatcher>(), rules, factory.Host);
        await rules.WriteRuleAsync(ReviewTriggerScope.Instance, "default", new()
        {
            ReviewRequestTeams = [TeamName], ReviewRequestTeamsMembership = ReviewRequestTeamsMembershipModes.NotRequired,
        }, "ops", DateTimeOffset.UtcNow, default);
        if (lockStart)
            await rules.WriteRuleAsync(ReviewTriggerScope.Team, TeamName, new() { Start = ReviewStartMode.Auto, LockedFields = ["start"] },
                "ops", DateTimeOffset.UtcNow, default);
        await world.EnrollAsync(enrolled);
        await world.LayerTeamAsync(TeamName);
        await world.RepoRuleAsync(repo);
        return world;
    }

    private static async Task<JsonElement> ExplainAsync(HttpClient client, int number)
    {
        using var response = await client.PostAsJsonAsync("/api/review-triggers/explain", new { repo = Repo, pr = number });
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static ReviewWebhookEvent TeamRequestEvent(int number, string actor, string delivery, DateTime at) =>
        new("pull_request", "review_requested", JsonSerializer.SerializeToElement(new
        {
            action = "review_requested", number, repository = new { id = DefaultIdentity.Id, full_name = Repo },
            sender = new { login = actor, type = "User" }, requested_team = new { slug = TeamName.Split('/')[1] },
            pull_request = new { number, state = "open", head = new { sha = HeadSha }, updated_at = at, author_association = "OWNER" },
        }), $"{delivery}-{number}", false);

    private ScriptedPr PrepareRequest(int number)
    {
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate == number;
        factory.Host.PostingLogin = _ => "robot";
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.7).Yes("applies_seed_0007", 0.1);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."));
        return factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
    }

    private static ReviewWebhookEvent RequestEvent(int number, string actor, string reviewer, string delivery, DateTime at,
        string action = "review_requested", string? head = null) =>
        new("pull_request", action, JsonSerializer.SerializeToElement(new
        {
            action, number, repository = new { id = DefaultIdentity.Id, full_name = Repo },
            sender = new { login = actor, type = "User" }, requested_reviewer = new { login = reviewer },
            pull_request = new { number, state = "open", head = new { sha = head ?? HeadSha }, updated_at = at, author_association = "OWNER" },
        }), delivery, false);

    private static Task<bool> SendAsync(ReviewTriggerDispatcher dispatcher, ReviewWebhookEvent evt) =>
        dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt);
}

using System.Text.Json.Nodes;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Chasers;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Configuration;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #284: the review chasers' rules: typed schedules (days, times, a time zone), the team digest's settings over the org and team
/// layers, which runs each digest lists (as a review list query, so its link opens the same list), the lines and the message.
/// </summary>
[Category("Unit")]
public sealed class ReviewChasersTests
{
    /// <summary>A Wednesday.</summary>
    private static readonly DateTime Now = new(2026, 12, 16, 9, 40, 0, DateTimeKind.Utc);

    private const string Base = "https://antiphon.test";

    [Test]
    public void GH304_personal_teams_require_org_and_slug_and_leave_team_opt_in_independent()
    {
        var policy = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Review:Policy:Chasers:Personal:Teams:0"] = "@Acme/payments",
            ["Review:Policy:Chasers:Personal:Teams:1"] = "infra",
        }).Build().GetSection("Review:Policy").Get<ReviewPolicySettings>()!;
        ReviewPolicySettingsValidator.Problems(policy).ShouldBe(
            ["Review:Policy:Chasers:Personal:Teams: 'infra' is not a team (org/team)."]);

        var chasers = policy.Chasers!;
        ReviewChasers.ForTeam(chasers, "acme/other", null, null).Enabled.ShouldBeTrue();
        chasers.Team = new ReviewChaserSettings { Enabled = false };
        ReviewChasers.ForTeam(chasers, "acme/payments", null, JsonNode.Parse("""{ "team": { "channel": "slack:CPAY" } }"""))
            .Enabled.ShouldBeFalse();
        ReviewChasers.ForTeam(chasers, "acme/payments", null, JsonNode.Parse("""{ "team": { "enabled": true } }"""))
            .Enabled.ShouldBeTrue();
    }

    [Test]
    public void Days_times_and_the_problems_of_a_chaser_policy()
    {
        int Days(string text) => ReviewChasers.TryDays(text, out var mask) ? mask : -1;
        Days("Mon-Fri").ShouldBe(0b011_1110);
        Days("Daily").ShouldBe(0b111_1111);
        Days("Fri-Mon").ShouldBe(1 << 5 | 1 << 6 | 1 << 0 | 1 << 1, "a range wraps over the weekend");
        Days("Mon,Wed,Fri").ShouldBe(1 << 1 | 1 << 3 | 1 << 5);
        Days("weekends").ShouldBe(1 << 0 | 1 << 6);
        Days("Funday").ShouldBe(-1);

        var problems = ReviewChasers.Problems("Review:Policy:Chasers", new ReviewChasersSettings
        {
            Team = new ReviewChaserSettings
            {
                Times = ["09:30", "9.30"], Days = "Funday", TimeZone = "Mars/Olympus_Mons", Channel = "#team-reviews",
                Channels = new() { ["payments"] = "slack:C1" }, MaxLines = 0,
            },
            Personal = new ReviewChaserSettings { MinWaitHours = -1, RepeatAfterHours = 1000 },
        }).ToList();

        problems.ShouldBe(
        [
            "Review:Policy:Chasers:Team:Times: '9.30' is not a time of day (HH:mm, for example 09:30).",
            "Review:Policy:Chasers:Team:Days: 'Funday' is not a set of days (Mon-Fri, Daily, or names such as Mon,Wed,Fri).",
            "Review:Policy:Chasers:Team:TimeZone: 'Mars/Olympus_Mons' is not a known time zone (an IANA name such as Europe/London).",
            "Review:Policy:Chasers:Team:Channel: '#team-reviews' is not provider:conversationId (for example slack:C0123ABC).",
            "Review:Policy:Chasers:Team:Channels: 'payments' is not a team (org/team).",
            "Review:Policy:Chasers:Team:MaxLines: 0 is outside 1 to 50.",
            "Review:Policy:Chasers:Personal:MinWaitHours: -1 is outside 0 to 720.",
            "Review:Policy:Chasers:Personal:RepeatAfterHours: 1000 is outside 0 to 720.",
        ]);
        ReviewChasers.Problems("Review:Policy:Chasers", null).ShouldBeEmpty();
    }

    [Test]
    public void The_latest_and_next_slot_follow_the_days_the_times_and_the_time_zone()
    {
        var config = ReviewChasers.ForPersonal(new ReviewChasersSettings
        {
            Personal = new ReviewChaserSettings { Times = ["15:00", "09:30"], Days = "Mon-Fri" },
        });
        var london = ScheduleRecurrence.RequireTimeZone("Europe/London");
        ReviewChasers.LatestSlot(config, london, Now).ShouldBe(new DateTime(2026, 12, 16, 9, 30, 0, DateTimeKind.Utc));
        ReviewChasers.NextSlot(config, london, Now).ShouldBe(new DateTime(2026, 12, 16, 15, 0, 0, DateTimeKind.Utc));

        var saturday = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        ReviewChasers.LatestSlot(config, london, saturday).ShouldBe(new DateTime(2026, 12, 18, 15, 0, 0, DateTimeKind.Utc), "Friday's afternoon slot");
        ReviewChasers.NextSlot(config, london, saturday).ShouldBe(new DateTime(2026, 12, 21, 9, 30, 0, DateTimeKind.Utc), "Monday morning");

        var newYork = ScheduleRecurrence.RequireTimeZone("America/New_York");
        ReviewChasers.LatestSlot(config, newYork, Now).ShouldBe(new DateTime(2026, 12, 15, 20, 0, 0, DateTimeKind.Utc), "15:00 EST yesterday");
        ReviewChasers.NextSlot(config, newYork, Now).ShouldBe(new DateTime(2026, 12, 16, 14, 30, 0, DateTimeKind.Utc), "09:30 EST today");
    }

    [Test]
    public void A_team_layer_sets_its_own_channel_and_schedule_and_an_org_layer_can_turn_the_team_digest_off()
    {
        var instance = new ReviewChasersSettings
        {
            Team = new ReviewChaserSettings { Channel = "slack:CALL", Channels = new() { ["@acme/payments"] = "slack:CPAY" }, MinWaitHours = 6 },
        };
        ReviewChasers.ForTeam(instance, "acme/payments", null, null).Channel.ShouldBe("slack:CPAY");
        ReviewChasers.ForTeam(instance, "acme/infra", null, null).Channel.ShouldBe("slack:CALL");

        var layered = ReviewChasers.ForTeam(instance, "acme/payments", null,
            JsonNode.Parse("""{ "team": { "channel": "teams:19:pay@thread", "times": ["10:00"], "timeZone": "America/New_York" } }"""));
        (layered.Channel, layered.Times.Single(), layered.TimeZone, layered.MinWaitHours)
            .ShouldBe(("teams:19:pay@thread", new TimeOnly(10, 0), "America/New_York", 6d), "the team layer's channel wins over the instance's entry");
        ReviewChasers.ForTeam(instance, "acme/payments", JsonNode.Parse("""{ "team": { "off": true } }"""), null).Enabled.ShouldBeFalse();

        var defaults = ReviewChasers.ForTeam(null, "acme/x", null, null);
        (defaults.Enabled, defaults.Times.Single(), defaults.Days, defaults.TimeZone, defaults.Channel, defaults.MinWaitHours, defaults.MaxLines,
                defaults.QuietWhenEmpty, defaults.RepeatAfterHours)
            .ShouldBe((true, new TimeOnly(9, 30), 0b011_1110, "UTC", (string?)null, 4d, 10, true, 20d));
        ReviewChasers.ForPersonal(null).MinWaitHours.ShouldBe(2);
    }

    /// <summary>
    /// GitHub #302: the bundle layers join the stored ones, widest first (stored org, org bundle, stored team, team bundle): a later key
    /// wins, and only a team layer's channel beats the instance's entry for the team.
    /// </summary>
    [Test]
    public void GH302_org_and_team_bundles_are_read_after_the_stored_layer_at_their_scope()
    {
        var instance = new ReviewChasersSettings { Team = new ReviewChaserSettings { Channels = new() { ["acme/payments"] = "slack:CPAY" } } };
        var storedOrg = JsonNode.Parse("""{ "team": { "times": ["08:00"], "minWaitHours": 2 } }""");
        var orgBundle = JsonNode.Parse("""{ "team": { "times": ["11:00"], "channel": "slack:CORG" } }""");
        var storedTeam = JsonNode.Parse("""{ "team": { "timeZone": "Europe/Warsaw" } }""");
        var teamBundle = JsonNode.Parse("""{ "team": { "timeZone": "Europe/London", "channel": "slack:CBUNDLE" } }""");

        var config = ReviewChasers.ForTeamLayers(instance, "acme/payments", [storedOrg, orgBundle], [storedTeam, teamBundle]);
        (config.Times.Single(), config.MinWaitHours, config.TimeZone, config.Channel)
            .ShouldBe((new TimeOnly(11, 0), 2d, "Europe/London", "slack:CBUNDLE"));

        ReviewChasers.ForTeamLayers(instance, "acme/payments", [storedOrg, orgBundle], [storedTeam, null]).Channel
            .ShouldBe("slack:CPAY", "an org layer's channel is a default; the instance's entry for the team beats it");
        ReviewChasers.ForTeamLayers(null, "acme/x", [null, JsonNode.Parse("""{ "team": { "off": true } }""")], [null, null]).Enabled
            .ShouldBeFalse("the org bundle can opt its org out");
    }

    /// <summary>
    /// GitHub #304 follow-up: the preview names the key that switched a team digest (the last layer that sets enabled or off, else the
    /// instance's Team:Enabled, else what turned chasers on), and an org or team layer's chasers.personal switches its members' personal
    /// digest: within a team the narrowest layer wins, across a person's teams on wins, and without one the instance decides.
    /// </summary>
    [Test]
    public void C304_layers_switch_the_personal_digest_for_their_members_and_the_preview_names_the_key_that_switched_a_team()
    {
        static ReviewChasers.Source S(string name, string? json) => new(name, json is null ? null : JsonNode.Parse(json));
        var instance = new ReviewChasersSettings { Team = new ReviewChaserSettings { Enabled = false } };
        ReviewChasers.TeamSwitchedBy(instance, [S("the org layer acme", """{ "team": { "off": true } }"""),
                S("the team layer acme/a", """{ "team": { "times": ["08:00"], "enabled": true } }""")])
            .ShouldBe("the team layer acme/a sets chasers.team.enabled: true");
        ReviewChasers.TeamSwitchedBy(instance, [S("the org layer acme", """{ "team": { "times": ["08:00"] } }""")])
            .ShouldBe("Review:Policy:Chasers:Team:Enabled is false");
        ReviewChasers.TeamSwitchedBy(new ReviewChasersSettings(), [S("the org layer acme", """{ "team": { "off": true } }""")])
            .ShouldBe("the org layer acme sets chasers.team.off: true");
        ReviewChasers.TeamSwitchedBy(new ReviewChasersSettings(), []).ShouldStartWith("Review:Policy:Chasers is set, which turns the team digest on for every team");
        ReviewChasers.TeamSwitchedBy(null, [S("the org layer acme", null), S("the team layer acme/a", """{ "team": { "times": ["08:00"] } }""")])
            .ShouldBe("the team layer acme/a sets chasers, which turns this team's digest on");

        (string, IReadOnlyList<ReviewChasers.Source>) Team(string team, string? org, string? own) =>
            (team, [S("the org layer acme", org), S($"the team layer {team}", own)]);
        var on = ReviewChasers.PersonalFor(null, null, [Team("acme/a", null, """{ "personal": { "enabled": true } }""")]);
        (on.On, on.Because).ShouldBe((true, "the team layer acme/a sets chasers.personal.enabled: true for its members (acme/a)"));
        ReviewChasers.PersonalFor(null, null, [Team("acme/a", """{ "personal": { "enabled": true } }""", """{ "personal": { "off": true } }""")])
            .ShouldBe(new ReviewChasers.PersonalVerdict(false, "the team layer acme/a sets chasers.personal.off: true for its members (acme/a)"),
                "the team's own layer beats its org's");
        ReviewChasers.PersonalFor(new ReviewChasersSettings(), null, [
                Team("acme/b", null, """{ "personal": { "enabled": false } }"""), Team("acme/c", null, """{ "personal": { "enabled": true } }""")])
            .On.ShouldBeTrue("one team that turns it on is enough");
        ReviewChasers.PersonalFor(new ReviewChasersSettings(), null, [Team("acme/b", null, """{ "personal": { "enabled": false } }""")])
            .On.ShouldBeFalse("a layer turns the instance's default off for its members");
        ReviewChasers.PersonalFor(new ReviewChasersSettings(), false, [Team("acme/a", null, """{ "team": { "enabled": true } }""")]).Because
            .ShouldContain("Personal:Teams");
        ReviewChasers.PersonalFor(new ReviewChasersSettings(), true, []).Because.ShouldContain("Personal:Teams lists one of your teams");
        ReviewChasers.PersonalFor(new ReviewChasersSettings { Personal = new ReviewChaserSettings { Enabled = false } }, null, []).On.ShouldBeFalse();
        ReviewChasers.PersonalFor(null, null, []).Because.ShouldStartWith("Chasers are off: Review:Policy:Chasers is not set");
        ReviewChasers.SetsTeam(JsonNode.Parse("""{ "personal": { "enabled": true } }""")).ShouldBeFalse("switching members leaves the team digest alone");
        ReviewChasers.SetsTeam(JsonNode.Parse("""{ "personal": {}, "team": {} }""")).ShouldBeTrue();
        ReviewChasers.SetsTeam(JsonNode.Parse("{}")).ShouldBeTrue("an empty chasers object still turns the team digest on, as before");
    }

    [Test]
    public void The_team_digest_lists_the_teams_clean_prs_waiting_at_a_gate_oldest_first_with_a_link_to_the_same_list()
    {
        var config = ReviewChasers.ForTeam(new ReviewChasersSettings
        {
            Team = new ReviewChaserSettings { ExcludeAuthors = ["svc-*"], MaxLines = 2, MentionOwners = true },
        }, "acme/payments", null, null);
        var approval = Run(1, "Add the ledger", "dana", ReviewRunStatus.AtGate, Now.AddDays(-3), clean: true,
            gate: Gate(ReviewGateKind.ApprovalGate, Now.AddDays(-2)) with { ReasonDetails = [new ReviewGateReason("text", "touches the payments API")] },
            users: ["@lee"]);
        var merge = Run(2, "Rename the fields", "erin", ReviewRunStatus.AtGate, Now.AddHours(-6), clean: true, gate: Gate(ReviewGateKind.MergeGate, Now.AddHours(-5)));
        var awaitingMerge = Run(3, "Bump the client", "erin", ReviewRunStatus.AwaitingMerge, Now.AddHours(-30), clean: true);
        var tooRecent = Run(4, "Fresh", "dana", ReviewRunStatus.AtGate, Now.AddHours(-1), clean: true, gate: Gate(ReviewGateKind.ApprovalGate, Now.AddHours(-1)));
        var blocked = Run(5, "Has a blocker", "dana", ReviewRunStatus.AtGate, Now.AddDays(-4), clean: false, gate: Gate(ReviewGateKind.ApprovalGate, Now.AddDays(-4)));
        var running = Run(6, "CI running", "dana", ReviewRunStatus.AwaitingChecks, Now.AddDays(-4), clean: false);
        var otherTeam = Run(7, "Not ours", "dana", ReviewRunStatus.AtGate, Now.AddDays(-4), clean: true, gate: Gate(ReviewGateKind.ApprovalGate, Now.AddDays(-4)),
            team: "@acme/infra");
        var bot = Run(8, "Dependency bump", "svc-dependency-bot", ReviewRunStatus.AtGate, Now.AddDays(-4), clean: true,
            gate: Gate(ReviewGateKind.ApprovalGate, Now.AddDays(-4)));

        var query = ReviewChasers.TeamQuery("acme/payments", config);
        query.ShouldBe("owner:@acme/payments clean:true (gate:approval,human-review,merge OR status:awaiting-merge) -author:svc-*");
        var matching = new[] { approval, merge, awaitingMerge, tooRecent, blocked, running, otherTeam, bot }
            .Where(run => ReviewRunQuery.Parse(query).Matches(run, ReviewQueryContext.Empty(Now))).ToList();
        matching.ShouldBe([approval, merge, awaitingMerge, tooRecent]);

        var digest = ReviewChasers.Render(ReviewChasers.TeamKind, "acme/payments", ReviewChasers.TeamItems(matching, "acme/payments", config, Now, Base),
            config, query, Now, Base);

        digest.Items.Select(i => i.PrNumber).ShouldBe([1, 3, 2], "oldest wait first; #4 has waited under MinWaitHours (4)");
        digest.Text.ShouldBe($"""
            **Review chaser for acme/payments: 3 PRs ready, waiting for an approval or a merge** (oldest first)
            - acme/api#1 · Add the ledger · waiting 2d · needs @acme/payments approval (touches the payments API) · cc @lee · [run]({Base}/reviews/{approval.Id})
            - acme/api#3 · Bump the client · waiting 1d · approved, waiting for the merge · [run]({Base}/reviews/{awaitingMerge.Id})
            +1 more
            All of them: {Base}/reviews?q={Uri.EscapeDataString(query)}
            """.ReplaceLineEndings("\n"));
        digest.Link.ShouldBe($"{Base}/reviews?q={Uri.EscapeDataString(query)}");
    }

    [Test]
    public void The_personal_digest_lists_what_each_pr_needs_from_its_author_and_its_hash_follows_the_list()
    {
        var config = ReviewChasers.ForPersonal(new ReviewChasersSettings());
        var fixes = Run(11, "Fix the retry", "dana", ReviewRunStatus.AwaitingFixes, Now.AddDays(-2), clean: false, waiting: ReviewWaitingOn.Author,
            blockers: 1, majors: 1);
        var red = Run(12, "Red CI", "dana", ReviewRunStatus.AwaitingChecks, Now.AddHours(-30), clean: false, waiting: ReviewWaitingOn.Author,
            checks: new ReviewRunChecksDto("h", "failed", 1, 2, "CI: 1/2 passed, lint failed", Now, [new("lint", "failed", null), new("build", "passed", null)]));
        var merge = Run(13, "Ready", "dana", ReviewRunStatus.AtGate, Now.AddHours(-20), clean: true, gate: Gate(ReviewGateKind.MergeGate, Now.AddHours(-20)));
        var question = Run(14, "Asked", "dana", ReviewRunStatus.AtGate, Now.AddHours(-10), clean: true,
            gate: Gate(ReviewGateKind.ApprovalGate, Now.AddHours(-10)) with { AddressedTo = ["dana"] });
        var behind = Run(15, "Behind", "dana", ReviewRunStatus.Running, Now.AddHours(-5), clean: false, behind: "new-head");
        var teamsTurn = Run(16, "Waiting on the team", "dana", ReviewRunStatus.AtGate, Now.AddHours(-9), clean: true,
            gate: Gate(ReviewGateKind.ApprovalGate, Now.AddHours(-9)));
        var someoneElse = Run(17, "Not dana's", "erin", ReviewRunStatus.AwaitingFixes, Now.AddDays(-2), clean: false, waiting: ReviewWaitingOn.Author, majors: 1);
        var fresh = Run(18, "Just now", "dana", ReviewRunStatus.AwaitingFixes, Now.AddMinutes(-30), clean: false, waiting: ReviewWaitingOn.Author, majors: 1);

        var query = ReviewChasers.PersonalQuery(config);
        query.ShouldBe("author:@me (waiting:me OR checks:failed OR gate:merge OR behind:true)");
        var asDana = new ReviewQueryContext("dana", [], new Dictionary<string, IReadOnlySet<string>>(), ReviewRunQuery.DefaultServiceAccounts, Now);
        var matching = new[] { fixes, red, merge, question, behind, teamsTurn, someoneElse, fresh }
            .Where(run => ReviewRunQuery.Parse(query).Matches(run, asDana)).ToList();
        matching.ShouldBe([fixes, red, merge, question, behind, fresh]);

        var items = ReviewChasers.PersonalItems(matching, "dana", config, Now, Base);
        var digest = ReviewChasers.Render(ReviewChasers.PersonalKind, "dana", items, config, query, Now, Base);

        digest.Text.ShouldBe($"""
            **Your review actions: 5 PRs**
            My actions: {Base}/reviews?q={Uri.EscapeDataString(query)}
            - acme/api#11 · Fix the retry · 1 blocker, 1 major open · [open]({Base}/reviews/{fixes.Id})
            - acme/api#12 · Red CI · CI failed: lint · [open]({Base}/reviews/{red.Id})
            - acme/api#13 · Ready · ready for you to merge · [open]({Base}/reviews/{merge.Id})
            - acme/api#14 · Asked · a question for you · [open]({Base}/reviews/{question.Id})
            - acme/api#15 · Behind · behind the PR head: push or recheck · [open]({Base}/reviews/{behind.Id})
            """.ReplaceLineEndings("\n"), "#18 changed under MinWaitHours (2) ago");

        ReviewChasers.Render(ReviewChasers.PersonalKind, "dana", items, config, query, Now.AddHours(3), Base).Hash
            .ShouldBe(digest.Hash, "the same PRs and actions: an unchanged list");
        ReviewChasers.Render(ReviewChasers.PersonalKind, "dana", items.Take(4).ToList(), config, query, Now, Base).Hash.ShouldNotBe(digest.Hash);
        ReviewChasers.Render(ReviewChasers.PersonalKind, "dana", [], config, query, Now, Base).Text
            .ShouldStartWith("**Your review actions: nothing to do.**");
    }

    /// <summary>CARD-2577 V-1: a person is <c>Display Name (@login)</c>, else <c>@login</c>; a name cannot break the line or run on (D-1, D-2).</summary>
    [Test]
    public void C2577_Person_names_a_known_display_name_with_the_login()
    {
        ReviewChasers.Person("lee", "Lee Park").ShouldBe("Lee Park (@lee)", "D-1: a known name with the login");
        ReviewChasers.Person("@lee", "Lee Park").ShouldBe("Lee Park (@lee)", "D-1: the login's leading @ is not doubled");
        ReviewChasers.Person("lee", null).ShouldBe("@lee", "D-1: no name falls back to @login");
        ReviewChasers.Person("lee", "  ").ShouldBe("@lee", "D-1: a blank name falls back to @login");
        ReviewChasers.Person("lee", "LEE").ShouldBe("@lee", "D-1: a name equal to the login (case ignored) falls back to @login");
        ReviewChasers.Person("lee", "@Lee").ShouldBe("@lee", "D-1: a name equal to the login (leading @ ignored) falls back to @login");
        ReviewChasers.Person("lee", "Lee\n- fake line\tPark").ShouldBe("Lee - fake line Park (@lee)", "D-2: whitespace runs collapse, so no new line");
        ReviewChasers.Person("lee", new string('x', 70)).ShouldBe(new string('x', 59) + "… (@lee)", "D-2: the name is capped at 60 characters");
    }

    /// <summary>CARD-2577 V-2: the team digest names an assignee as <c>Name (@login)</c>, a login-only assignee and the team by handle (D-3).</summary>
    [Test]
    public void C2577_Team_digest_names_the_assignee_by_full_name_and_the_team_by_handle()
    {
        var config = ReviewChasers.ForTeam(null, "acme/payments", null, null);
        var named = Run(21, "Named assignee", "dana", ReviewRunStatus.AtGate, Now.AddDays(-3), clean: true,
            gate: Gate(ReviewGateKind.ApprovalGate, Now.AddDays(-3)) with { Assignee = "Lee Park", AssigneeLogin = "lee" });
        var loginOnly = Run(22, "Login-only assignee", "dana", ReviewRunStatus.AtGate, Now.AddDays(-2), clean: true,
            gate: Gate(ReviewGateKind.ReviewGate, Now.AddDays(-2)) with { Assignee = "kim", AssigneeLogin = "kim" });
        var unassigned = Run(23, "Unassigned", "dana", ReviewRunStatus.AtGate, Now.AddDays(-1), clean: true,
            gate: Gate(ReviewGateKind.ApprovalGate, Now.AddDays(-1)));

        var items = ReviewChasers.TeamItems([named, loginOnly, unassigned], "acme/payments", config, Now, Base);
        items.Single(i => i.PrNumber == 21).Action.ShouldBe("needs Lee Park (@lee) approval");
        items.Single(i => i.PrNumber == 22).Action.ShouldBe("needs a review by @kim");
        items.Single(i => i.PrNumber == 23).Action.ShouldBe("needs @acme/payments approval");

        var digest = ReviewChasers.Render(ReviewChasers.TeamKind, "acme/payments", items, config,
            ReviewChasers.TeamQuery("acme/payments", config), Now, Base);
        digest.Text.ShouldContain("· needs Lee Park (@lee) approval ·");
    }

    private static ReviewOpenGateDto Gate(ReviewGateKind kind, DateTime opened) => new(Guid.NewGuid(), kind, null, kind.ToString(), null, opened);

    private static ReviewRunSummaryDto Run(int number, string title, string author, ReviewRunStatus status, DateTime updated, bool clean,
        ReviewOpenGateDto? gate = null, string team = "@acme/payments", string[]? users = null, ReviewWaitingOn? waiting = null, int blockers = 0,
        int majors = 0, ReviewRunChecksDto? checks = null, string? behind = null) => new()
    {
        Id = Guid.NewGuid(),
        Subject = ReviewRunQueryTests.Subject(number, author, "acme/api", title) with
        {
            Owners = [new ReviewOwnerDto("Team", team), .. (users ?? []).Select(u => new ReviewOwnerDto("User", u))],
        },
        Status = status, Stage = ReviewStage.Approval, Round = 1, BotOnlyRounds = 0, NeedsHumanApproval = null,
        OpenFindings = clean ? 0 : blockers + majors, OpenBlockers = blockers, OpenMajors = majors, Models = [], CostUsd = 0, CostActualUsd = 0,
        CostEstimatedUsd = 0, BlastRadius = null, StartedAt = updated.AddHours(-1), UpdatedAt = updated, WaitingOn = waiting, OpenGate = gate,
        Checks = checks ?? (clean ? new ReviewRunChecksDto("h", "passed", 1, 1, "CI: 1/1 passed", updated, []) : null),
        BehindHeadSha = behind,
    };
}

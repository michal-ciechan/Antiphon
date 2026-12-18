using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Chasers;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #333: a team digest's sections (each a review list query, <c>@team</c> the team, a PR in the first section it matches), the
/// <c>hostapproved:</c> query, checks that could not be read (<c>CI unknown</c>) read again on a behind run beside the latest head's, and the
/// approval mode's default (flag).
/// </summary>
[Category("Unit")]
public sealed class ReviewChaserSectionsTests
{
    /// <summary>A Wednesday.</summary>
    private static readonly DateTime Now = new(2026, 12, 16, 9, 40, 0, DateTimeKind.Utc);

    private const string Base = "https://antiphon.test";
    private const string Team = "acme/payments";

    private static readonly JsonNode TeamLayer = JsonNode.Parse("""
        {
          "team": {
            "sections": [
              { "title": "Ready, waiting for an approval or a merge", "query": "owner:@team clean:true (gate:approval,human-review,merge OR status:awaiting-merge)" },
              { "title": "Approved on GitHub, Antiphon gate still open", "query": "owner:@team hostapproved:true" },
              { "title": "Waiting for the team to decide a gate", "query": "owner:@team gate:human-review,approval -clean:true", "maxLines": 1 },
              { "title": "Behind: new commits not reviewed", "query": "owner:@team behind:true" }
            ]
          }
        }
        """)!;

    [Test]
    public void GH333_a_team_layer_sets_sections_each_listing_the_prs_no_earlier_section_listed()
    {
        var config = ReviewChasers.ForTeam(new ReviewChasersSettings { Team = new ReviewChaserSettings { ExcludeAuthors = ["svc-*"] } }, Team, null, TeamLayer);
        config.Sections.Select(s => s.Title).ShouldBe(["Ready, waiting for an approval or a merge", "Approved on GitHub, Antiphon gate still open",
            "Waiting for the team to decide a gate", "Behind: new commits not reviewed"]);
        ReviewChasers.TeamSections(Team, config)[2].Query.ShouldBe("owner:@acme/payments gate:human-review,approval -clean:true -author:svc-*",
            "@team is the team, and the exclusions apply to every section");

        var clean = Run(1, "Clean at the gate", ReviewRunStatus.AtGate, clean: true, gate: Gate(ReviewGateKind.ApprovalGate, Now.AddDays(-1)));
        var approvedOnGitHub = Run(2, "Approved on GitHub", ReviewRunStatus.AtGate, gate: Gate(ReviewGateKind.ReviewGate, Now.AddDays(-2)) with
        {
            HostApproval = new ReviewHostApprovalNote("lee", "77", "b2", Now.AddHours(-20), ReviewHostApproval.Flagged, "b2", 0, Now.AddHours(-20)),
        }, minors: 4, checks: Unknown("b2"));
        var stalled = Run(3, "Stalled at the bot-round limit", ReviewRunStatus.AtGate, gate: Gate(ReviewGateKind.ReviewGate, Now.AddDays(-3)), minors: 4,
            checks: Unknown("b3"), behind: "c3", behindCommits: 3);
        var alsoStalled = Run(4, "Also waiting on the team", ReviewRunStatus.AtGate, gate: Gate(ReviewGateKind.ApprovalGate, Now.AddDays(-1)), minors: 1);
        var behindOnly = Run(5, "Behind, running", ReviewRunStatus.AwaitingFixes, minors: 1, behind: "c5");
        var bot = Run(6, "Dependency bump", ReviewRunStatus.AtGate, author: "svc-dependency-bot", gate: Gate(ReviewGateKind.ApprovalGate, Now.AddDays(-4)), minors: 1);

        var digest = ReviewChasers.BuildTeam([clean, approvedOnGitHub, stalled, alsoStalled, behindOnly, bot], Team, config,
            ReviewQueryContext.Empty(Now), Now, Base);

        digest.Sections.Select(s => s.Items.Select(i => i.PrNumber!.Value).ToArray()).ShouldBe([[1], [2], [3, 4], [5]],
            "#2 is also not clean at a gate, and #3 is also behind: each is listed in the first section it matches; the bot is excluded");
        digest.Total.ShouldBe(5);
        var sections = ReviewChasers.TeamSections(Team, config);
        digest.Text.ShouldBe($"""
            **Review chaser for acme/payments: 5 PRs waiting on the team** (oldest first)

            **Ready, waiting for an approval or a merge** · 1
            - acme/api#1 · Clean at the gate · waiting 1d · needs @acme/payments approval · [run]({Base}/reviews/{clean.Id})
            All of them: {ReviewChasers.ListLink(Base, sections[0].Query)}

            **Approved on GitHub, Antiphon gate still open** · 1
            - acme/api#2 · Approved on GitHub · waiting 2d · needs a review by @acme/payments · already approved on GitHub by @lee · 4 minor open, CI unknown · [run]({Base}/reviews/{approvedOnGitHub.Id})
            All of them: {ReviewChasers.ListLink(Base, sections[1].Query)}

            **Waiting for the team to decide a gate** · 2
            - acme/api#3 · Stalled at the bot-round limit · waiting 3d · needs a review by @acme/payments · 4 minor open, CI unknown, 3 new commits not reviewed · [run]({Base}/reviews/{stalled.Id})
            +1 more
            All of them: {ReviewChasers.ListLink(Base, sections[2].Query)}

            **Behind: new commits not reviewed** · 1
            - acme/api#5 · Behind, running · waiting 1d · waiting for the author's fixes · 1 minor open, CI unknown, new commits not reviewed · [run]({Base}/reviews/{behindOnly.Id})
            All of them: {ReviewChasers.ListLink(Base, sections[3].Query)}
            """.ReplaceLineEndings("\n"));

        var none = ReviewChasers.BuildTeam([clean], Team, config, ReviewQueryContext.Empty(Now), Now, Base);
        none.Text.ShouldNotContain("Approved on GitHub, Antiphon gate still open", Case.Sensitive, "QuietWhenEmpty leaves an empty section out");
        var loud = ReviewChasers.BuildTeam([clean], Team, config with { QuietWhenEmpty = false }, ReviewQueryContext.Empty(Now), Now, Base);
        loud.Text.ShouldContain("**Approved on GitHub, Antiphon gate still open** · none");
        none.Hash.ShouldNotBe(digest.Hash);
    }

    /// <summary>
    /// GitHub #345: the <c>review.digest.ready</c> payload carries the resolved line limits (the chaser's and each section's, its own else
    /// the chaser's) and <c>quietWhenEmpty</c>, so a notifier rendering the event itself follows the team layer without parsing the text.
    /// </summary>
    [Test]
    public void GH345_the_digest_event_carries_each_sections_resolved_max_lines_and_quiet_when_empty()
    {
        var config = ReviewChasers.ForTeam(new ReviewChasersSettings { Team = new ReviewChaserSettings { MaxLines = 3 } }, Team, null, TeamLayer);
        var clean = Run(1, "Clean at the gate", ReviewRunStatus.AtGate, clean: true, gate: Gate(ReviewGateKind.ApprovalGate, Now.AddDays(-1)));
        var digest = ReviewChasers.BuildTeam([clean], Team, config, ReviewQueryContext.Empty(Now), Now, Base);

        using var quiet = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(
            ReviewChaserService.Event(digest, config, [], Now), System.Text.Json.JsonSerializerOptions.Web)); // the outbox writes web (camelCase) JSON
        quiet.RootElement.GetProperty("maxLines").GetInt32().ShouldBe(3);
        quiet.RootElement.GetProperty("quietWhenEmpty").GetBoolean().ShouldBeTrue("the default");
        quiet.RootElement.GetProperty("sections").EnumerateArray().Select(s => (s.GetProperty("title").GetString(), s.GetProperty("maxLines").GetInt32(),
            s.GetProperty("total").GetInt32())).ShouldBe([
            ("Ready, waiting for an approval or a merge", 3, 1), ("Approved on GitHub, Antiphon gate still open", 3, 0),
            ("Waiting for the team to decide a gate", 1, 0), ("Behind: new commits not reviewed", 3, 0)],
            "a section's own maxLines wins, else the chaser's");

        var loudConfig = config with { QuietWhenEmpty = false };
        using var loud = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(ReviewChaserService.Event(
            ReviewChasers.BuildTeam([clean], Team, loudConfig, ReviewQueryContext.Empty(Now), Now, Base), loudConfig, ["slack:C1"], Now),
            System.Text.Json.JsonSerializerOptions.Web));
        loud.RootElement.GetProperty("quietWhenEmpty").GetBoolean().ShouldBeFalse();
    }

    [Test]
    public void GH333_without_sections_the_team_digest_is_the_one_default_list_as_before_and_a_broken_section_says_so()
    {
        var config = ReviewChasers.ForTeam(new ReviewChasersSettings(), Team, null, null);
        config.Sections.ShouldBeEmpty();
        var clean = Run(1, "Clean at the gate", ReviewRunStatus.AtGate, clean: true, gate: Gate(ReviewGateKind.ApprovalGate, Now.AddDays(-1)));
        var digest = ReviewChasers.BuildTeam([clean], Team, config, ReviewQueryContext.Empty(Now), Now, Base);
        var query = ReviewChasers.TeamQuery(Team, config);
        var before = ReviewChasers.Render(ReviewChasers.TeamKind, Team, ReviewChasers.TeamItems([clean], Team, config, Now, Base), config, query, Now, Base);
        (digest.Text, digest.Hash, digest.Query, digest.Link, digest.Total).ShouldBe((before.Text, before.Hash, before.Query, before.Link, before.Total));
        digest.Sections.ShouldHaveSingleItem().Title.ShouldBe(ReviewChasers.DefaultSectionTitle);

        var broken = config with { Sections = [new ReviewChasers.Section("Typo", "owner:@team colour:red", 10)] };
        var text = ReviewChasers.BuildTeam([clean], Team, broken, ReviewQueryContext.Empty(Now), Now, Base).Text;
        text.ShouldContain("**Typo**: the query does not parse: Unknown qualifier 'colour:'");
    }

    [Test]
    public void GH333_section_problems_are_named_by_key()
    {
        var problems = ReviewChasers.Problems("Review:Policy:Chasers", new ReviewChasersSettings
        {
            Team = new ReviewChaserSettings
            {
                Sections =
                [
                    new ReviewChaserSectionSettings { Title = "Fine", Query = "owner:@team behind:true" },
                    new ReviewChaserSectionSettings { Title = "Blank" },
                    new ReviewChaserSectionSettings { Query = "owner:@team colour:red", MaxLines = 0 },
                ],
            },
            Personal = new ReviewChaserSettings { Sections = [new ReviewChaserSectionSettings { Query = "author:@me" }] },
        }).ToList();

        problems.ShouldBe(
        [
            "Review:Policy:Chasers:Team:Sections:1:Query is blank.",
            "Review:Policy:Chasers:Team:Sections:2:Query 'owner:@team colour:red': Unknown qualifier 'colour:'. Use one of: "
                + string.Join(", ", ReviewRunQuery.Qualifiers.Select(q => q + ":")) + ".",
            "Review:Policy:Chasers:Team:Sections:2:MaxLines: 0 is outside 1 to 50.",
            "Review:Policy:Chasers:Personal:Sections: only the team digest has sections.",
        ]);
        ReviewChasers.WithTeam("owner:@team -owner:@teams waiting:@Team,@team-two", Team)
            .ShouldBe("owner:@acme/payments -owner:@teams waiting:@acme/payments,@team-two");
    }

    [Test]
    public void GH333_checks_that_could_not_be_read_are_unknown_and_a_behind_run_counts_the_latest_heads()
    {
        var unknown = Unknown("b1");
        unknown.Unknown.ShouldBeTrue();
        new ReviewRunChecksDto("b1", "pending", 0, 1, "Waiting on CI: build", Now, []).Unknown.ShouldBeFalse();

        var stuck = Run(1, "Stuck", ReviewRunStatus.AtGate, checks: unknown, behind: "c1");
        stuck.Clean.ShouldBeFalse();
        Matches("checks:unknown", stuck).ShouldBeTrue("CI unknown is unknown");
        Matches("checks:passed", stuck).ShouldBeFalse();

        var latest = new ReviewRunChecksDto("c1", "passed", 2, 2, "CI: 2/2 passed", Now, []);
        var caughtUp = Run(1, "Stuck", ReviewRunStatus.AtGate, checks: unknown with { Latest = latest }, behind: "c1");
        caughtUp.Clean.ShouldBeTrue("the reviewed head could not be read: the latest head's checks say where CI stands");
        Matches("checks:passed", caughtUp).ShouldBeTrue();
        Matches("checks:unknown", caughtUp).ShouldBeFalse();
        var readable = Run(1, "Stuck", ReviewRunStatus.AtGate, behind: "c1",
            checks: new ReviewRunChecksDto("b1", "failed", 0, 1, "CI: 0/1 passed, build failed", Now, []) { Latest = latest });
        Matches("checks:failed", readable).ShouldBeTrue("a reviewed head that was read keeps its own checks");

        var note = new ReviewHostApprovalNote("lee", "77", "b2", Now, ReviewHostApproval.Flagged, "b2", 0, Now);
        var flagged = Run(2, "Flagged", ReviewRunStatus.AtGate, gate: Gate(ReviewGateKind.ApprovalGate, Now) with { HostApproval = note });
        Matches("hostapproved:true", flagged).ShouldBeTrue();
        Matches("hostapproved:true", Run(2, "Flagged", ReviewRunStatus.AtGate,
                gate: Gate(ReviewGateKind.ApprovalGate, Now) with { HostApproval = note with { DismissedAt = Now } }))
            .ShouldBeFalse("a dismissed review no longer counts");
        Matches("hostapproved:false", stuck).ShouldBeTrue();
    }

    [Test]
    public async Task GH333_a_behind_run_reads_its_unsettled_checks_again_beside_the_latest_heads_at_most_once_per_refresh_interval()
    {
        var host = new ScriptedCodeHost();
        host.Checks["b1"] = [new CodeHostCheck("build", CodeHostCheckState.Passed)];
        host.Checks["c1"] = [new CodeHostCheck("build", CodeHostCheckState.Failed)];
        host.RequiredChecks = ["build"];
        var target = new CodeHostTarget("github", ReviewHost.GitHub, "acme/api", 1);
        var spec = ReviewChecksWait.For(new ReviewPolicySettings());
        var stale = ReviewWalk.ToJson(Unknown("b1") with { ReadAt = Now.AddDays(-1) });

        var json = await ReviewGateChecks.ReadBehindAsync(host, target, "main", "b1", "c1", stale, atGate: true, spec, Now, 10, default);

        var kept = ReviewChecksWait.Snapshot(json, "b1").ShouldNotBeNull();
        (kept.State, kept.Unknown, kept.Summary).ShouldBe(("passed", false, "CI: 1/1 passed"), "the reviewed head is read again: the 404 is gone");
        (kept.Latest!.HeadSha, kept.Latest.State).ShouldBe(("c1", "failed"));
        host.ChecksReads.ShouldBe(2);

        (await ReviewGateChecks.ReadBehindAsync(host, target, "main", "b1", "c1", json, atGate: true, spec, Now.AddMinutes(5), 10, default))
            .ShouldBeNull("the reviewed head's are settled and the latest head's failed ones were read under 10 minutes ago");
        (await ReviewGateChecks.ReadBehindAsync(host, target, "main", "b1", "c2", json, atGate: true, spec, Now.AddMinutes(5), 10, default))
            .ShouldNotBeNull("a newer head is read at once");
        (await ReviewGateChecks.ReadBehindAsync(host, target, "main", "b1", "b1", stale, atGate: true, spec, Now, 10, default))
            .ShouldBeNull("not behind");
        (await ReviewGateChecks.ReadBehindAsync(host, target, "main", "b1", "c1", null, atGate: false, spec, Now, 10, default))
            .ShouldBeNull("a run that keeps no checks and waits at no gate reads none");
        host.ChecksReads.ShouldBe(3);
    }

    [Test]
    public void GH333_an_approval_on_github_is_flagged_unless_a_repo_says_approve()
    {
        ReviewHostApproval.Mode(null).ShouldBe(ReviewHostApproval.Flag);
        new ReviewPolicySettings { AcceptHostApproval = ReviewHostApproval.Approve }.ForRepo("acme/api").Policy.AcceptHostApproval.ShouldBe("approve");
    }

    private static bool Matches(string query, ReviewRunSummaryDto run) => ReviewRunQuery.Parse(query).Matches(run, ReviewQueryContext.Empty(Now));

    private static ReviewRunChecksDto Unknown(string head) =>
        new(head, "pending", 0, 0, "CI unknown: cannot read the required checks (GET branches/main/protection: HTTP 404)", Now, []);

    private static ReviewOpenGateDto Gate(ReviewGateKind kind, DateTime opened) => new(Guid.NewGuid(), kind, null, kind.ToString(), null, opened);

    private static ReviewRunSummaryDto Run(int number, string title, ReviewRunStatus status, bool clean = false, ReviewOpenGateDto? gate = null,
        string author = "dana", int minors = 0, ReviewRunChecksDto? checks = null, string? behind = null, int? behindCommits = null) => new()
    {
        Id = Guid.NewGuid(),
        Subject = ReviewRunQueryTests.Subject(number, author, "acme/api", title) with { Owners = [new ReviewOwnerDto("Team", "@" + Team)] },
        Status = status, Stage = ReviewStage.Approval, Round = 1, BotOnlyRounds = 0, NeedsHumanApproval = null,
        OpenFindings = clean ? 0 : minors, OpenBlockers = 0, OpenMajors = 0, OpenMinors = clean ? 0 : minors, WaitingOn = null, Models = [], CostUsd = 0, CostActualUsd = 0,
        CostEstimatedUsd = 0, BlastRadius = null, StartedAt = Now.AddDays(-5), UpdatedAt = Now.AddDays(-1), OpenGate = gate,
        Checks = checks ?? (clean ? new ReviewRunChecksDto("h", "passed", 1, 1, "CI: 1/1 passed", Now, []) : null),
        BehindHeadSha = behind, BehindCommits = behindCommits,
    };
}

using System.Net;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #334: a person's approval on the code host as a gate input: which approvals count (who may decide the gate, which head), what
/// each mode does, and how a <c>pull_request_review</c> event carries it. A scripted code host; no database.
/// </summary>
[Category("Unit")]
public sealed class ReviewHostApprovalTests
{
    private const string Head = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1";
    private const string Earlier = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
    private const int Pr = 334;
    private static readonly DateTime Now = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
    private static readonly CodeHostTarget Target = new("github", ReviewHost.GitHub, "acme/widgets", Pr);

    [Test]
    public async Task A_member_approving_the_reviewed_head_approves_flags_or_is_ignored_by_mode()
    {
        var host = new ScriptedCodeHost();
        host.Approval("dana", Now.AddHours(-1), Head, "9", "MEMBER", Pr);

        var approved = (await EvaluateAsync(host, ReviewHostApproval.Approve)).ShouldNotBeNull();
        approved.Action.ShouldBe(ReviewHostApproval.Approved);
        (approved.Login, approved.ReviewId, approved.CommitSha, approved.ReviewedHead).ShouldBe(("dana", "9", Head, Head));
        ReviewHostApproval.Decides(approved).ShouldBeTrue();
        ReviewHostApproval.Describe(approved).ShouldBe("approved on GitHub by dana at `a1a1a1a` (review 9)");

        var flagged = (await EvaluateAsync(host, ReviewHostApproval.Flag)).ShouldNotBeNull();
        flagged.Action.ShouldBe(ReviewHostApproval.Flagged);
        ReviewHostApproval.Decides(flagged).ShouldBeFalse();
        ReviewHostApproval.Sentence(flagged).ShouldBe("Already approved on GitHub by dana at `a1a1a1a` (review 9).");

        (await EvaluateAsync(host, ReviewHostApproval.Ignore)).ShouldBeNull();
    }

    [Test]
    public async Task The_author_a_bot_a_replaced_approval_and_an_outside_contributor_do_not_count()
    {
        var host = new ScriptedCodeHost();
        host.Approval("erin", Now.AddHours(-4), Head, "1", "MEMBER", Pr);
        host.Approval("antiphon[bot]", Now.AddHours(-3), Head, "2", "MEMBER", Pr);
        host.Approval("lee", Now.AddHours(-2), Head, "3", "MEMBER", Pr, current: false);
        host.Approval("visitor", Now.AddHours(-1), Head, "4", "CONTRIBUTOR", Pr);

        (await EvaluateAsync(host, ReviewHostApproval.Approve)).ShouldBeNull("erin wrote the PR; the others may not decide");
    }

    [Test]
    public async Task C2597_Named_owners_require_proof()
    {
        var host = new ScriptedCodeHost();
        host.Approval("lee", Now, Head, "70", "MEMBER", Pr);
        (await EvaluateAsync(host, ReviewHostApproval.Approve, ["@acme/payments"])).ShouldBeNull();

        host.Capabilities = host.Capabilities with { CanReadTeamMembership = true };
        host.TeamMembership = (_, team, login) => team == "other" ? login == "lee" : throw new CodeHostException(CodeHostFailureKind.Rejected, "private");
        (await EvaluateAsync(host, ReviewHostApproval.Approve, ["@acme/payments"])).ShouldBeNull();
        host.Approval("payments", Now, Head, "73", "NONE", Pr);
        (await EvaluateAsync(host, ReviewHostApproval.Approve, ["@payments"])).ShouldBeNull();
        (await EvaluateAsync(host, ReviewHostApproval.Approve, ["@acme/payments", "@acme/other"])).ShouldNotBeNull().Login.ShouldBe("lee");
    }

    [Test]
    public async Task C2597_Submission_matches_one_current_review()
    {
        var host = new ScriptedCodeHost();
        var hint = new ReviewHostReviewHint("71", "lee", "approved", Head, "submitted", "MEMBER");
        Task<ReviewHostApprovalNote?> Submit(ReviewHostReviewHint review) => EvaluateAsync(host, ReviewHostApproval.Approve, hint: review);

        host.Approval("lee", Now, Head, "72", "MEMBER", Pr);
        (await Submit(hint)).ShouldBeNull();
        host.Approval("lee", Now, Head, "71", "MEMBER", Pr, current: false);
        (await Submit(hint)).ShouldBeNull();
        host.RemoveApproval("71");
        host.RemoveApproval("72");
        host.Approval("lee", Now, Head, "71", "MEMBER", Pr);
        (await Submit(hint with { Login = "kim" })).ShouldBeNull();
        (await Submit(hint with { CommitSha = Earlier })).ShouldBeNull();
        (await Submit(hint with { CommitSha = null })).ShouldBeNull();
        (await Submit(hint with { Login = "LEE", CommitSha = Head.ToUpperInvariant() })).ShouldNotBeNull().ReviewId.ShouldBe("71");
        host.ListApprovalsFailure = new CodeHostException(CodeHostFailureKind.Rejected, "private");
        (await Submit(hint)).ShouldBeNull();
    }

    [Test]
    public async Task With_owning_teams_only_their_members_count()
    {
        var host = new ScriptedCodeHost
        {
            TeamMembership = (org, team, login) => (org, team, login) == ("acme", "payments", "dana"),
        };
        host.Capabilities = host.Capabilities with { CanReadTeamMembership = true };
        host.Approval("omar", Now.AddHours(-2), Head, "5", "MEMBER", Pr);
        host.Approval("dana", Now.AddHours(-3), Head, "6", "COLLABORATOR", Pr);

        var note = (await EvaluateAsync(host, ReviewHostApproval.Approve, owners: ["@acme/payments"])).ShouldNotBeNull();
        note.Login.ShouldBe("dana", "omar is an org member but not in the owning team");

        host.Approval("kim", Now.AddHours(-1), Head, "7", "NONE", Pr);
        (await EvaluateAsync(host, ReviewHostApproval.Approve, users: ["kim"])).ShouldNotBeNull().Login.ShouldBe("kim", "a code-owner login");
    }

    [Test]
    public async Task An_earlier_head_carries_forward_only_when_no_open_finding_is_in_the_commits_since()
    {
        var host = new ScriptedCodeHost();
        host.Approval("dana", Now.AddDays(-2), Earlier, "8", "MEMBER", Pr);
        host.PrComparisons[(Target.Repo, Earlier, Head)] =
            new CodeHostComparison(Earlier, Head, Earlier, AheadBy: 2, BehindBy: 0,
                [new CodeHostChangedFile("docs/notes.md", CodeHostFileStatus.Modified, 3, 1)]);

        var carried = (await EvaluateAsync(host, ReviewHostApproval.Approve, open: ["src/Lease.cs"])).ShouldNotBeNull();
        carried.Action.ShouldBe(ReviewHostApproval.Carried);
        carried.CommitsSince.ShouldBe(2);
        ReviewHostApproval.Describe(carried).ShouldEndWith("; the 2 commits since hold no open finding");

        var older = (await EvaluateAsync(host, ReviewHostApproval.Approve, open: ["docs/notes.md"])).ShouldNotBeNull();
        older.Action.ShouldBe(ReviewHostApproval.Older);
        ReviewHostApproval.Decides(older).ShouldBeFalse();
        ReviewHostApproval.Describe(older).ShouldEndWith("; 2 commits since, with open findings in them");

        var key = (Target.Repo, Earlier, Head);
        host.PrComparisons[key] = host.PrComparisons[key] with { BehindBy = 1 };
        ReviewHostApproval.Decides(await EvaluateAsync(host, ReviewHostApproval.Approve, open: ["src/Lease.cs"])).ShouldBeFalse();
        host.PrComparisonFailure = (_, _) => new CodeHostException(CodeHostFailureKind.NotFound, "unavailable");
        ReviewHostApproval.Decides(await EvaluateAsync(host, ReviewHostApproval.Approve, open: ["src/Lease.cs"])).ShouldBeFalse();
    }

    [Test]
    public async Task An_approval_of_the_reviewed_head_wins_over_a_later_one_of_another_head()
    {
        var host = new ScriptedCodeHost();
        host.Approval("dana", Now.AddHours(-5), Head, "10", "MEMBER", Pr);
        host.Approval("lee", Now.AddHours(-1), Earlier, "11", "MEMBER", Pr);

        (await EvaluateAsync(host, ReviewHostApproval.Approve)).ShouldNotBeNull().ReviewId.ShouldBe("10");
    }

    [Test]
    public void A_submitted_approval_or_a_dismissal_is_a_gate_hint_and_still_refreshes_the_threads()
    {
        var approved = Map("submitted", "approved");
        approved.Kind.ShouldBe(ReviewTriggerKind.RefreshPullRequest);
        approved.HostReview.ShouldBe(new ReviewHostReviewHint("71", "dana", "approved", Head, "submitted", "MEMBER"));

        Map("submitted", "commented").HostReview.ShouldBeNull();
        Map("submitted", "changes_requested").HostReview.ShouldBeNull();
        Map("dismissed", "dismissed").HostReview.ShouldNotBeNull().Dismissed.ShouldBeTrue();
        Map("edited", "approved").HostReview.ShouldBeNull("an edited body changes no approval");
    }

    [Test]
    public void The_mode_is_one_of_three_exact_spellings()
    {
        ReviewHostApproval.Mode(null).ShouldBe(ReviewHostApproval.Flag, "GitHub #333: unset only shows the approval");
        ReviewHostApproval.Problems("Review:Policy", "flag").ShouldBeEmpty();
        ReviewHostApproval.Problems("Review:Policy", "Flag").ShouldHaveSingleItem()
            .ShouldBe("Review:Policy:AcceptHostApproval 'Flag' is not approve, flag, ignore.");
    }

    [Test]
    public void A_note_round_trips_and_a_dismissal_stops_it_deciding()
    {
        var note = new ReviewHostApprovalNote("dana", "9", Head, Now, ReviewHostApproval.Approved, Head, 0, Now);
        ReviewHostApproval.Read(ReviewHostApproval.Serialize(note)).ShouldBe(note);
        ReviewHostApproval.Read("not json").ShouldBeNull();
        var dismissed = note with { DismissedAt = Now.AddMinutes(5) };
        ReviewHostApproval.Decides(dismissed).ShouldBeFalse();
        ReviewHostApproval.Describe(dismissed).ShouldEndWith("; that review was dismissed");
        ReviewHostApproval.Via(note).ShouldBe(" on GitHub (review 9)");
    }

    [Test]
    public async Task C2597_A_change_request_beyond_the_review_page_bound_prevents_approval()
    {
        var reviews = Enumerable.Range(1, 1001).Select(id => new
        {
            id, user = new { login = "dana" }, commit_id = Head, submitted_at = Now.AddSeconds(id - 1001),
            state = id switch { 1 => "APPROVED", 1001 => "CHANGES_REQUESTED", _ => "COMMENTED" },
        }).ToArray();
        var count = 999;
        using var http = new HttpClient(new GitHubHandler(uri =>
        {
            var page = int.Parse(System.Web.HttpUtility.ParseQueryString(uri.Query)["page"]!);
            return JsonSerializer.Serialize(reviews.Take(count).Skip((page - 1) * 100).Take(100));
        }));
        var (host, target) = GitHub(http);
        var input = new ReviewHostApproval.Input(ReviewHostApproval.Approve, "erin", Head, [], ["dana"], new HashSet<string>(), Now);
        (await ReviewHostApproval.EvaluateAsync(host, target, input, CancellationToken.None)).ShouldNotBeNull().Action
            .ShouldBe(ReviewHostApproval.Approved);

        count = reviews.Length;
        (await ReviewHostApproval.EvaluateAsync(host, target, input, CancellationToken.None)).ShouldBeNull();
        var failure = await Should.ThrowAsync<CodeHostException>(() => host.ListApprovalsAsync(target, CancellationToken.None));
        failure.Kind.ShouldBe(CodeHostFailureKind.TooLarge);
    }

    [Test]
    public async Task C2597_A_finding_on_either_side_of_a_rename_blocks_carry()
    {
        var files = new[] { new { filename = "New.cs", previous_filename = "Old.cs", status = "renamed" } };
        (await CompareApprovalAsync(files, "Other.cs")).Action.ShouldBe(ReviewHostApproval.Carried);
        (await CompareApprovalAsync(files, "New.cs")).Action.ShouldBe(ReviewHostApproval.Older);
        (await CompareApprovalAsync(files, "Old.cs")).Action.ShouldBe(ReviewHostApproval.Older);
    }

    [Test]
    public async Task C2597_A_capped_comparison_cannot_clear_open_findings()
    {
        var files = Enumerable.Range(1, 300).Select(i => new { filename = $"File{i}.cs", status = "modified" }).ToArray();
        (await CompareApprovalAsync(files[..299], "Omitted.cs")).Action.ShouldBe(ReviewHostApproval.Carried);
        (await CompareApprovalAsync(files)).Action.ShouldBe(ReviewHostApproval.Carried);
        var note = await CompareApprovalAsync(files, "Omitted.cs");
        note.Action.ShouldBe(ReviewHostApproval.Older);
        ReviewHostApproval.Describe(note).ShouldNotContain("with open findings in them");
        (await CompareApprovalAsync(null, "Omitted.cs")).Action.ShouldBe(ReviewHostApproval.Older);
    }

    private static async Task<ReviewHostApprovalNote> CompareApprovalAsync(object? files, params string[] open)
    {
        using var http = new HttpClient(new GitHubHandler(uri => uri.AbsolutePath.EndsWith("/reviews", StringComparison.Ordinal)
            ? JsonSerializer.Serialize(new[] { new { id = 1, user = new { login = "dana" }, state = "APPROVED", commit_id = Earlier, submitted_at = Now } })
            : JsonSerializer.Serialize(new { ahead_by = 1, behind_by = 0, files })));
        var (host, target) = GitHub(http);
        var input = new ReviewHostApproval.Input(ReviewHostApproval.Approve, "erin", Head, [], ["dana"], open.ToHashSet(), Now);
        return (await ReviewHostApproval.EvaluateAsync(host, target, input, CancellationToken.None)).ShouldNotBeNull();
    }

    private static (GitHubCodeHost Host, CodeHostTarget Target) GitHub(HttpClient http)
    {
        const string api = "https://ghe.example/api/v3/";
        var settings = new ReviewCodeHostSettings();
        settings.Hosts[Target.HostId] = new ReviewCodeHost { Kind = ReviewHost.GitHub, BaseUrl = api };
        return (new GitHubCodeHost(http, Options.Create(settings), new CodeHostResponseCache()),
            Target with { Repository = new CodeHostRepositoryIdentity(new Uri(api), 501) });
    }

    private sealed class GitHubHandler(Func<Uri, string> body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request, Content = new StringContent(body(request.RequestUri!)),
            });
    }

    private static Task<ReviewHostApprovalNote?> EvaluateAsync(ScriptedCodeHost host, string mode, IReadOnlyList<string>? owners = null,
        IReadOnlyList<string>? open = null, ReviewHostReviewHint? hint = null, IReadOnlyList<string>? users = null) =>
        ReviewHostApproval.EvaluateAsync(host, Target, new ReviewHostApproval.Input(mode, "erin", Head, owners ?? [], users ?? [],
            new HashSet<string>(open ?? [], StringComparer.Ordinal), Now, hint), CancellationToken.None);

    private static ReviewTriggerAction Map(string action, string state) =>
        ReviewWebhookEvents.Map(new ReviewWebhookEvent("pull_request_review", action, JsonSerializer.SerializeToElement(new
        {
            action,
            review = new
            {
                id = 71, state, commit_id = Head, author_association = "MEMBER", submitted_at = "2026-12-17T11:00:00Z",
                user = new { login = "dana" },
            },
            pull_request = new { number = Pr, updated_at = "2026-12-17T11:00:00Z", head = new { sha = Head } },
            repository = new { id = 1001, full_name = "acme/widgets" },
        }), "delivery-1", false), "/antiphon");
}

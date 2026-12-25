using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #343: the words around a person's gate approval and the code host's approving-review rule: the setting's check, the approving
/// review's body, the merge gate's note when the branch still needs a review, and the reading of a merge refused for want of one.
/// </summary>
[Category("Unit")]
public class ReviewGateApprovalReviewTests
{
    [Test]
    public void C343_the_setting_is_none_or_review_at_the_root_and_per_repo()
    {
        ReviewGateApprovalReview.Mode(null).ShouldBe(ReviewGateApprovalReview.None);
        var policy = new ReviewPolicySettings { GateApprovePostsReview = "always" };
        policy.Repos["acme/widgets"] = new ReviewRepoPolicySettings { GateApprovePostsReview = "Review" };
        var problems = new ReviewPolicySettingsValidator().Validate(null, policy);
        problems.Failed.ShouldBeTrue();
        problems.Failures.ShouldNotBeNull().ShouldContain("Review:Policy:GateApprovePostsReview 'always' is not none or review.");
        problems.Failures.ShouldContain("Review:Policy:Repos:acme/widgets:GateApprovePostsReview 'Review' is not none or review.");

        var repo = new ReviewPolicySettings { GateApprovePostsReview = ReviewGateApprovalReview.None };
        repo.Repos["acme/widgets"] = new ReviewRepoPolicySettings { GateApprovePostsReview = ReviewGateApprovalReview.Review };
        repo.ForRepo("acme/widgets").Policy.GateApprovePostsReview.ShouldBe(ReviewGateApprovalReview.Review);
        repo.ForRepo("acme/other").Policy.GateApprovePostsReview.ShouldBe(ReviewGateApprovalReview.None);
    }

    [Test]
    public void C343_the_approving_review_names_the_person_the_gate_the_run_and_the_reasons()
    {
        ReviewGateApprovalReview.Body("approval gate", "lee", " (via a personal key)", "https://antiphon.test/reviews/1", ["XL size", "persistent data"])
            .ShouldBe("Approved in Antiphon by lee (via a personal key) at the approval gate ([view the review in Antiphon](<https://antiphon.test/reviews/1>))."
                + "\n\nThe gate asked a person because:\n- XL size\n- persistent data\n");
        ReviewGateApprovalReview.Body("review gate", "lee", "", null, []).ShouldBe("Approved in Antiphon by lee at the review gate.\n");
    }

    [Test]
    public void C343_the_merge_gate_names_the_reviews_github_still_needs_and_says_nothing_when_they_are_there()
    {
        ReviewGateApprovalReview.Unmet("GitHub", new CodeHostReviewRequirement(2, true, false, "https://github.test/acme/widgets/pull/7"))
            .ShouldBe("GitHub still needs 2 approving reviews from someone with write access, a code owner among them, before it will merge "
                + "(https://github.test/acme/widgets/pull/7): approve on GitHub, or set Review:Policy:GateApprovePostsReview to review so a gate "
                + "approval posts one; Merge here fails until then");
        ReviewGateApprovalReview.Unmet("GitHub", new CodeHostReviewRequirement(0, false, false, null)).ShouldNotBeNull()
            .ShouldStartWith("GitHub still needs 1 approving review from someone with write access before it will merge: ");
        ReviewGateApprovalReview.Unmet("GitHub", new CodeHostReviewRequirement(1, false, true, null)).ShouldBeNull();
        ReviewGateApprovalReview.Unmet("GitHub", null).ShouldBeNull();
    }

    [Test]
    public void C343_a_merge_refused_for_want_of_an_approving_review_is_told_apart_and_explained()
    {
        const string refusal = "GitHub PUT repos/acme/widgets/pulls/7/merge: HTTP 405: At least 1 approving review is required by reviewers with write access.";
        ReviewGateApprovalReview.NeedsApprovingReview(refusal).ShouldBeTrue();
        ReviewGateApprovalReview.NeedsApprovingReview("HTTP 405: 2 approving reviews are required by reviewers with write access.").ShouldBeTrue();
        ReviewGateApprovalReview.NeedsApprovingReview("GitHub PUT merge: HTTP 409: Head branch was modified.").ShouldBeFalse();
        ReviewGateApprovalReview.NeedsApprovingReview(null).ShouldBeFalse();
        ReviewGateApprovalReview.MergeRefusal("GitHub", refusal).ShouldBe("GitHub needs an approving review before it merges (" + refusal.TrimEnd('.')
            + "); approve on GitHub, or set Review:Policy:GateApprovePostsReview to review so a gate approval posts one");
    }
}

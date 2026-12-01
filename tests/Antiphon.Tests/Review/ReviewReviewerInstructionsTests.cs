using Antiphon.Server.Application.Review;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #72: the reviewer instructions layer.</summary>
[Category("Unit")]
public class ReviewReviewerInstructionsTests
{
    [Test]
    public void Layers_compose_instance_first_with_a_stable_hash_and_none_is_empty()
    {
        var both = ReviewReviewerInstructions.Compose([("instance", "Plain English."), ("repo", "Do not flag TODOs.")]);
        both.Section.ShouldStartWith("\n# Reviewer instructions");
        both.Section.IndexOf("## Instance", StringComparison.Ordinal).ShouldBeLessThan(both.Section.IndexOf("## Repo", StringComparison.Ordinal));
        both.Section.ShouldContain("Do not flag TODOs.");
        both.Layers.ShouldBe(["instance", "repo"]);
        both.Hash.ShouldBe(ReviewReviewerInstructions.Compose([("instance", "Plain English."), ("repo", "Do not flag TODOs.")]).Hash);
        ReviewReviewerInstructions.Compose([]).ShouldBe(ReviewerInstructions.None);
    }
}

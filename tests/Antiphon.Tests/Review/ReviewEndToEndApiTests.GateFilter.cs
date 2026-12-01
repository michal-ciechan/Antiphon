using System.Net;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>GitHub #90: an unknown <c>gate=</c> filter is refused with the API's validation status (422, as every
    /// invalid query value here) naming the kinds, not answered with an empty list.</summary>
    [Test]
    public async Task An_unknown_gate_filter_is_refused_naming_the_gate_kinds()
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/review-runs?gate=Bogus");

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync()).ShouldContain("gate must be one of ReviewGate, ApprovalGate, DisputedFindings, LearnProposal, MergeGate");
    }
}

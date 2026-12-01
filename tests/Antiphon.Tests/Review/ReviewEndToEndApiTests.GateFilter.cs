using System.Net;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>GitHub #90: an unknown <c>gate=</c> filter is a 400 that names the kinds, not an empty list.</summary>
    [Test]
    public async Task An_unknown_gate_filter_is_a_bad_request()
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/review-runs?gate=Bogus");

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).ShouldContain("gate must be one of ReviewGate, ApprovalGate, DisputedFindings, LearnProposal, MergeGate");
    }
}

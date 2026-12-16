using System.Text.Json;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #227: approval and gate reasons as data. A run with one human-required check gives a reason with the check's id, title and
/// severity; the approval verdict and gate output keep them in their stored output, the run view reads them back from there, and a
/// gate stored before #227 still gives its text reasons with the ids found by pattern.
/// </summary>
[Category("Unit")]
public class ReviewGateReasonsTests
{
    private static ReviewCheck Check() => new("SOME_CHECK", "The change rewires resources and needs a person", "infra", ReviewSeverity.Major, [], "active",
        true, new ReviewCheckTriggers([], [], [], []), [], [], "hash", "instance:checks/some.md");

    private static readonly string[] Reasons =
        ["check SOME_CHECK requires a human", "high-severity check SOME_CHECK was marked unverified (HumanRequiredWhenUnverifiedHighSeverity)", "size L is in LargeSizes"];

    [Test]
    public void C227_A_human_required_check_reason_carries_the_check_id_title_and_severity()
    {
        var details = ReviewGateReasons.Structure(Reasons, [Check()]);

        details.ShouldBe([
            new ReviewGateReason(ReviewGateReasons.CheckRequiresHuman, Reasons[0], "SOME_CHECK", "The change rewires resources and needs a person", "Major"),
            new ReviewGateReason(ReviewGateReasons.CheckUnverified, Reasons[1], "SOME_CHECK", "The change rewires resources and needs a person", "Major"),
            new ReviewGateReason(ReviewGateReasons.Text, Reasons[2]),
        ]);
    }

    [Test]
    public void C227_The_approval_and_gate_outputs_store_the_reasons_and_the_run_view_reads_them_back()
    {
        var details = ReviewGateReasons.Structure(Reasons.Take(1), [Check()]);
        var verdict = ReviewWalk.ToJson(new ApprovalVerdict(true, Reasons.Take(1).ToList(), [], "instance") { ReasonDetails = details });
        var gate = ReviewWalk.ToJson(new GateOutput(Guid.NewGuid(), Reasons.Take(1).ToList()) { ReasonDetails = details });

        foreach (var output in new[] { verdict, gate })
            ReviewGateReasons.FromOutput(output).ShouldBe(details);
        ReviewGateReasons.FromOutput(ReviewWalk.ToJson(new { summary = "no reasons here" })).ShouldBeNull();
    }

    [Test]
    public void C227_A_gate_stored_before_227_gives_its_text_reasons_with_the_ids_and_no_titles()
    {
        var stored = ReviewGateReasons.Serialize(ReviewGateReasons.Structure(Reasons.Take(1), [Check()]));
        ReviewGateReasons.Read(stored, []).ShouldHaveSingleItem().Title.ShouldBe("The change rewires resources and needs a person");
        JsonDocument.Parse(stored!).RootElement[0].GetProperty("checkId").GetString().ShouldBe("SOME_CHECK");

        var old = ReviewGateReasons.Read(null, Reasons.Take(1));
        old.ShouldHaveSingleItem().ShouldBe(new ReviewGateReason(ReviewGateReasons.CheckRequiresHuman, Reasons[0], "SOME_CHECK"));
    }
}

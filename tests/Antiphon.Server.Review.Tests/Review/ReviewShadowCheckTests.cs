using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #210: shadow checks are selected apart from the real selection, <c>ShadowChecks</c> is on by default and can be turned off per
/// repo, and a dry run's <c>enableChecks</c> makes named checks active for that run.
/// </summary>
[Category("Unit")]
public class ReviewShadowCheckTests
{
    private static ReviewCheck Check(string id, string status = "active") =>
        new(id, $"Check {id}", "correctness", ReviewSeverity.Minor, [], status, false, ReviewCheckTriggers.None, [],
            [new ReviewCheckSection("model", "Prompt", "x")], "", $"instance:{id}.md");

    [Test]
    public void A_shadow_selection_is_never_in_Selected_and_is_listed_as_ShadowSelected()
    {
        var output = new SelectOutput("2 instance", [],
        [
            new CheckSelection("A-1", "A", "correctness", ReviewSeverity.Major, 0.9, true, "applies"),
            new CheckSelection("S-1", "S", "correctness", ReviewSeverity.Major, 0.9, false, "applies") { Shadow = true, ShadowSelected = true },
            new CheckSelection("S-2", "S", "correctness", ReviewSeverity.Major, 0.1, false, "applies") { Shadow = true },
        ]);

        output.Selected.ShouldBe(["A-1"]);
        output.ShadowSelected.ShouldBe(["S-1"]);
        Check("S-1", "shadow").IsShadow.ShouldBeTrue();
        Check("S-1", "shadow").IsActive.ShouldBeFalse();
        new GroupOutput([new ReviewGroup("correctness", ["A-1"], false, "standard", 1), new ReviewGroup("shadow-correctness", ["S-1"], false, "standard", 1) { Shadow = true }])
            .ShadowKeys().ShouldBe(new HashSet<string> { "shadow-correctness" });
    }

    [Test]
    public void ShadowChecks_is_on_by_default_and_a_repo_entry_turns_it_off()
    {
        var policy = new ReviewPolicySettings();
        policy.ShadowChecks.ShouldBeTrue();
        policy.Repos["acme/quiet"] = new ReviewRepoPolicySettings { ShadowChecks = false };
        policy.ForRepo("acme/quiet").Policy.ShadowChecks.ShouldBeFalse();
        policy.ForRepo("acme/other").Policy.ShadowChecks.ShouldBeTrue();
    }

    [Test]
    public void EnableChecks_makes_named_checks_active_for_the_run_and_reports_unknown_ids()
    {
        var overrides = new ReviewRunOverrides { EnableChecks = ["s-1", "R-1", "NOPE-1"] };
        overrides.IsEmpty.ShouldBeFalse();

        var set = overrides.Apply(new ReviewCheckSet([Check("A-1"), Check("S-1", "shadow"), Check("R-1", "retired"), Check("C-1", "candidate")], "4 instance", []));

        set.Checks.Single(c => c.Id == "S-1").IsActive.ShouldBeTrue();
        set.Checks.Single(c => c.Id == "R-1").IsActive.ShouldBeTrue();
        set.Checks.Single(c => c.Id == "C-1").Status.ShouldBe("candidate", "a check not named keeps its status");
        set.Sources.ShouldBe("4 instance; run enables S-1 (was shadow), R-1 (was retired)");
        set.Problems.ShouldBe(["Run enableChecks: NOPE-1 not in the catalogue."]);
        ReviewRunOverrides.Read(overrides.ToJson())!.EnableChecks.ShouldBe(["s-1", "R-1", "NOPE-1"]);
    }
}

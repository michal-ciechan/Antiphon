using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Stats;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #358: the per-check cost and value report. An own group's reviewer calls are wholly its check's; a shared group's are split
/// equally and sum back to the group's cost; a shadow check's spend is reported with no posted findings; outcomes, precision, pushback,
/// ignored rate and cost per useful finding follow the finding states; and the flags fire on their thresholds.
/// </summary>
[Category("Unit")]
public sealed class ReviewCheckValueTests
{
    private static readonly DateTime Since = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Until = Since.AddDays(7);
    private static readonly ReviewStatsCheckSettings Defaults = new();

    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid(), Old = Guid.NewGuid();

    private static ReviewCheckValueData Seeded() => new(
        [
            Selection(A, 1, "SIMPLE", selected: true), Selection(A, 1, "DATES", selected: false), Selection(A, 1, "SEC-1", selected: true),
            Selection(A, 1, "SEC-2", selected: true), Selection(A, 1, "SEC-3", selected: true), Selection(A, 1, "AUTH-SHADOW", selected: false, shadow: true),
            Selection(B, 1, "SIMPLE", selected: true), Selection(B, 2, "SIMPLE", selected: true),
            Selection(Old, 1, "SIMPLE", selected: true),
        ],
        [
            Group(A, 1, "simple", ["SIMPLE"], own: true),
            Group(A, 1, "security", ["SEC-1", "SEC-2", "SEC-3"], bypass: true),
            Group(A, 1, "shadow-auth", ["AUTH-SHADOW"], shadow: true),
            Group(B, 1, "simple", ["SIMPLE"], own: true),
            Group(B, 2, "simple", ["SIMPLE"], own: true),
            Group(B, 2, "simple-replica-1", ["SIMPLE"], own: true, original: "simple"),
            Group(Old, 1, "simple", ["SIMPLE"], own: true),
        ],
        [
            new(A, 1, "simple", 2.00m), new(A, 1, "security", 3.00m), new(A, 1, "shadow-auth", 12.00m),
            new(B, 1, "simple", 1.00m), new(B, 2, "simple", 1.50m), new(B, 2, "simple-replica-1", 0.50m),
            new(B, 2, "gone", 9.00m),
            new(Old, 1, "simple", 4.00m),
        ],
        [
            Finding(A, "SIMPLE", "inline", ReviewFindingStatus.Fixed), Finding(A, "SIMPLE", "summary", ReviewFindingStatus.Accepted),
            Finding(A, "SIMPLE", "inline", ReviewFindingStatus.Dismissed), Finding(A, "SIMPLE", "below-bar", ReviewFindingStatus.Open, ended: true),
            Finding(B, "SIMPLE", "inline", ReviewFindingStatus.Open, ended: true), Finding(B, "SIMPLE", "inline", ReviewFindingStatus.Outdated),
            Finding(A, "SEC-1", "inline", ReviewFindingStatus.WillFix),
            Finding(Old, "SIMPLE", "inline", ReviewFindingStatus.Fixed),
        ],
        [new(A, "SIMPLE"), new(B, "SEC-2")]);

    [Test]
    public void Spend_is_attributed_by_group_an_own_group_wholly_and_a_shared_group_split_equally()
    {
        var report = Build(Seeded(), Defaults);

        var simple = Row(report, "SIMPLE");
        simple.ReviewerCalls.ShouldBe(4, "two rounds of B, one of A, and B's replica call");
        simple.CostUsd.ShouldBe(5.00m, "own group: 2 + 1 + 1.5 + 0.5, the whole cost");
        new[] { "SEC-1", "SEC-2", "SEC-3" }.Select(id => Row(report, id).CostUsd).ShouldAllBe(c => c == 1.00m);
        new[] { "SEC-1", "SEC-2", "SEC-3" }.Sum(id => Row(report, id).CostUsd).ShouldBe(3.00m, "the shares sum back to the group's cost");
        Row(report, "SEC-1").ReviewerCalls.ShouldBe(0.33);

        var shadow = Row(report, "AUTH-SHADOW");
        (shadow.Shadow, shadow.CostUsd, shadow.Inline + shadow.Summary).ShouldBe((true, 12.00m, 0));
        report.Groups.Select(g => (g.Key, g.Kind, g.Calls, g.CostUsd)).ShouldBe(
            [("shadow-auth", "shadow", 1, 12.00m), ("simple", "own", 4, 5.00m), ("security", "bypass", 1, 3.00m)],
            "a replica's calls fold into its original group");
        report.ReviewerCostUsd.ShouldBe(20.00m);
        report.UnattributedCostUsd.ShouldBe(9.00m, "a call whose group the round did not record");
        report.Runs.ShouldBe(2);
    }

    [Test]
    public void Selection_findings_outcomes_and_value_follow_the_rounds_and_finding_states()
    {
        var simple = Row(Build(Seeded(), Defaults), "SIMPLE");

        (simple.RoundsConsidered, simple.RoundsSelected, simple.PrsConsidered, simple.PrsSelected).ShouldBe((3, 3, 2, 2));
        (simple.Raised, simple.Inline, simple.Summary, simple.BelowBar, simple.VerifierDropped).ShouldBe((6, 4, 1, 1, 1));
        (simple.Fixed, simple.Agreed, simple.Dismissed, simple.Outdated, simple.Open, simple.OpenAtClose).ShouldBe((1, 1, 1, 1, 2, 1),
            "a below-bar finding left open was never posted, so it is not ignored");
        simple.StrictPrecision.ShouldBe(0.667, "fixed + agreed over fixed + agreed + dismissed");
        simple.PushbackRate.ShouldBe(0.333);
        simple.IgnoredRate.ShouldBe(0.2, "one of five posted findings open at close");
        simple.CostPerUsefulFinding.ShouldBe(2.50m);
        simple.Previous.ShouldNotBeNull();
        (simple.Previous!.CostUsd, simple.Previous.Useful, simple.Previous.CostPerUsefulFinding).ShouldBe((4.00m, 1, 4.00m));

        var dates = Row(Build(Seeded(), Defaults), "DATES");
        (dates.RoundsConsidered, dates.RoundsSelected, dates.CostUsd, dates.Previous).ShouldBe((1, 0, 0m, (ReviewCheckValueTrendDto?)null));
    }

    [Test]
    public void Flags_fire_on_cost_per_useful_finding_selection_share_precision_and_shadow_spend()
    {
        var runs = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToList();
        var data = new ReviewCheckValueData(
            runs.Select(r => Selection(r, 1, "PER-KEY", selected: true))
                .Concat(runs.Select((r, i) => Selection(r, 1, "NOISY", selected: i < 2))).ToList(),
            runs.Select(r => Group(r, 1, "per-key", ["PER-KEY"], own: true)).Append(Group(runs[0], 1, "shadow-x", ["SHADOWED"], shadow: true)).ToList(),
            runs.Select(r => new ReviewCheckValueCallRow(r, 1, "per-key", 6.00m)).Append(new(runs[0], 1, "shadow-x", 11m)).ToList(),
            [
                Finding(runs[0], "PER-KEY", "inline", ReviewFindingStatus.Fixed),
                .. Enumerable.Range(0, 7).Select(_ => Finding(runs[1], "NOISY", "inline", ReviewFindingStatus.Dismissed)),
                Finding(runs[1], "NOISY", "inline", ReviewFindingStatus.Fixed),
            ],
            []);

        var report = ReviewCheckValue.Build(data, runs.ToHashSet(), null, Defaults, Since, Until, null, null, truncated: false);

        Row(report, "PER-KEY").Flags.ShouldBe([
            "costs $36.00 per useful finding (over $20.00)",
            "selected on 6 of 6 PRs (over 0.8)",
        ]);
        Row(report, "NOISY").Flags.ShouldBe(["strict precision 0.13 over 8 settled findings (under 0.25)"]);
        Row(report, "SHADOWED").Flags.ShouldBe(["shadow check spent $11.00; it never posts (over $10.00)"]);

        var off = ReviewCheckValue.Build(data, runs.ToHashSet(), null,
            new ReviewStatsCheckSettings { CostPerUsefulFindingAbove = 0, SelectedShareAbove = 0, PrecisionBelow = 0, ShadowSpendAbove = 0 },
            Since, Until, null, null, truncated: false);
        off.Checks.SelectMany(c => c.Flags).ShouldBeEmpty("a threshold of 0 turns its flag off");
    }

    [Test]
    public void A_check_with_no_useful_finding_is_flagged_once_it_spends_more_than_the_threshold()
    {
        var run = Guid.NewGuid();
        var data = new ReviewCheckValueData([Selection(run, 1, "QUIET", selected: true)], [Group(run, 1, "quiet", ["QUIET"], own: true)],
            [new(run, 1, "quiet", 25m)], [], []);

        Row(ReviewCheckValue.Build(data, new HashSet<Guid> { run }, null, Defaults, Since, Until, null, null, false), "QUIET").Flags
            .ShouldBe(["spent $25.00 with no useful finding (over $20.00)"]);
    }

    [Test]
    public void The_settings_validator_refuses_a_negative_threshold_or_a_share_outside_zero_to_one()
    {
        var validator = new ReviewStatsCheckSettingsValidator();
        validator.Validate(null, new ReviewStatsCheckSettings()).Succeeded.ShouldBeTrue();
        var failed = validator.Validate(null, new ReviewStatsCheckSettings { CostPerUsefulFindingAbove = -1, SelectedShareAbove = 1.5 });
        failed.Failed.ShouldBeTrue();
        failed.FailureMessage.ShouldContain("Review:Stats:Checks:CostPerUsefulFindingAbove");
        failed.FailureMessage.ShouldContain("Review:Stats:Checks:SelectedShareAbove");
    }

    private static ReviewCheckValueDto Build(ReviewCheckValueData data, ReviewStatsCheckSettings flags) =>
        ReviewCheckValue.Build(data, new HashSet<Guid> { A, B }, new HashSet<Guid> { Old }, flags, Since, Until, null, null, truncated: false);

    private static ReviewCheckValueRowDto Row(ReviewCheckValueDto report, string id) => report.Checks.Single(c => c.CheckId == id);

    private static ReviewCheckValueSelectionRow Selection(Guid run, int iteration, string id, bool selected, bool shadow = false) =>
        new(run, iteration, id, id.ToLowerInvariant(), selected, shadow, false);

    private static ReviewCheckValueGroupRow Group(Guid run, int iteration, string key, IReadOnlyList<string> checks, bool own = false,
        bool bypass = false, bool shadow = false, string? original = null) =>
        new(run, iteration, key, original ?? key, checks, own, bypass, shadow);

    private static ReviewCheckValueFindingRow Finding(Guid run, string check, string placement, ReviewFindingStatus status, bool ended = false) =>
        new(run, check, placement, status, ended);
}

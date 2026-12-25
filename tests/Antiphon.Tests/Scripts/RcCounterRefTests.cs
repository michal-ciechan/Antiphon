using System.Text.Json.Nodes;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// rc refs with a counter suffix (operator 2026-11-30): rc/YYYY-MM-DD.N, N a positive integer without leading zeros, is an rc
/// candidate beside the day-only rc/YYYY-MM-DD. The date is a series label; its candidate id is rc-YYYY-MM-DD.N-&lt;sha12&gt;;
/// refs order by series then N numerically, a day-only ref counting as N=0.
/// </summary>
[Category("Unit")]
public sealed class RcCounterRefTests
{
    private static readonly string ShaB = new('b', 40);

    [Test]
    public void Candidate_ref_accepts_a_positive_counter_suffix_and_refuses_other_shapes()
    {
        foreach (var (reference, expectedRef) in new[]
                 {
                     ("rc/2026-12-07.2", "rc/2026-12-07.2"), ("rc/2026-12-07.10", "rc/2026-12-07.10"), ("refs/heads/rc/2026-12-07.3", "rc/2026-12-07.3"),
                     ("rc/2026-12-07", "rc/2026-12-07"),
                 })
        {
            var parsed = ReleaseGateCredit.Candidate(reference, ShaB);
            parsed.Ok.ShouldBeTrue(reference + ": " + parsed.Reason);
            parsed.Kind.ShouldBe("long-lived", reference);
            parsed.Ref.ShouldBe(expectedRef);
            parsed.CandidateId.ShouldBe("rc-" + expectedRef["rc/".Length..] + "-" + ShaB[..12]);
            ReleaseGateCredit.RcLine(expectedRef).ShouldBeTrue(expectedRef);
            ReleaseGateTags.LongLivedCandidateId(parsed.CandidateId).ShouldBeTrue(parsed.CandidateId);
        }

        foreach (var reference in new[] { "rc/2026-12-07.0", "rc/2026-12-07.02", "rc/2026-12-07.", "rc/2026-12-07.-1", "rc/2026-12-07.2.1", "master", ShaB })
        {
            var parsed = ReleaseGateCredit.Candidate(reference, ShaB);
            parsed.Ok.ShouldBeFalse(reference);
            parsed.Reason.ShouldBe("ref-shape", reference);
            ReleaseGateCredit.RcLine(reference).ShouldBeFalse(reference);
        }
        ReleaseGateTags.LongLivedCandidateId("rc-2026-12-07.02-" + ShaB[..12]).ShouldBeFalse();
        ReleaseGateTags.LongLivedCandidateId("rc-2026-12-07.0-" + ShaB[..12]).ShouldBeFalse();
    }

    [Test]
    public void Release_candidate_journals_an_existing_counter_ref_tip()
    {
        using var fx = NightlyFixture.Create("rc-counter-live");
        var git = new FakeCandidateRemote(new string('c', 40));
        git.Refs["rc/2026-12-07.2"] = ShaB;
        var releaseRoot = fx.PathOf("releases");

        var live = ReleaseCandidateCases.Cut(fx, git, releaseRoot, ReleaseCandidateCases.OwnedClone(fx), "rc/2026-12-07.2");

        live.ExitCode.ShouldBe(0, live.Refusal);
        live.Pushed.ShouldBeFalse();
        live.CandidateId.ShouldBe("rc-2026-12-07.2-" + ShaB[..12]);
        live.JournalPath.ShouldBe(Path.Combine(ReleaseGateCredit.CandidateRoot(releaseRoot, "rc-2026-12-07.2-" + ShaB[..12]), "candidate.json"));
        var journal = ReleaseCandidateCases.Journal(live.JournalPath);
        ReleaseGateJournal.Str(journal["ref"]).ShouldBe("rc/2026-12-07.2");
        ReleaseGateJournal.Str(journal["sha"]).ShouldBe(ShaB);
        ReleaseGateJournal.Str(journal["candidateId"]).ShouldBe("rc-2026-12-07.2-" + ShaB[..12]);
        git.Remote("rc/2026-12-07.2").ShouldBe(ShaB);
        git.Trace.ShouldNotContain(line => line.StartsWith("GIT push", StringComparison.Ordinal));
    }

    [Test]
    public void Rc_refs_order_by_series_then_counter_numerically()
    {
        var refs = new[] { "rc/2026-12-07.10", "rc/2026-12-08", "refs/heads/rc/2026-12-07.2", "rc/2026-12-07", "rc/2026-12-06.3", "rc/fixture" };

        refs.OrderBy(r => r, ReleaseGateCredit.RcRefOrder).ToArray()
            .ShouldBe(["rc/fixture", "rc/2026-12-06.3", "rc/2026-12-07", "refs/heads/rc/2026-12-07.2", "rc/2026-12-07.10", "rc/2026-12-08"]);
        ReleaseGateCredit.RcRefOrder.Compare("rc/2026-12-07.10", "rc/2026-12-07.2").ShouldBeGreaterThan(0);
        ReleaseGateCredit.RcRefOrder.Compare("rc/2026-12-07.2", "rc/2026-12-07").ShouldBeGreaterThan(0);
        ReleaseGateCredit.RcRefOrder.Compare("rc/2026-12-07", "refs/heads/rc/2026-12-07").ShouldBe(0);
    }
}

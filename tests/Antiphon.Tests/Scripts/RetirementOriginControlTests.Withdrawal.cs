using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

public sealed partial class RetirementOriginControlTests
{
    [Test]
    public void C2776_Proof_limit_reaches_the_host_and_desktop()
    {
        using var desktop = new Desktop();
        const string limit = "RecycleGitAuditUnknown reason=GitHub changed during every attempt: 5 attempts, 412 seconds";
        var peer = new Peer(desktop) { ProofLimit = limit };
        peer.Proof();
        peer.Run();
        peer.EscapedExit.ShouldBe(2);
        peer.Replies.Single().ShouldBe($"C1609_PROOF_REFUSED {peer.Expected.Single().Split(' ')[1]} {limit}");
        File.ReadAllText(Path.Combine(peer.ExportRoots.Single(), "c590-result.json")).ShouldContain(limit);
    }

    [Test]
    [Arguments("ready")]
    [Arguments("audit")]
    [Arguments("apply")]
    [Arguments(RunnerState)]
    [Arguments(Dind)]
    [Arguments(RunnerTmp)]
    [Arguments(Work)]
    public void C2783_Each_gate_denies_withdrawal_from_the_second_repository(string purpose)
    {
        foreach (var rewind in new[] { false, true })
        {
            using var desktop = new Desktop();
            var peer = new Peer(desktop) { WithdrawAt = purpose, Rewind = rewind };
            peer.Proof();
            peer.Gate(purpose);
            peer.Run();
            peer.CheckReads();
            peer.CheckRefusal(purpose, "withdrawn-ref", replies: 2, exports: 2, site: C1609HostProof.Site);
            peer.CheckControls(8000, "withdrawn-ref");
            desktop.Session.Proof.OriginMovedDiagnosis.ShouldEndWith("ref=refs/heads/second old=" + Second[..40] +
                " new=" + (rewind ? Main[..40] : "deleted"));
            peer.Patterns.Single().Order().ShouldBe(["refs/heads/main", "refs/heads/second"]);
        }
    }
}

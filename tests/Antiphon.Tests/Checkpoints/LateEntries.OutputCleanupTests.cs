using Antiphon.Checkpoints;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// Keep the native case readable by check-os-witnesses, which cannot parse raw XML strings.
public sealed partial class OutputCleanupTests
{
    // CARD-1242: adoption happens at seal, not at cleanup. Red at 15a9071fa because the refusal
    // named an unrecorded build file instead of the late addition.
    [NativeLinuxOnly("this helper needs Linux statx")]
    [Test]
    public void file_added_after_seal_is_refused_and_kept()
    {
        // A Linux filename containing a backslash must never resolve to a recorded sibling
        // outside the root covered by the tracked-path lookup.
        foreach (var relative in new[] { "runtimes/late.txt", @"..\peer.txt" })
        {
            var (root, output, exited) = ExternalBuild("bin-c1242");
            SafeWrite.Require(OwnedOutputLedger.Seal(output, exited));
            var peer = Path.Combine(root, "peer.txt");
            SafeWrite.Require(SafeWrite.Text(peer, "PEER", SafeWrite.Under(root)));
            var late = Path.Combine(output, relative);
            File.WriteAllText(late, "USER");

            var result = OutputCleanup.CleanOwnedOutputs(root, ["bin-c1242"], 0, false, false, createdPaths: [output]);

            File.ReadAllText(peer).ShouldBe("PEER");
            result.Refusals.ShouldBe(["output-ledger-mismatch; left in place: " + late]);
            result.Deleted.ShouldBeEmpty();
            File.ReadAllText(late).ShouldBe("USER");
            File.ReadAllText(Path.Combine(output, "app.dll")).ShouldBe("COMPILER");
        }
    }
}

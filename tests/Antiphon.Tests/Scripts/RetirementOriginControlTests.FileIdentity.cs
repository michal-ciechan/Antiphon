using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

public sealed partial class RetirementOriginControlTests
{
    [Test]
    public void C2615_Recreated_copy_refuses()
    {
        using var desktop = new Desktop();
        C1609HostProof proof = desktop.Session.Proof;
        var bundle = "";
        var pinned = false;
        var peer = new Peer(desktop, prefix: "coordinated-long-path-")
        {
            RealGraph = true, ControlClock = desktop.Clock,
            AfterProof = directory =>
            {
                bundle = Path.Combine(directory, ProofName(2) + ".bundle");
                bundle.Length.ShouldBeGreaterThan(260);
                File.ReadAllText(bundle).ShouldBe("tiny graph");
                var stamp = File.GetLastWriteTimeUtc(bundle);
                if (OperatingSystem.IsWindows())
                {
                    const int sharingViolation = unchecked((int)0x80070020);
                    Should.Throw<IOException>(() => File.Delete(bundle)).HResult.ShouldBe(sharingViolation);
                    Should.Throw<IOException>(() => File.WriteAllText(bundle, "tiny edit!")).HResult.ShouldBe(sharingViolation);
                    File.ReadAllText(bundle).ShouldBe("tiny graph");
                    return;
                }

                // Check the pin independently of whether this filesystem recycles the inode immediately.
                try { using var exclusive = File.OpenHandle(bundle, FileMode.Open, FileAccess.Read, FileShare.None); }
                catch (IOException) { pinned = true; }
                File.Delete(bundle);
                File.Exists(bundle).ShouldBeFalse();
                File.WriteAllText(bundle, "tiny edit!");
                File.SetLastWriteTimeUtc(bundle, stamp);
                File.ReadAllText(bundle).ShouldBe("tiny edit!");
                new FileInfo(bundle).Length.ShouldBe(10L);
                File.GetLastWriteTimeUtc(bundle).ShouldBe(stamp);
            }
        };
        peer.Proof();
        peer.Run();

        if (OperatingSystem.IsWindows())
        {
            // Both changes were denied. The original, still-bound bytes can pass control.
            peer.Replies.ShouldBe(peer.Expected);
            peer.CheckTransport(0, "", "", "protected copy");
            peer.CheckReads();
            peer.CheckControls(8000);
            proof.LiveProofReason.ShouldBeEmpty();
        }
        else
        {
            peer.CheckCopyRefused("delete and recreate", "bundle-hash");
            proof.LiveProofReason.ShouldBe("proof");
            pinned.ShouldBeTrue("exchange must keep the original file open through control");
        }
        peer.ControlHashes.ShouldBeEmpty();
        using var released = File.OpenHandle(bundle, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }
}

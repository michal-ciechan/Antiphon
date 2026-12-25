using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

public sealed partial class RetirementOriginControlTests
{
    private const int SharingViolation = unchecked((int)0x80070020);

    // Windows blocks the change itself. Unix permits it and must refuse the subsequent control.
    private static void AttemptChange(Action change, bool replacing = false)
    {
        if (!OperatingSystem.IsWindows())
        {
            change();
            return;
        }
        var error = Should.Throw<Exception>(change);
        if (replacing && error is UnauthorizedAccessException)
            error.HResult.ShouldBe(unchecked((int)0x80070005)); // MoveFileEx over an open destination
        else
            error.HResult.ShouldBe(SharingViolation);
    }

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
                    Should.Throw<IOException>(() => File.Delete(bundle)).HResult.ShouldBe(SharingViolation);
                    Should.Throw<IOException>(() => File.WriteAllText(bundle, "tiny edit!")).HResult.ShouldBe(SharingViolation);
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

        peer.CheckCopyProtected("delete and recreate", "bundle-hash");
        proof.LiveProofReason.ShouldBe(OperatingSystem.IsWindows() ? "" : "proof");
        if (!OperatingSystem.IsWindows())
            pinned.ShouldBeTrue("exchange must keep the original file open through control");
        peer.ControlHashes.ShouldBeEmpty();
        // The first bundle survives both scenarios and must be released even on refusal.
        var original = Path.Combine(Path.GetDirectoryName(bundle)!, ProofName(1) + ".bundle");
        using var released = File.OpenHandle(original, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }
}

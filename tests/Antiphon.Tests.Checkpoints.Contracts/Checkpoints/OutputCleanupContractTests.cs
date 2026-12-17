using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.Infrastructure;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// Custody half of OutputCleanupTests (group-110 round 22): real NTFS custody (the Windows seal's change time, DACL,
// hard link, junction and sharing-violation witnesses, a junction out of the isolated root) and the tracked index's
// refusal of corrupted repository metadata. The cleanup logic stays in OutputCleanupTests. It runs in the checkpoint contracts
// suite, selected when the custody or cleanup sources change, and in rc Full.
[Category("Unit")]
public sealed class OutputCleanupContractTests : CheckpointTestBase
{
    [Test]
    public void corrupted_git_metadata_refuses_cleanup_and_keeps_the_file()
    {
        var root = InitGitRepo();
        var output = Path.Combine(root, "bin-safe");
        Directory.CreateDirectory(output);
        var sentinel = Path.Combine(output, "out.dll");
        File.WriteAllText(sentinel, "keep");
        ReadOnlyDirectory.Delete(Path.Combine(root, ".git", "objects"));
        ReadOnlyDirectory.Delete(Path.Combine(root, ".git", "refs"));
        File.Delete(Path.Combine(root, ".git", "HEAD"));

        var result = OutputCleanup.CleanOwnedOutputs(root, ["bin-safe"], 0, false, false, createdPaths: [output]);

        File.ReadAllText(sentinel).ShouldBe("keep");
        result.Deleted.ShouldBeEmpty();
        result.Refusals.ShouldHaveSingleItem().ShouldStartWith("tracked-index-refused: open RepositoryNotFoundException: ");
    }

    [Test]
    public void junction_outside_the_isolated_root_is_refused()
    {
        var root = InitGitRepo();
        var outside = Path.Combine(Path.GetTempPath(), "c1199-junction-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        var sentinel = Path.Combine(outside, "keep.txt");
        File.WriteAllText(sentinel, "outside");
        var link = Path.Combine(root, "bin-link");
        Directory.CreateSymbolicLink(link, outside);
        try
        {
            var result = OutputCleanup.CleanOwnedOutputs(root, ["bin-link"], 0, false, false, createdPaths: [link]);
            File.ReadAllText(sentinel).ShouldBe("outside");
            Directory.Exists(link).ShouldBeTrue();
            result.Deleted.ShouldBeEmpty();
            result.Refusals.ShouldContain("reparse-outside-root");
        }
        finally
        {
            if (Directory.Exists(link))
                Directory.Delete(link);
            if (Directory.Exists(outside))
                Directory.Delete(outside, recursive: true);
        }
    }

    // CARD-1310: Windows seal must adopt a file the build overwrote before the observed exit, and must
    // still refuse a write after that exit, a second link, and a reparse point.
    [Test]
    public void windows_seal_adopts_an_overwrite_before_exit_and_keeps_a_later_write()
    {
        Antiphon.Tests.Scripts.WindowsUnitSkipRoster.SkipOnLinux(nameof(OutputCleanupContractTests), nameof(windows_seal_adopts_an_overwrite_before_exit_and_keeps_a_later_write));

        var root = InitGitRepo();
        var output = Path.Combine(root, "bin-c1310");
        SafeWrite.Require(SafeWrite.CreateFreshDirectory(output, SafeWrite.Under(root)));
        var map = Path.Combine(output, ".msCoverageExtensionSourceRootsMapping_App");
        File.WriteAllText(map, "EARLY");
        File.WriteAllText(map, "FINAL");
        var exited = CheckpointFixtures.AfterFileClock(map);
        SafeWrite.Require(OwnedOutputLedger.Seal(output, exited));

        SafeWrite.MatchesCreation(map).ShouldBeTrue();
        var cleaned = OutputCleanup.CleanOwnedOutputs(root, ["bin-c1310"], 0, false, false, createdPaths: [output]);
        cleaned.Refusals.ShouldBeEmpty();
        cleaned.Deleted.ShouldBe([output]);
        Directory.Exists(output).ShouldBeFalse();

        var lateRoot = InitGitRepo();
        var lateOutput = Path.Combine(lateRoot, "bin-c1310");
        SafeWrite.Require(SafeWrite.CreateFreshDirectory(lateOutput, SafeWrite.Under(lateRoot)));
        var built = Path.Combine(lateOutput, "app.dll");
        File.WriteAllText(built, "COMPILER");
        var lateExit = CheckpointFixtures.AfterFileClock(built);
        SafeWrite.Require(OwnedOutputLedger.Seal(lateOutput, lateExit));
        var late = Path.Combine(lateOutput, "late.txt");
        File.WriteAllText(late, "USER");
        var kept = OutputCleanup.CleanOwnedOutputs(lateRoot, ["bin-c1310"], 0, false, false, createdPaths: [lateOutput]);
        kept.Refusals.ShouldBe(["output-ledger-mismatch; left in place: " + late]);
        kept.Deleted.ShouldBeEmpty();
        File.ReadAllText(late).ShouldBe("USER");
        File.ReadAllText(built).ShouldBe("COMPILER");

        var linkRoot = InitGitRepo();
        var linkOutput = Path.Combine(linkRoot, "bin-c1310");
        SafeWrite.Require(SafeWrite.CreateFreshDirectory(linkOutput, SafeWrite.Under(linkRoot)));
        var outside = Path.Combine(linkRoot, "outside.txt");
        File.WriteAllText(outside, "OUTSIDE");
        var linked = Path.Combine(linkOutput, "linked.dll");
        CreateHardLink(linked, outside, IntPtr.Zero).ShouldBeTrue(Marshal.GetLastWin32Error().ToString());
        var sibling = Path.Combine(linkOutput, "app.dll");
        File.WriteAllText(sibling, "COMPILER");
        var linkExit = CheckpointFixtures.AfterFileClock(sibling, linked);
        SafeWrite.Require(OwnedOutputLedger.Seal(linkOutput, linkExit));
        SafeWrite.MatchesCreation(linked).ShouldBeFalse();
        SafeWrite.MatchesCreation(sibling).ShouldBeTrue();
        var linkedResult = OutputCleanup.CleanOwnedOutputs(linkRoot, ["bin-c1310"], 0, false, false, createdPaths: [linkOutput]);
        linkedResult.Refusals.ShouldBe(["output-ledger-mismatch; left in place: " + linked]);
        linkedResult.Deleted.ShouldBeEmpty();
        File.ReadAllText(outside).ShouldBe("OUTSIDE");

        var reparseRoot = InitGitRepo();
        var reparseOutput = Path.Combine(reparseRoot, "bin-c1310");
        SafeWrite.Require(SafeWrite.CreateFreshDirectory(reparseOutput, SafeWrite.Under(reparseRoot)));
        var target = Path.Combine(reparseRoot, "target");
        Directory.CreateDirectory(target);
        var keptBytes = Path.Combine(target, "kept.txt");
        File.WriteAllText(keptBytes, "KEPT");
        var junction = Path.Combine(reparseOutput, "joined");
        try
        {
            Junction(junction, target);
            OwnedOutputLedger.Seal(reparseOutput, DateTimeOffset.UtcNow).ShouldBe("output-inventory-failed");
            File.ReadAllText(keptBytes).ShouldBe("KEPT");
            Directory.Exists(reparseOutput).ShouldBeTrue();
        }
        finally
        {
            if (Directory.Exists(junction))
                Directory.Delete(junction);
        }
    }

    // CARD-1318 (b): a post-exit write whose creation and last-write times are stamped back inside
    // the window stays unrecorded, a root DACL that grants another SID makes For return null, and
    // an owner-only root still seals and deletes.
    [Test]
    public void windows_set_clock_and_foreign_dacl_are_not_adopted()
    {
        Antiphon.Tests.Scripts.WindowsUnitSkipRoster.SkipOnLinux(nameof(OutputCleanupContractTests), nameof(windows_set_clock_and_foreign_dacl_are_not_adopted));

        var root = InitGitRepo();
        var output = Path.Combine(root, "bin-c1318");
        SafeWrite.Require(SafeWrite.CreateFreshDirectory(output, SafeWrite.Under(root)));
        var built = Path.Combine(output, "app.dll");
        File.WriteAllText(built, "COMPILER");
        var exited = CheckpointFixtures.AfterFileClock(built);
        SafeWrite.Require(OwnedOutputLedger.Seal(output, exited));
        SafeWrite.MatchesCreation(built).ShouldBeTrue();
        var cleaned = OutputCleanup.CleanOwnedOutputs(root, ["bin-c1318"], 0, false, false, createdPaths: [output]);
        cleaned.Refusals.ShouldBeEmpty();
        cleaned.Deleted.ShouldBe([output]);
        Directory.Exists(output).ShouldBeFalse();

        var clockRoot = InitGitRepo();
        var clockOutput = Path.Combine(clockRoot, "bin-c1318");
        SafeWrite.Require(SafeWrite.CreateFreshDirectory(clockOutput, SafeWrite.Under(clockRoot)));
        var stamped = Path.Combine(clockOutput, "app.dll");
        File.WriteAllText(stamped, "COMPILER");
        var created = SafeWrite.FreshRootCreated(clockOutput)!.Value;
        var clockExit = CheckpointFixtures.AfterFileClock(stamped);
        PastKernelClock(clockExit);
        File.WriteAllText(stamped, "TAMPERED");
        var inside = created + (clockExit - created) / 2;
        File.SetCreationTimeUtc(stamped, inside.UtcDateTime);
        File.SetLastWriteTimeUtc(stamped, inside.UtcDateTime);
        SafeWrite.Require(OwnedOutputLedger.Seal(clockOutput, clockExit));
        SafeWrite.MatchesCreation(stamped).ShouldBeFalse();
        var stampedResult = OutputCleanup.CleanOwnedOutputs(clockRoot, ["bin-c1318"], 0, false, false, createdPaths: [clockOutput]);
        stampedResult.Refusals.ShouldBe(["output-ledger-mismatch; left in place: " + stamped]);
        stampedResult.Deleted.ShouldBeEmpty();
        File.ReadAllText(stamped).ShouldBe("TAMPERED");

        var daclRoot = InitGitRepo();
        var daclOutput = Path.Combine(daclRoot, "bin-c1318");
        SafeWrite.Require(SafeWrite.CreateFreshDirectory(daclOutput, SafeWrite.Under(daclRoot)));
        var daclExit = SafeWrite.FreshRootCreated(daclOutput)!.Value.AddMinutes(1);
        OutputCustody.For(daclOutput, daclExit).ShouldNotBeNull();
        GrantWorld(daclOutput);
        OutputCustody.For(daclOutput, daclExit).ShouldBeNull();
    }

    // CARD-1318 D-1: CopyFile keeps the source NTFS change time. A file copied into the fresh
    // root from an older file is adopted and deleted when its creation time is inside the window.
    [Test]
    public void windows_copied_old_change_time_is_adopted()
    {
        Antiphon.Tests.Scripts.WindowsUnitSkipRoster.SkipOnLinux(nameof(OutputCleanupContractTests), nameof(windows_copied_old_change_time_is_adopted));

        var root = InitGitRepo();
        var old = Path.Combine(root, "package.dll");
        File.WriteAllText(old, "PACKAGE");
        var ancient = DateTime.UtcNow.AddDays(-30);
        File.SetCreationTimeUtc(old, ancient);
        File.SetLastWriteTimeUtc(old, ancient);
        var oldChanged = OutputCustody.Stat(old)!.Value.Changed;
        for (var i = 0; i < 50 && DateTimeOffset.UtcNow <= oldChanged; i++)
            Thread.Sleep(20);

        var output = Path.Combine(root, "bin-c1318");
        SafeWrite.Require(SafeWrite.CreateFreshDirectory(output, SafeWrite.Under(root)));
        var copied = Path.Combine(output, "package.dll");
        File.Copy(old, copied);
        var rootCreated = SafeWrite.FreshRootCreated(output)!.Value;
        var copiedStat = OutputCustody.Stat(copied)!.Value;
        (copiedStat.Changed < rootCreated).ShouldBeTrue("copy kept a change time from before the root");
        var copyCreated = new DateTimeOffset(DateTime.SpecifyKind(File.GetCreationTimeUtc(copied), DateTimeKind.Utc));
        (copyCreated >= rootCreated).ShouldBeTrue("copy creation is not before the root");
        var exited = CheckpointFixtures.AfterFileClock(copied);
        (copyCreated <= exited).ShouldBeTrue("copy creation is not after the observed exit");
        SafeWrite.Require(OwnedOutputLedger.Seal(output, exited));
        SafeWrite.MatchesCreation(copied).ShouldBeTrue();
        var cleaned = OutputCleanup.CleanOwnedOutputs(root, ["bin-c1318"], 0, false, false, createdPaths: [output]);
        cleaned.Refusals.ShouldBeEmpty();
        cleaned.Deleted.ShouldBe([output]);
        Directory.Exists(output).ShouldBeFalse();
        File.ReadAllText(old).ShouldBe("PACKAGE");
    }

    // CARD-1318 (c): FileShare.None across the first stat, released inside the retry bound, is adopted.
    // A holder kept for the whole bound stays unrecorded and cleanup refuses. The holder is released
    // from the retry observer at a fixed attempt inside CheckpointNativeIo's sharing-violation bound,
    // not by a sleeping thread that a loaded host can start late (round 5 flake).
    [Test]
    public void windows_sharing_violation_retries_then_adopts()
    {
        Antiphon.Tests.Scripts.WindowsUnitSkipRoster.SkipOnLinux(nameof(OutputCleanupContractTests), nameof(windows_sharing_violation_retries_then_adopts));

        var root = InitGitRepo();
        var output = Path.Combine(root, "bin-c1318");
        SafeWrite.Require(SafeWrite.CreateFreshDirectory(output, SafeWrite.Under(root)));
        var payload = Path.Combine(output, "app.dll");
        File.WriteAllText(payload, "COMPILER");
        var exited = CheckpointFixtures.AfterFileClock(payload);
        const int releaseAttempt = 8;
        (CheckpointNativeIo.CustodySharingViolationAttempts > releaseAttempt).ShouldBeTrue("release must sit inside the sharing retry");
        var hold = new FileStream(payload, FileMode.Open, FileAccess.Read, FileShare.None);
        var retries = 0;
        CheckpointNativeIo.SharingViolationRetryObserver.Value = (path, attempt) =>
        {
            // AsyncLocal scopes the observer to this flow; the name picks the held payload.
            if (!string.Equals(Path.GetFileName(path), "app.dll", StringComparison.OrdinalIgnoreCase))
                return;
            retries = attempt;
            if (attempt == releaseAttempt)
                hold.Dispose();
        };
        try
        {
            SafeWrite.Require(OwnedOutputLedger.Seal(output, exited));
        }
        finally
        {
            CheckpointNativeIo.SharingViolationRetryObserver.Value = null;
            hold.Dispose();
        }

        retries.ShouldBe(releaseAttempt, "the first stat met the holder and retried until it was released");

        SafeWrite.MatchesCreation(payload).ShouldBeTrue();
        var adopted = OutputCleanup.CleanOwnedOutputs(root, ["bin-c1318"], 0, false, false, createdPaths: [output]);
        adopted.Refusals.ShouldBeEmpty();
        adopted.Deleted.ShouldBe([output]);

        var heldRoot = InitGitRepo();
        var heldOutput = Path.Combine(heldRoot, "bin-c1318");
        SafeWrite.Require(SafeWrite.CreateFreshDirectory(heldOutput, SafeWrite.Under(heldRoot)));
        var heldPayload = Path.Combine(heldOutput, "app.dll");
        File.WriteAllText(heldPayload, "COMPILER");
        var heldExit = CheckpointFixtures.AfterFileClock(heldPayload);
        using (new FileStream(heldPayload, FileMode.Open, FileAccess.Read, FileShare.None))
            SafeWrite.Require(OwnedOutputLedger.Seal(heldOutput, heldExit));
        SafeWrite.MatchesCreation(heldPayload).ShouldBeFalse();
        var refused = OutputCleanup.CleanOwnedOutputs(heldRoot, ["bin-c1318"], 0, false, false, createdPaths: [heldOutput]);
        refused.Refusals.ShouldBe(["output-ledger-mismatch; left in place: " + heldPayload]);
        refused.Deleted.ShouldBeEmpty();
        File.ReadAllText(heldPayload).ShouldBe("COMPILER");
    }

    private static void GrantWorld(string directory)
    {
        var info = new DirectoryInfo(directory);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.ReadAndExecute,
            InheritanceFlags.None,
            PropagationFlags.None,
            AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateHardLinkW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr security);

    private static void Junction(string link, string target)
    {
        var start = new ProcessStartInfo("cmd.exe");
        foreach (var arg in new[] { "/d", "/c", "mklink", "/J", link, target })
            start.ArgumentList.Add(arg);
        var result = CheckpointFixtureProcess.Run(start, 30_000);
        result.Exit.ShouldBe(0, result.Stdout + result.Stderr);
    }

    // ctime (NTFS change time on Windows) comes from a coarse kernel clock that lags the precise
    // UtcNow stamp: wait until it has passed the stamp so a later write is unambiguously after it
    // (one tick is the disclosed custody boundary). rc run a6410818 profile-1543 adopted a Windows
    // stamp-back written inside that tick.
    private void PastKernelClock(DateTimeOffset stamp)
    {
        var probe = Path.Combine(TempDir(), "clock");
        for (var i = 0; i < 400; i++)
        {
            File.WriteAllText(probe, i.ToString());
            if (OutputCustody.Stat(probe)!.Value.Changed > stamp) return;
            Thread.Sleep(5);
        }
        throw new TimeoutException("kernel clock did not pass the exit stamp");
    }

    private string InitGitRepo()
    {
        var root = TempDir();
        Git(root, "init", "-b", "card1199");
        return root;
    }

    // Fixture setup: the common setup commands run in process (FixtureGitInProcess), anything else in a git child.
    private static void Git(string root, params string[] args)
    {
        if (FixtureGitInProcess.TryRun(root, args) is null)
            CheckpointFixtureProcess.Git(root, args);
    }
}

using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

// CARD-1733: the C1339 real-git fixture's own guards, in process on its C# twin (ReleaseGateGitFixture). Unit 15 of
// 2026-11-22-remaining-ps1-to-csharp.md deleted scripts/test-release-gate.ps1 and the PowerShell fixtures these cases ran
// (scripts/fixtures/c1733-allocator.ps1, c1339-fixture-state.ps1 and the adapter c1339-release-git.ps1); the rows keep their
// names. Dropped with them: C1733_NativeMetadata (it counted PowerShell provider cmdlet calls inside
// Assert-C1339ContainedPath; ReleaseGateGitFixture.AssertContained reads File.GetAttributes, with no provider to count) and
// SharedSeed's seed-built-once row. Unit 14 had already dropped C1733_ReservationFinally, C1733_SnapshotWork
// and SharedSeed's clone-fresh-authority row with the promoter's PowerShell snapshot.
[Category("Slow")]
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class C1733AllocatorFixtureTests
{
    [Test]
    public void Boundaries_and_changed_links_are_checked_fresh()
    {
        using var fx = NightlyFixture.Create("c1733-boundaries");
        var rows = new NightlyCaseRows();
        var root = fx.PathOf("root");
        var path = Path.Combine(root, "child");
        Directory.CreateDirectory(path);
        ReleaseGateGitFixture.AssertContained(root, path);
        ReleaseGateGitFixture.AssertContained(root, Path.Combine(path, "absent", "leaf"));
        rows.Check(Refusal(() => ReleaseGateGitFixture.AssertContained(root, root + "-sibling" + Path.DirectorySeparatorChar + "leaf")) == "fixture-path-outside-root", "C1733 sibling-prefix");
        rows.Check(Refusal(() => ReleaseGateGitFixture.AssertContained(root, root)) == "fixture-path-outside-root", "C1733 root-boundary");
        // Replace a previously accepted ancestor. Fresh metadata must observe the link.
        Directory.Delete(path);
        var target = fx.PathOf("target");
        Directory.CreateDirectory(target);
        EvidenceLinks.Owned(path, target);
        rows.Check(Refusal(() => ReleaseGateGitFixture.AssertContained(root, Path.Combine(path, "absent", "leaf"))) == "fixture-linked-path", "C1733 changed-ancestor-link");
        var alias = fx.PathOf("aliases", "alias");
        Directory.CreateDirectory(fx.PathOf("aliases"));
        EvidenceLinks.Owned(alias, root);
        rows.Check(Refusal(() => ReleaseGateGitFixture.AssertContained(Path.Combine(alias, "nested"), Path.Combine(alias, "nested", "absent"))) == "fixture-linked-path",
            "C1733 above-root-link");
        var dangling = Path.Combine(root, "dangling");
        var danglingTarget = fx.PathOf("dangling-target");
        Directory.CreateDirectory(danglingTarget);
        EvidenceLinks.Owned(dangling, danglingTarget);
        Directory.Delete(danglingTarget);
        rows.Check(Refusal(() => ReleaseGateGitFixture.AssertContained(root, dangling)) == "fixture-linked-path", "C1733 dangling-link");
        rows.ShouldAllPass(5, "C1733 sibling-prefix", "C1733 root-boundary", "C1733 changed-ancestor-link", "C1733 above-root-link", "C1733 dangling-link");
    }

    [Test]
    public void Shared_seed_keeps_recipients_private()
    {
        // Two fixtures never share a recipient: a tag on one's remote, a release in one's GitHub store and one's fault file
        // leave the other's untouched, and their roots and release card routes differ.
        var rows = new NightlyCaseRows();
        using var a = ReleaseGateGitFixture.Create();
        using var b = ReleaseGateGitFixture.Create();
        var bStore = b.Fx.GitHub.State();
        a.AddTag(a.FinalTag, a.Head);
        a.Fx.GitHub.Seed(new FakeReleaseGitHub.StoredRelease { Id = "private", TagName = "private" });
        a.SetRead("refs/tags/" + a.FinalTag, push: "before");
        var remote = b.LocalGit(["show-ref", "--verify", "--hash", "refs/tags/" + b.FinalTag], remote: true, allowAbsent: true);
        rows.Check(b.Fx.GitHub.State() == bStore && remote.Length == 0 && b.Faults == null && a.Root != b.Root && a.Fx.CardApi.Url != b.Fx.CardApi.Url,
            "C1733 private-recipients", "remote=" + remote + " roots=" + a.Root + "|" + b.Root);
        rows.ShouldAllPass(1, "C1733 private-recipients");
    }

    [Test]
    public void The_observers_read_what_git_reads()
    {
        // The cases compare recipients read in process; git's own answers are the reference.
        using var fx = ReleaseGateGitFixture.Create();
        fx.AddTag("annotated", fx.B);
        fx.AddTag("refs/tags/annotated", fx.C);
        fx.LocalGit(["tag", "lightweight", fx.C], remote: true);
        fx.LocalGit(["tag", "-a", "of-a-tag", "annotated", "-m", "fixture"], remote: true);
        fx.LocalGit(["tag", "-a", "local", fx.B, "-m", "fixture"]);
        fx.LocalGit(["pack-refs", "--all"], remote: true);
        fx.AddTag("loose", fx.Head);

        foreach (var tag in new[] { "annotated", "refs/tags/annotated", "lightweight", "of-a-tag", "loose" })
            fx.Peel(tag).ShouldBe(fx.LocalGit(["rev-parse", "--verify", "refs/tags/" + tag + "^{}"], remote: true), tag);
        fx.Peel("lightweight").ShouldBe(fx.C);
        fx.Peel("absent").ShouldBeEmpty();
        string[] listing = ["for-each-ref", "--format=%(refname):%(objectname)", "refs/tags"];
        fx.RecipientState().ShouldBe(string.Join("\n", fx.LocalGit(listing, remote: true), fx.LocalGit(listing), fx.Fx.GitHub.State()));
        Should.Throw<InvalidOperationException>(() => fx.PreReleaseState()).Message.ShouldBe("fixture-prerelease-tag-absent");
        fx.AddTag(fx.PreTag, fx.Head);
        fx.PreReleaseState().ShouldBe(fx.LocalGit(["show-ref", "--verify", "--hash", "refs/tags/" + fx.PreTag], remote: true) + "/" + fx.Head + "/" + fx.Fx.GitHub.State());
    }

    [Test]
    public void A_copy_has_everything_the_built_fixture_had_under_its_own_root()
    {
        using var first = ReleaseGateGitFixture.CreatePromotion();
        using var second = ReleaseGateGitFixture.CreatePromotion();
        // One case's changes never reach the next copy.
        File.Delete(first.PublicationsPath);
        first.LocalGit(["update-ref", "-d", "refs/tags/" + first.PreTag], remote: true);
        using var third = ReleaseGateGitFixture.CreatePromotion();

        foreach (var fx in new[] { second, third })
        {
            fx.LocalGit(["fsck", "--strict"]);
            fx.LocalGit(["fsck", "--strict"], remote: true);
            fx.LocalGit(["status", "--porcelain", "--untracked-files=no"]).ShouldBeEmpty();
            fx.LocalGit(["rev-parse", "HEAD"]).ShouldBe(fx.B);
            fx.Peel(fx.PreTag).ShouldBe(fx.Head);
            File.Exists(fx.PublicationsPath).ShouldBeTrue();
            ReleaseGateFixture.Str(ReleaseGateFixture.ReadObject(fx.Fx.GreenPath)["summaryPath"]).ShouldBe(fx.Fx.SummaryPath);
        }
    }

    private static string Refusal(Action action)
    {
        try { action(); }
        catch (InvalidOperationException e) { return e.Message; }
        return "accepted";
    }
}

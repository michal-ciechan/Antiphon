using System.Text;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class EvidenceGitFixtureTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Anchored_fixture_reads_the_complete_tree_from_a_cold_partial_clone(bool evidenceAlreadyPresent)
    {
        await using var full = await EvidenceGitFixture.CreateAsync();
        // The historical outside blob must differ from the fixture's own outside.txt.
        await full.PutAsync("outside.txt", "historic"u8.ToArray());
        var report = await full.PutAsync(".antiphon/report.md", "report"u8.ToArray());
        var anchor = await full.CommitIndexAsync([full.Base]);
        await full.GitAsync("update-ref", "refs/heads/master", anchor);
        await full.GitAsync("config", "uploadpack.allowFilter", "true");
        var expected = await full.TreeAsync(anchor);
        var cold = Path.Combine(full.Root, "cold");
        await full.GitAsync("clone", "--no-local", "--no-checkout", "--filter=blob:none", "--", full.Repo, cold);
        var missing = await full.GitAsync("-C", cold, "rev-list", "--objects", "--no-object-names",
            "--missing=print", "--no-walk", anchor);
        foreach (var entry in expected)
            missing.ShouldContain("?" + entry.Oid, Case.Sensitive, entry.Path);
        if (evidenceAlreadyPresent)
            await full.GitAsync("-C", cold, "cat-file", "-s", report);

        await using var borrowed = await EvidenceGitFixture.CreateAsync(anchored: true, source: cold, anchor: anchor);
        (await borrowed.GitAsync("ls-tree", "-rl", anchor)).ShouldNotContain("BAD");
        (await borrowed.TreeAsync(anchor)).ShouldBe(expected);
    }

    [Test]
    public async Task C1051_DisposeAsync_RemovesReadOnlyGitObject()
    {
        var fixture = await EvidenceGitFixture.CreateAsync();
        var root = fixture.Root;
        try
        {
            var oid = await fixture.PutAsync("read-only.txt", Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("N")));
            var ownedObject = Path.Combine(fixture.Repo, ".git", "objects", oid[..2], oid[2..]);
            File.Exists(ownedObject).ShouldBeTrue("c1051-local-git-object-exists");
            File.SetAttributes(ownedObject, File.GetAttributes(ownedObject) | FileAttributes.ReadOnly);
            File.GetAttributes(ownedObject).HasFlag(FileAttributes.ReadOnly)
                .ShouldBeTrue("c1051-git-object-read-only");

            await Should.NotThrowAsync(async () => await fixture.DisposeAsync(), "c1051-dispose-read-only");
            Directory.Exists(root).ShouldBeFalse("c1051-owned-root-removed");
            await Should.NotThrowAsync(async () => await fixture.DisposeAsync(), "c1051-missing-root-tolerated");
            Directory.Exists(root).ShouldBeFalse("c1051-owned-root-removed");
        }
        finally
        {
            if (Directory.Exists(root)) StartRefGit.DeleteDirectory(root);
        }
    }
}

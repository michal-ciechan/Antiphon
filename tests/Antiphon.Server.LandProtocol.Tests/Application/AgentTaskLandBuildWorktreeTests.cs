using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// The land worktree is where the incremental verification build runs, so its unchanged files must keep their write
/// times: MSBuild recompiles a project whose sources are newer than its output, whatever their content. Real git.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class AgentTaskLandBuildWorktreeTests
{
    [Test]
    public async Task A_land_from_an_older_base_rewrites_only_files_with_a_net_change()
    {
        await using var s = await Scene.CreateAsync();
        var before = s.Stamps();

        (await s.H.RunAsync()).ShouldBe(LandRunResult.Complete);

        var op = (await s.H.OperationAsync()).ShouldNotBeNull();
        op.Publication.ShouldBe(LandPublicationOutcome.Landed);
        op.RebaseStartedAt.ShouldNotBeNull("the source starts from an older base, so this land rebases");
        op.LandWorktreePath.ShouldBe(s.Land);
        (await s.HeadAsync(s.Land)).ShouldBe(op.RebasedSourceSha, "the build ran on the candidate");
        File.Exists(Path.Combine(s.Land, "feature.txt")).ShouldBeTrue();
        s.Rewritten(before).ShouldBe([], "no file of the previous candidate changed content");
        s.H.Verifier.Invocations.ShouldHaveSingleItem().Worktree.ShouldBe(s.Land);
    }

    [Test]
    public async Task A_second_land_of_the_same_change_rewrites_nothing()
    {
        // The re-land after a failed verification: the land worktree already holds this very tree.
        await using var s = await Scene.CreateAsync();
        s.H.Verifier.Passed = false;
        (await s.H.RunAsync()).ShouldBe(LandRunResult.Complete);
        var refused = (await s.H.OperationAsync()).ShouldNotBeNull();
        refused.LastReason.ShouldBe("verification_failed");
        var before = s.Stamps();
        before.Keys.ShouldContain("feature.txt");

        s.H.Verifier.Passed = true;
        await s.H.RepostAsync();
        await s.H.RunAsync();

        var landed = (await s.H.OperationAsync()).ShouldNotBeNull();
        landed.Id.ShouldNotBe(refused.Id);
        landed.Publication.ShouldBe(LandPublicationOutcome.Landed);
        s.Rewritten(before).ShouldBe([]);
    }

    [Test]
    public async Task A_conflicting_rebase_leaves_the_land_worktree_untouched()
    {
        await using var s = await Scene.CreateAsync(conflict: true);
        var before = s.Stamps();
        var head = await s.HeadAsync(s.Land);

        await s.H.RunAsync();

        var op = (await s.H.OperationAsync()).ShouldNotBeNull();
        op.Phase.ShouldBe(LandPhase.Refused);
        op.LastReason.ShouldBe("rebase_conflict");
        (await s.HeadAsync(s.Land)).ShouldBe(head);
        s.Rewritten(before).ShouldBe([]);
        var rebase = ILandWorkspace.RebasePathFor(s.Land);
        (await s.H.Fixture.RequiredAsync(rebase, "status", "--porcelain")).ShouldBeEmpty("the conflict was aborted");
        (await s.H.Fixture.Git.HasActiveSequencerAsync(rebase, CancellationToken.None)).ShouldBeFalse();
    }

    [Test]
    public async Task A_file_left_by_a_killed_build_is_gone_before_the_same_commit_builds_again()
    {
        // The source already sits on master, so its rebase is a no-op and the re-land builds the same commit.
        await using var s = await Scene.CreateAsync(onMaster: true);
        s.H.Verifier.Passed = false;
        await s.H.RunAsync();
        var refused = (await s.H.OperationAsync()).ShouldNotBeNull();
        refused.LastReason.ShouldBe("verification_failed");
        var left = Path.Combine(s.Land, "Leftover.cs");
        await File.WriteAllTextAsync(left, "class Leftover { }\n");
        var before = s.Stamps();

        s.H.Verifier.Passed = true;
        bool? present = null;
        s.H.Verifier.Barrier = () => { present = File.Exists(left); return Task.CompletedTask; };
        await s.H.RepostAsync();
        await s.H.RunAsync();

        var landed = (await s.H.OperationAsync()).ShouldNotBeNull();
        landed.Id.ShouldNotBe(refused.Id);
        landed.Publication.ShouldBe(LandPublicationOutcome.Landed);
        landed.RebasedSourceSha.ShouldBe(refused.RebasedSourceSha);
        present.ShouldBe(false, "the build must see only the commit it publishes");
        s.Rewritten(before).ShouldBe(["Leftover.cs"], "the reset to the same commit keeps every write time");
    }

    [Test]
    public async Task A_lock_met_while_the_land_worktree_moves_keeps_the_candidate_and_the_resume_cleans_up()
    {
        await using var s = await Scene.CreateAsync();
        string? lockPath = null;
        s.H.Fixture.Git.BeforeCommand = async (directory, args) =>
        {
            // The probe after the reset: the land worktree already stands at the candidate.
            if (lockPath is null && LandingGit.PathsEqual(directory, s.Land) && args.Contains("--git-path")
                && args.Contains("index.lock") && File.Exists(Path.Combine(s.Land, "feature.txt")))
            {
                lockPath = "";
                lockPath = Path.Combine((await s.H.Fixture.RequiredAsync(s.Land, "rev-parse", "--absolute-git-dir")).Trim(), "index.lock");
                await File.WriteAllBytesAsync(lockPath, []);
                File.SetLastWriteTimeUtc(lockPath, DateTime.UtcNow - TimeSpan.FromHours(1));
            }
            return null;
        };
        await s.H.RunAsync();

        var held = (await s.H.OperationAsync()).ShouldNotBeNull();
        held.LastReason.ShouldBe(GitIndexLock.StaleCode);
        held.Phase.ShouldBe(LandPhase.Prepared, "a lock never discards the prepared candidate");
        held.PushStartedAt.ShouldBeNull();
        s.H.Verifier.Calls.ShouldBe(0);
        (await s.HeadAsync(s.Land)).ShouldBe(held.RebasedSourceSha);

        File.Delete(lockPath.ShouldNotBeNull());
        var left = Path.Combine(s.Land, "Leftover.cs");
        await File.WriteAllTextAsync(left, "class Leftover { }\n");
        bool? present = null;
        s.H.Verifier.Barrier = () => { present = File.Exists(left); return Task.CompletedTask; };
        await s.H.RepostAsync();
        await s.H.RunAsync();

        var landed = (await s.H.OperationAsync()).ShouldNotBeNull();
        landed.Id.ShouldBe(held.Id, "the same operation resumes");
        landed.Publication.ShouldBe(LandPublicationOutcome.Landed);
        landed.VerifiedSourceSha.ShouldBe(held.RebasedSourceSha);
        present.ShouldBe(false, "a resumed build must see only the commit it publishes");
    }

    [Test]
    public async Task A_failed_move_of_the_land_worktree_refuses_and_publishes_nothing()
    {
        await using var s = await Scene.CreateAsync();
        var target = (await s.H.Fixture.RequiredAsync(s.H.Fixture.Remote, "rev-parse", "refs/heads/master")).Trim();
        var failed = 0;
        s.H.Fixture.Git.BeforeCommand = (directory, args) =>
        {
            if (args[0] != "reset" || !LandingGit.PathsEqual(directory, s.Land)) return Task.FromResult<LandingGitResult?>(null);
            failed++;
            return Task.FromResult<LandingGitResult?>(new(128, "", "fatal: injected reset failure"));
        };

        await s.H.RunAsync();

        failed.ShouldBe(1);
        var op = (await s.H.OperationAsync()).ShouldNotBeNull();
        op.Phase.ShouldBe(LandPhase.Refused);
        op.LastReason.ShouldBe("land_worktree_reset_failed");
        op.PushStartedAt.ShouldBeNull();
        s.H.Verifier.Calls.ShouldBe(0);
        (await s.H.Fixture.RequiredAsync(s.H.Fixture.Remote, "rev-parse", "refs/heads/master")).Trim().ShouldBe(target);
    }

    private sealed class Scene : IAsyncDisposable
    {
        public LandingSafetyHarness H { get; } = new();
        public string Land { get; private set; } = "";

        /// <summary>The source is one commit on the seed. Master has since changed <c>keep.txt</c> and added
        /// <c>later.txt</c>, and the land worktree stands at that master, as the previous land left it.
        /// With <paramref name="onMaster"/> master has not moved.</summary>
        public static async Task<Scene> CreateAsync(bool conflict = false, bool onMaster = false)
        {
            var s = new Scene();
            try
            {
                await s.H.InitializeAsync();
                if (conflict) await File.WriteAllTextAsync(Path.Combine(s.H.Fixture.Source, "keep.txt"), "source side\n");
                await s.H.AddSourceAsync();
                var repository = s.H.Fixture.Repository;
                if (!onMaster)
                {
                    await File.WriteAllTextAsync(Path.Combine(repository, "keep.txt"), "changed on master\n");
                    await File.WriteAllTextAsync(Path.Combine(repository, "later.txt"), "added on master\n");
                    await s.H.Fixture.RequiredAsync(repository, "add", ".");
                    await s.H.Fixture.RequiredAsync(repository, "commit", "-m", "master moves on");
                    await s.H.Fixture.RequiredAsync(repository, "push", "origin", "HEAD:refs/heads/master");
                }
                var workspace = s.H.Services.GetRequiredService<ILandWorkspace>();
                s.Land = workspace.PathFor(await s.H.Fixture.Git.CommonDirectoryAsync(repository, CancellationToken.None));
                (await workspace.EnsureAsync(repository, s.Land, await s.HeadAsync(repository), null, CancellationToken.None))
                    .Reason.ShouldBeNull();
                return s;
            }
            catch { await s.DisposeAsync(); throw; }
        }

        public async Task<string> HeadAsync(string checkout) =>
            (await H.Fixture.RequiredAsync(checkout, "rev-parse", "HEAD")).Trim();

        /// <summary>Every tracked file's write time. Git replaces a file it updates, so a rewrite always moves it.</summary>
        public Dictionary<string, DateTime> Stamps() => Directory.GetFiles(Land)
            .Where(path => Path.GetFileName(path) != ".git")
            .ToDictionary(path => Path.GetFileName(path), File.GetLastWriteTimeUtc);

        public string[] Rewritten(Dictionary<string, DateTime> before)
        {
            var after = Stamps();
            return before.Where(file => !after.TryGetValue(file.Key, out var now) || now != file.Value)
                .Select(file => file.Key).Order().ToArray();
        }

        public ValueTask DisposeAsync() => H.DisposeAsync();
    }
}

using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// What the guarded removal decides, on the in-memory Git; no case starts a process. The cases that need a real
/// repository are in <see cref="AgentTaskLandRemovalMatrixTests"/>, a change inside one inspection is tested on
/// <see cref="LandingGit"/> itself, and the contract test holds the in-memory Git to the real one.
/// </summary>
[Category("Integration")]
public sealed class AgentTaskLandRemovalControlledTests
{
    [Test]
    [Arguments(1, "staged")]
    [Arguments(1, "unstaged")]
    [Arguments(1, "untracked")]
    [Arguments(1, ".antiphon/report.md")]
    [Arguments(1, ".claude/settings.json")]
    [Arguments(1, "bin-private/settings.local.json")]
    [Arguments(1, "detach")]
    [Arguments(1, "switch")]
    [Arguments(1, "advance")]
    [Arguments(1, "metadata")]
    [Arguments(1, "registration")]
    [Arguments(2, "staged")]
    [Arguments(2, "unstaged")]
    [Arguments(2, "untracked")]
    [Arguments(2, ".antiphon/report.md")]
    [Arguments(2, ".claude/settings.json")]
    [Arguments(2, "bin-private/settings.local.json")]
    [Arguments(2, "detach")]
    [Arguments(2, "switch")]
    [Arguments(2, "advance")]
    [Arguments(2, "metadata")]
    [Arguments(2, "registration")]
    public async Task C448_V18_LowLevelRemovalRechecksAtBothContentBoundaries(int reading, string change)
    {
        await using var h = new LandingProtocolHarness();
        var (op, source) = await InterruptedAtCleanupAsync(h);
        await using var lease = await LeaseAsync(h);
        var seen = 0;
        string? file = null;
        var index = "";
        var retained = source;
        h.Git.BeforeInspection = async () =>
        {
            if (++seen != reading) return;
            switch (change)
            {
                case "detach": await h.Git.RequiredAsync(h.Git.Source, "checkout", "--detach"); break;
                case "switch": await h.Git.RequiredAsync(h.Git.Source, "checkout", "-b", "new-owner"); break;
                case "advance":
                    await h.Git.RequiredAsync(h.Git.Source, "commit", "--allow-empty", "-m", "new owner");
                    (retained = h.Git.SourceHead).ShouldNotBe(source);
                    break;
                case "metadata":
                    await using (var db = h.CreateContext())
                    {
                        var task = await db.AgentTasks.SingleAsync(t => t.Id == h.Git.TaskId);
                        task.WorktreeBranch = "another-recorded-source";
                        await db.SaveChangesAsync();
                    }
                    break;
                case "registration": await h.Git.RequiredAsync(h.Git.Repository, "worktree", "lock", h.Git.Source); break;
                default:
                    file = Path.Combine(h.Git.Source, change switch { "staged" or "unstaged" => "keep.txt", "untracked" => "new.txt", _ => change });
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    await File.WriteAllTextAsync(file, "new owner bytes\n");
                    if (change == "staged") await h.Git.RequiredAsync(h.Git.Source, "add", "keep.txt");
                    break;
            }
            index = await h.Git.RequiredAsync(h.Git.Source, "ls-files", "--stage", "-z");
        };
        h.Git.Trace.Clear();

        var removed = await h.Worktrees.TryRemoveAsync(Request(h, op, source, lease), CancellationToken.None);

        h.Git.BeforeInspection = null;
        seen.ShouldBe(reading, "a change refuses at its own boundary, before another inspection");
        removed.IsClean.ShouldBeFalse();
        h.Git.Trace.ShouldNotContain(a => a.Contains("remove") || a[0] == "update-ref" && a.Contains("-d"));
        Directory.Exists(h.Git.Source).ShouldBeTrue();
        if (file is not null) (await File.ReadAllBytesAsync(file)).ShouldBe("new owner bytes\n"u8.ToArray());
        (await h.Git.RequiredAsync(h.Git.Source, "ls-files", "--stage", "-z")).ShouldBe(index);
        LandingGit.ParseRegistrations(await h.Git.RequiredAsync(h.Git.Repository, "worktree", "list", "--porcelain", "-z"))
            .ShouldContain(r => LandingGit.PathsEqual(r.Path, h.Git.Source));
        h.Git.SourceHead.ShouldBe(retained);
        (await h.OperationAsync())!.RemoteConfirmedAt.ShouldBe(op.RemoteConfirmedAt);
        await h.Git.AssertRemoteSourceAsync();
    }

    [Test]
    [Arguments("valid")]
    [Arguments("missing-receipt")]
    [Arguments("task")]
    [Arguments("repository")]
    [Arguments("path")]
    [Arguments("git-directory")]
    [Arguments("source-ref")]
    [Arguments("source-sha")]
    [Arguments("target-sha")]
    [Arguments("target-ref")]
    [Arguments("forged-lease")]
    [Arguments("missing-lease")]
    [Arguments("disposed-lease")]
    [Arguments("unconfirmed")]
    [Arguments("operation-namespace")]
    [Arguments("destination")]
    [Arguments("schema")]
    [Arguments("inactive")]
    [Arguments("cleanup-intent")]
    [Arguments("local-purpose")]
    public async Task C448_V36_DirectRemovalRequiresEveryAuthorityCoordinate(string variant)
    {
        await using var h = new LandingProtocolHarness();
        var (op, source) = await InterruptedAtCleanupAsync(h);
        await using var lease = await LeaseAsync(h);
        var request = Request(h, op, source, lease);
        request = variant switch
        {
            "missing-receipt" => request with { LandingId = Guid.NewGuid() },
            "task" => request with { Source = request.Source with { TaskId = Guid.NewGuid() } },
            "repository" => request with { Source = request.Source with { RepositoryPath = h.Git.Remote } },
            "path" => request with { Source = request.Source with { WorktreePath = Path.Combine(h.Git.Root, "trees", "other") } },
            "git-directory" => request with { GitDirectory = Path.Combine(h.Git.Repository, ".git") },
            "source-ref" => request with { Source = request.Source with { SourceFullRef = "refs/heads/equal-sha" } },
            "source-sha" => request with { ExpectedSourceSha = h.Git.SeedSha },
            "target-sha" => request with { ExpectedTargetSha = source },
            "target-ref" => request with { Source = request.Source with { TargetFullRef = "refs/heads/equal-sha" } },
            "forged-lease" => request with { Lease = new ForgedLease(op.CommonDirectory) },
            "missing-lease" => request with { Lease = null! },
            "local-purpose" => request with { Purpose = WorktreeRemovalPurpose.LocalMerge },
            _ => request,
        };
        if (variant == "disposed-lease") await lease.DisposeAsync();
        if (variant is "destination" or "schema" or "inactive" or "cleanup-intent" or "unconfirmed" or "operation-namespace")
        {
            await using var db = h.CreateContext();
            var receipt = await db.AgentTaskLandings.SingleAsync(o => o.Id == op.Id);
            if (variant == "destination") receipt.DestinationFullRef = "refs/heads/equal-sha";
            if (variant == "schema") receipt.SchemaVersion = 999;
            if (variant == "inactive") receipt.Active = false;
            if (variant == "cleanup-intent") receipt.CleanupStartedAt = null;
            if (variant == "unconfirmed") receipt.RemoteConfirmedAt = null;
            if (variant == "operation-namespace") receipt.RecoveryRefPrefix = $"refs/antiphon/land/{receipt.TaskId:N}/{Guid.NewGuid():N}";
            await db.SaveChangesAsync();
        }
        h.Git.SetPin("refs/heads/equal-sha", source);
        h.Git.Trace.Clear();

        var removed = await h.Worktrees.TryRemoveAsync(request, CancellationToken.None);

        removed.IsClean.ShouldBe(variant == "valid", "only the exact current, committed authority may delete this checkout");
        if (variant == "valid")
        {
            h.Git.Trace.Single(a => a.Contains("worktree") && a.Contains("remove"))
                .ShouldBe(["worktree", "remove", "--registration-only", h.Git.Source]);
            h.Git.Trace.Single(a => a[0] == "update-ref" && a.Contains("-d"))
                .ShouldBe(["update-ref", "--no-deref", "-d", h.Git.SourceRef, source]);
        }
        else
        {
            h.Git.Trace.ShouldNotContain(a => a.Contains("remove") || a.Contains("-d"));
            (await File.ReadAllBytesAsync(Path.Combine(h.Git.Source, "feature.txt"))).ShouldBe("valuable feature\n"u8.ToArray());
            h.Git.Refs[h.Git.SourceRef].ShouldBe(source);
        }
        h.Git.Refs["refs/heads/equal-sha"].ShouldBe(source);
        await h.Git.AssertRemoteSourceAsync();
    }

    [Test]
    [Arguments("remove-error")]
    [Arguments("remove-timeout")]
    [Arguments("windows-file-handle")]
    [Arguments("branch-moved")]
    [Arguments("registration-error")]
    public async Task C448_V20_LastRemovalBoundaryPreservesEveryRemainingComponent(string variant)
    {
        if (variant == "windows-file-handle" && !OperatingSystem.IsWindows())
            throw new TUnit.Core.Exceptions.SkipTestException("Windows sharing semantics required");
        await using var h = new LandingProtocolHarness();
        var (op, source) = await InterruptedAtCleanupAsync(h);
        await using var lease = await LeaseAsync(h);
        var request = Request(h, op, source, lease);
        var drops = 0;
        var fired = false;
        var retained = source;
        using var heldFile = variant == "windows-file-handle"
            ? new FileStream(Path.Combine(h.Git.Source, "feature.txt"), FileMode.Open, FileAccess.Read, FileShare.Read) : null;
        h.Git.BeforeCommand = (_, args) =>
        {
            if (args.Contains("worktree") && args.Contains("remove"))
            {
                if (variant == "remove-error") return Fire(new(128, "", "fixture_remove_error"));
                if (variant == "remove-timeout") { fired = true; throw new TimeoutException("fixture_remove_timeout"); }
            }
            if (drops > 0 && variant == "registration-error" && args.Contains("worktree") && args.Contains("list"))
                return Fire(new(128, "", "fixture_registration_error"));
            if (!fired && variant == "branch-moved" && args[0] == "update-ref" && args.Contains("-d"))
            {
                retained = h.Git.SeedCommit(source, source);
                h.Git.SetPin(h.Git.SourceRef, retained);
                return Fire(null);
            }
            return Task.FromResult<LandingGitResult?>(null);

            Task<LandingGitResult?> Fire(LandingGitResult? answer) { fired = true; return Task.FromResult(answer); }
        };
        h.Git.AfterCommand = (_, args, result) =>
        {
            if (result.Succeeded && args.Contains("worktree") && args.Contains("remove")) drops++;
            return Task.CompletedTask;
        };
        h.Git.Trace.Clear();

        var removed = await h.Worktrees.TryRemoveAsync(request, CancellationToken.None);

        h.Git.BeforeCommand = null;
        if (variant == "windows-file-handle")
        {
            // The held file now refuses the move-aside, before the administrative drop.
            removed.Residue.ShouldBe("worktree_remove_failed");
            h.Git.Trace.ShouldNotContain(a => a.Contains("remove"));
            Directory.Exists(op.GitDirectory).ShouldBeTrue();
            Directory.Exists(WorktreeSetAside.SetAsidePath(h.Git.Source)).ShouldBeFalse();
            WorktreeSetAside.Read(op.CommonDirectory, h.Git.Source).ShouldBeNull();
        }
        else fired.ShouldBeTrue("the designated destructive boundary must be reached");
        removed.IsClean.ShouldBeFalse();
        h.Git.Trace.ShouldNotContain(a => a.Contains("--force") || a.Contains("prune"));
        if (variant != "branch-moved") h.Git.Trace.ShouldNotContain(a => a[0] == "update-ref" && a.Contains("-d"));
        h.Git.Refs[h.Git.SourceRef].ShouldBe(retained, "a refused or failed component must retain the source branch, including a raced newer tip");
        if (variant is "remove-error" or "remove-timeout" or "windows-file-handle")
            (await File.ReadAllBytesAsync(Path.Combine(h.Git.Source, "feature.txt"))).ShouldBe("valuable feature\n"u8.ToArray(),
                "failed ordinary removal must preserve the remaining bytes without recursive fallback");
        if (variant == "registration-error")
        {
            drops.ShouldBe(1);
            Directory.Exists(op.GitDirectory).ShouldBeFalse();
            Directory.Exists(h.Git.Source).ShouldBeFalse();
            var aside = WorktreeSetAside.SetAsidePath(h.Git.Source);
            (await File.ReadAllBytesAsync(Path.Combine(aside, "feature.txt"))).ShouldBe("valuable feature\n"u8.ToArray());
            WorktreeSetAside.Read(op.CommonDirectory, h.Git.Source).ShouldNotBeNull();
            var recovered = await h.Worktrees.TryRemoveAsync(request, CancellationToken.None);
            recovered.IsClean.ShouldBeTrue(recovered.Residue);
            Directory.Exists(aside).ShouldBeFalse();
            WorktreeSetAside.Read(op.CommonDirectory, h.Git.Source).ShouldBeNull();
            drops.ShouldBe(1);
        }
        await h.Git.AssertRemoteSourceAsync();
    }

    /// <summary>A published land that stopped right after it saved its intent to clean up.</summary>
    private static async Task<(AgentTaskLanding Operation, string Source)> InterruptedAtCleanupAsync(LandingProtocolHarness h)
    {
        await h.InitializeAsync();
        var source = await h.AddSourceAsync();
        (h.Fault.Phase, h.Fault.AfterCommit) = (LandPhase.CleanupStarted, true);
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        return ((await h.OperationAsync()).ShouldNotBeNull(), source);
    }

    private static async Task<RepositoryLease> LeaseAsync(LandingProtocolHarness h) =>
        (await h.Services.GetRequiredService<IRepositoryMutationLease>().TryAcquireAsync(h.Git.Repository, CancellationToken.None))
            .ShouldNotBeNull();

    private static WorktreeRemovalRequest Request(LandingProtocolHarness h, AgentTaskLanding op, string source, RepositoryLease lease) =>
        new(WorktreeRemovalPurpose.Publication,
            new LandSourceCoordinates(h.Git.TaskId, h.Git.Repository, h.Git.Source, h.Git.SourceRef, h.Git.TargetRef),
            op.CommonDirectory, op.GitDirectory, source, op.TargetBeforeSha, op.Id, lease);

    private sealed class ForgedLease(string common) : RepositoryLease
    {
        public override string CommonDirectory => common;
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

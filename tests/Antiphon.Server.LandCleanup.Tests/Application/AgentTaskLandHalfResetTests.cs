using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class AgentTaskLandHalfResetTests
{
    [Test]
    public Task C1715_Initial_adoption_preserves_untrusted_status_reason() =>
        AssertUntrustedStatusAfterResetAsync(resume: false);

    [Test]
    public Task C1715_Resumed_adoption_preserves_untrusted_status_reason() =>
        AssertUntrustedStatusAfterResetAsync(resume: true);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C1715_Post_reset_status_error_preserves_diagnostic(bool resume)
    {
        await using var fixture = new LandHalfResetFixture();
        var h = fixture.Harness;
        var (_, reviewed, evidence) = await fixture.SeedReviewedDescendantAsync();
        var request = await h.RequestAsync(expectedSourceSha: reviewed, reviewEvidenceId: evidence,
            recoverReviewedSource: true);
        fixture.Interceptor.RequestId = request.RequestId;
        if (resume)
        {
            await Should.ThrowAsync<DbUpdateConcurrencyException>(() => h.RunQueuedAsync());
            await h.SweepAsync();
        }
        fixture.Boundary.ThrowConflict = false;
        var resets = 0;
        var failures = 0;
        h.Fixture.Git.AfterCommand = (directory, args, result) =>
        {
            if (directory == h.Fixture.Source && args[0] == "reset" && result.Succeeded) resets++;
            return Task.CompletedTask;
        };
        h.Fixture.Git.BeforeCommand = (directory, args) =>
        {
            if (directory != h.Fixture.Source || GitSubcommand.Of(args) != "status" || resets == 0)
                return Task.FromResult<Antiphon.Server.Application.Dtos.LandingGitResult?>(null);
            failures++;
            return Task.FromResult<Antiphon.Server.Application.Dtos.LandingGitResult?>(
                new(128, "", "private-status-error /private/config") { WroteStandardError = true });
        };

        await h.RunQueuedAsync();

        resets.ShouldBe(1);
        failures.ShouldBe(1);
        await using var db = h.CreateContext();
        var row = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == request.RequestId);
        row.SourceRefusalReason.ShouldBe("adopt_local_changed");
        row.SourceDiagnosticCommand.ShouldBe("git status --porcelain=v1");
        row.SourceDiagnosticExitCode.ShouldBe(128);
        row.RecoveryAdoptedAt.ShouldBeNull();
        row.SourceAdvanceChildOperation.ShouldBe("source-adopt-reset");
        (await h.OperationAsync()).ShouldBeNull();
        var refusal = await db.AgentTaskEvents.AsNoTracking().SingleAsync(e =>
            e.AgentTaskId == h.Fixture.TaskId && e.Type == AgentTaskEventType.LandRefused);
        refusal.Detail.ShouldContain("command=git status --porcelain=v1");
        refusal.Detail.ShouldContain("exit=128");
        refusal.Detail.ShouldNotContain("Git status wrote to stderr");
        refusal.Detail.ShouldNotContain("private-status-error");
        refusal.Detail.ShouldNotContain("/private/config");
    }

    private static async Task AssertUntrustedStatusAfterResetAsync(bool resume)
    {
        await using var fixture = new LandHalfResetFixture();
        var h = fixture.Harness;
        var (_, reviewed, evidence) = await fixture.SeedReviewedDescendantAsync();
        var request = await h.RequestAsync(expectedSourceSha: reviewed, reviewEvidenceId: evidence,
            recoverReviewedSource: true);
        fixture.Interceptor.RequestId = request.RequestId;
        if (resume)
        {
            await Should.ThrowAsync<DbUpdateConcurrencyException>(() => h.RunQueuedAsync());
            await h.SweepAsync();
        }
        fixture.Boundary.ThrowConflict = false;
        var resets = 0;
        var warnings = 0;
        h.Fixture.Git.AfterCommand = (directory, args, result) =>
        {
            if (directory == h.Fixture.Source && args[0] == "reset" && result.Succeeded) resets++;
            return Task.CompletedTask;
        };
        h.Fixture.Git.BeforeCommand = (directory, args) =>
        {
            if (directory != h.Fixture.Source || GitSubcommand.Of(args) != "status" || resets == 0)
                return Task.FromResult<Antiphon.Server.Application.Dtos.LandingGitResult?>(null);
            warnings++;
            // Deliberately non-English and unrelated to a specific warning pattern. Any stderr counts.
            return Task.FromResult<Antiphon.Server.Application.Dtos.LandingGitResult?>(
                new(0, "", "avertissement: marqueur-prive /private/config") { WroteStandardError = true });
        };

        await h.RunQueuedAsync();

        resets.ShouldBe(1, "reach the post-reset inspection at the selected land site");
        warnings.ShouldBe(1);
        await using var db = h.CreateContext();
        var row = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == request.RequestId);
        row.SourceRefusalReason.ShouldBe("status_untrusted");
        row.RecoveryAdoptedAt.ShouldBeNull();
        row.SourceAdvanceChildOperation.ShouldBe("source-adopt-reset");
        (await h.OperationAsync()).ShouldBeNull("the refusal still precedes publication");
        var refusal = await db.AgentTaskEvents.AsNoTracking().SingleAsync(e =>
            e.AgentTaskId == h.Fixture.TaskId && e.Type == AgentTaskEventType.LandRefused);
        refusal.Detail.ShouldContain("status_untrusted");
        refusal.Detail.ShouldContain("Git status wrote to stderr; worktree cleanliness could not be verified.");
        refusal.Detail.ShouldNotContain("marqueur-prive");
        refusal.Detail.ShouldNotContain("/private/config");
        h.Fixture.Git.Commands.ShouldNotContain(c => c.Arguments[0] == "push"
            && c.Arguments.Any(a => a.Contains(":refs/heads/master", StringComparison.Ordinal)));
    }

    internal static string PorcelainPath(string path) => path.Replace('\\', '/');

    [Test]
    public void Windows_registration_path_matches_git_porcelain()
    {
        var porcelain = "worktree C:/fixture/trees/moved-source\nHEAD " + new string('a', 40) + "\n";
        porcelain.ShouldContain(PorcelainPath(@"C:\fixture\trees\moved-source"));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C954_IgnoredResidueAllowsHalfResetPublication(bool freshRequest)
    {
        await using var fixture = new LandHalfResetFixture();
        var h = fixture.Harness;
        var (local, reviewed, evidence) = await fixture.SeedReviewedDescendantAsync();
        var first = await h.RequestAsync(expectedSourceSha: reviewed, reviewEvidenceId: evidence,
            recoverReviewedSource: true);
        fixture.Interceptor.RequestId = first.RequestId;
        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => h.RunQueuedAsync());
        var brief = Path.Combine(h.Fixture.Source, ".antiphon", "inbox", "brief.md");
        var obj = Path.Combine(h.Fixture.Source, "obj", "x");
        Directory.CreateDirectory(Path.GetDirectoryName(brief)!);
        Directory.CreateDirectory(Path.GetDirectoryName(obj)!);
        await File.WriteAllTextAsync(brief, "private brief\n");
        await File.WriteAllTextAsync(obj, "private build output\n");
        var exclude = (await h.Fixture.RequiredAsync(h.Fixture.Source, "rev-parse", "--git-path", "info/exclude")).Trim();
        await File.AppendAllTextAsync(Path.GetFullPath(exclude, h.Fixture.Source), "\n.antiphon/\nobj/\n");
        string? alignedHead = null;
        string? preservedBrief = null;
        string? preservedObj = null;
        h.Fixture.Git.AfterCommand = async (directory, args, result) =>
        {
            if (!result.Succeeded || directory != h.Fixture.Source || args.Count == 0 || args[0] != "reset") return;
            alignedHead = (await h.Fixture.RequiredAsync(h.Fixture.Source, "rev-parse", "HEAD")).Trim();
            preservedBrief = await File.ReadAllTextAsync(brief);
            preservedObj = await File.ReadAllTextAsync(obj);
        };
        if (freshRequest) await h.FailAsync(new IOException("interrupted adoption"));
        else await h.SweepAsync();
        var requestId = freshRequest
            ? (await h.RequestAsync(expectedSourceSha: reviewed, reviewEvidenceId: evidence,
                recoverReviewedSource: true)).RequestId
            : first.RequestId;
        await h.RunQueuedAsync();
        await using var db = h.CreateContext();
        var row = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == requestId);
        row.SourceRefusalReason.ShouldBeNull(freshRequest ? "H.FreshIgnoredResidueAccepted" : "H.SameRequestIgnoredResidueAccepted");
        alignedHead.ShouldBe(reviewed, "H.IgnoredResidueHeadAligned");
        preservedBrief.ShouldBe("private brief\n", "H.IgnoredBriefPreserved");
        preservedObj.ShouldBe("private build output\n", "H.IgnoredObjPreserved");
        var op = await h.OperationAsync();
        (op is not null && new AgentTaskLandingState().HasPublication(op))
            .ShouldBeTrue(freshRequest ? "H.FreshIgnoredResiduePublishes" : "H.SameRequestIgnoredResiduePublishes");
    }

    [Test]
    public async Task C883_IgnoredFileDoesNotHalfResetOrdinaryAdoption()
    {
        await using var fixture = new LandHalfResetFixture();
        var h = fixture.Harness;
        var (_, reviewed, evidence) = await fixture.SeedReviewedDescendantAsync();
        var ignored = Path.Combine(h.Fixture.Source, "obj", "build.cache");
        Directory.CreateDirectory(Path.GetDirectoryName(ignored)!);
        await File.WriteAllTextAsync(ignored, "owned cache\n");
        var strictProbes = 0;
        h.Fixture.Git.BeforeCommand = (_, args) =>
        {
            if (args.Count == 0 || args[0] != "check-attr")
                return Task.FromResult<Antiphon.Server.Application.Dtos.LandingGitResult?>(null);
            strictProbes++;
            return Task.FromResult<Antiphon.Server.Application.Dtos.LandingGitResult?>(
                new Antiphon.Server.Application.Dtos.LandingGitResult(128, "", "strict_inspector_unexpected"));
        };
        string? alignedTree = null;
        h.Fixture.Git.AfterCommand = async (directory, args, result) =>
        {
            if (result.Succeeded && directory == h.Fixture.Source && args.Count > 0 && args[0] == "reset")
                alignedTree = (await h.Fixture.RequiredAsync(h.Fixture.Source, "write-tree")).Trim();
        };
        var request = await h.RequestAsync(expectedSourceSha: reviewed, reviewEvidenceId: evidence,
            recoverReviewedSource: true);
        await h.RunQueuedAsync();
        await using var db = h.CreateContext();
        var row = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == request.RequestId);
        row.SourceRefusalReason.ShouldBeNull("H.IgnoredOrdinaryAdoptionLands");
        strictProbes.ShouldBe(0, "H.OrdinaryAdoptionSkipsStrictInspector");
        alignedTree.ShouldNotBeNull("H.IgnoredOrdinaryResetReached");
        alignedTree.ShouldBe((await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", reviewed + "^{tree}")).Trim(),
                "H.IgnoredOrdinaryIndexAligned");
        var op = await h.OperationAsync();
        (op is not null && new AgentTaskLandingState().HasPublication(op))
            .ShouldBeTrue("H.IgnoredOrdinaryPublicationConfirmed");
    }

    [Test]
    public async Task C883_StaleIndexSizeCrLfRewriteRefusesBeforeAdoption()
    {
        await using var fixture = new LandHalfResetFixture();
        var h = fixture.Harness;
        var (local, reviewed, evidence) = await fixture.SeedReviewedDescendantAsync();
        await h.Fixture.RequiredAsync(h.Fixture.Source, "config", "core.autocrlf", "true");
        var file = Path.Combine(h.Fixture.Source, "feature.txt");
        var lf = await File.ReadAllTextAsync(file);
        var crlf = lf.Replace("\n", "\r\n", StringComparison.Ordinal);
        await File.WriteAllTextAsync(file, crlf);
        new FileInfo(file).Length.ShouldBeGreaterThan(System.Text.Encoding.UTF8.GetByteCount(lf),
            "H.StaleIndexSizeFixtureHasLongerWorktreeBytes");
        (await h.Fixture.Git.RunAsync(h.Fixture.Source,
            ["diff", "--quiet", local, "--"], CancellationToken.None)).ExitCode
            .ShouldBe(0, "H.StaleIndexSizeNormalizedDiffIsClean");
        (await h.Fixture.RequiredAsync(h.Fixture.Source, "status", "--porcelain=v1", "--untracked-files=all"))
            .ShouldContain(" M feature.txt", customMessage: "H.StaleIndexSizeStatusIsDirty");

        var request = await h.RequestAsync(expectedSourceSha: reviewed, reviewEvidenceId: evidence,
            recoverReviewedSource: true);
        await h.RunQueuedAsync();
        await using var db = h.CreateContext();
        (await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == request.RequestId))
            .SourceRefusalReason.ShouldBe("source_dirty", "H.StaleIndexSizeRefusedBeforeAdoption");
        (await h.Fixture.RequiredAsync(h.Fixture.Source, "rev-parse", "HEAD")).Trim()
            .ShouldBe(local, "H.StaleIndexSizeLeavesOldHead");
        (await File.ReadAllTextAsync(file)).ShouldBe(crlf, "H.StaleIndexSizePreservesBytes");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C883_FilemodeFalseExecutableAdoptsAndRepairs(bool interrupted)
    {
        await using var fixture = new LandHalfResetFixture();
        var h = fixture.Harness;
        var (_, reviewed, evidence) = await fixture.SeedReviewedDescendantAsync(executable: true);
        await h.Fixture.RequiredAsync(h.Fixture.Source, "config", "core.filemode", "false");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.Combine(h.Fixture.Source, "run.sh"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var first = await h.RequestAsync(expectedSourceSha: reviewed, reviewEvidenceId: evidence,
            recoverReviewedSource: true);
        if (interrupted)
        {
            fixture.Interceptor.RequestId = first.RequestId;
            var conflict = await Should.ThrowAsync<DbUpdateConcurrencyException>(() => h.RunQueuedAsync());
            await h.FailAsync(conflict);
            first = await h.RequestAsync(expectedSourceSha: reviewed, reviewEvidenceId: evidence,
                recoverReviewedSource: true);
        }
        await h.RunQueuedAsync();
        await using var db = h.CreateContext();
        var row = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == first.RequestId);
        row.SourceRefusalReason.ShouldBeNull(interrupted ? "H.FilemodeFalseRepairLands" : "H.FilemodeFalseAdoptionLands");
        var op = await h.OperationAsync();
        (op is not null && new AgentTaskLandingState().HasPublication(op))
            .ShouldBeTrue(interrupted ? "H.FilemodeFalseRepairPublishes" : "H.FilemodeFalseAdoptionPublishes");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C883_FreshRequestRepairsPinnedAncestor(bool adoption)
    {
        await using var fixture = new LandHalfResetFixture();
        var (local, reviewed, evidence, oldRequest) = await InterruptedAsync(fixture, adoption: adoption);
        var h = fixture.Harness;
        var next = await h.RequestAsync(expectedSourceSha: reviewed, reviewEvidenceId: evidence,
            recoverReviewedSource: !adoption, adoptFromTaskId: fixture.AdoptionSourceId);
        next.RequestId.ShouldNotBe(oldRequest, "H.FreshRequestHasNewIdentity");
        string? alignedTree = null;
        h.Fixture.Git.AfterCommand = async (directory, args, result) =>
        {
            if (result.Succeeded && directory == h.Fixture.Source && args.Count > 0 && args[0] == "reset")
                alignedTree = (await h.Fixture.RequiredAsync(h.Fixture.Source, "write-tree")).Trim();
        };
        await h.RunQueuedAsync();
        await using var db = h.CreateContext();
        var row = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == next.RequestId);
        row.RecoveryWitnessRequestId.ShouldBe(oldRequest, "H.WitnessIsDurable");
        row.RecoveryLocalBeforeSha.ShouldBe(local, "H.OldTipIsPinned");
        alignedTree.ShouldNotBeNull("H.ResetAlignedBeforeCleanup");
        alignedTree.ShouldBe((await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", reviewed + "^{tree}")).Trim(),
                "H.IndexAlignedToReviewedSource");
        if (adoption)
        {
            (await h.Fixture.RequiredAsync(fixture.AdoptionSourcePath!, "rev-parse", "HEAD")).Trim().ShouldBe(reviewed, "H.SeparateSourceHeadPreserved");
            (await File.ReadAllTextAsync(Path.Combine(fixture.AdoptionSourcePath!, "feature.txt"))).ShouldBe("reviewed feature\n", "H.SeparateSourceBytesPreserved");
        }
        var op = await h.OperationAsync();
        (op is not null && new AgentTaskLandingState().HasPublication(op))
            .ShouldBeTrue("H.FreshPublicationConfirmed");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C883_UntrackedAndIgnoredArePreserved(bool ignored)
    {
        await using var fixture = new LandHalfResetFixture();
        var (_, reviewed, evidence, _) = await InterruptedAsync(fixture, bulk: true);
        var h = fixture.Harness;
        var relative = "added-00.txt";
        var file = Path.Combine(h.Fixture.Source, relative);
        if (ignored)
        {
            var exclude = (await h.Fixture.RequiredAsync(h.Fixture.Source,
                "rev-parse", "--git-path", "info/exclude")).Trim();
            await File.AppendAllTextAsync(Path.GetFullPath(exclude, h.Fixture.Source), "\nadded-00.txt\n");
        }
        await File.WriteAllTextAsync(file, "real sentinel\n");
        var next = await h.RequestAsync(expectedSourceSha: reviewed, reviewEvidenceId: evidence,
            recoverReviewedSource: true);
        await h.RunQueuedAsync();
        (await File.ReadAllTextAsync(file)).ShouldBe("real sentinel\n",
            ignored ? "H.IgnoredObstructionPreserved" : "H.UntrackedObstructionPreserved");
        await using var db = h.CreateContext();
        var row = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == next.RequestId);
        row.SourceRefusalReason.ShouldBe("source_dirty",
            ignored ? "H.IgnoredObstructionRefused" : "H.UntrackedObstructionRefused");
        h.Fixture.Git.Commands.ShouldNotContain(x => x.Directory == h.Fixture.Source
            && x.Arguments.Length > 0 && x.Arguments[0] == "reset", "H.ObstructedCheckoutNotReset");
    }

    [Test]
    public async Task C883_An_ignored_file_that_appears_between_two_proofs_refuses_the_reset()
    {
        await using var fixture = new LandHalfResetFixture();
        var h = fixture.Harness;
        var (_, reviewed, evidence, _) = await InterruptedAsync(fixture, bulk: true);
        var sentinel = Path.Combine(h.Fixture.Source, "added-00.txt");
        var exclude = (await h.Fixture.RequiredAsync(h.Fixture.Source, "rev-parse", "--git-path", "info/exclude")).Trim();
        await File.AppendAllTextAsync(Path.GetFullPath(exclude, h.Fixture.Source), "\nadded-00.txt\n");
        var cuts = 0;
        var attributeProbes = 0;
        h.Fixture.Git.AfterCommand = async (_, args, result) =>
        {
            if (args[0] == "check-attr") attributeProbes++;
            if (args[0] != "cat-file" || !result.Succeeded || cuts != 0) return;
            cuts++;
            await File.WriteAllTextAsync(sentinel, "late ignored obstruction\n");
        };
        var next = await h.RequestAsync(expectedSourceSha: reviewed, reviewEvidenceId: evidence, recoverReviewedSource: true);
        await h.RunQueuedAsync();
        cuts.ShouldBe(1, "H.IgnoredContentChangedAfterFirstListing");
        attributeProbes.ShouldBe(2, "H.FinalProofResampledIgnoredContent");
        await using var db = h.CreateContext();
        (await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == next.RequestId)).SourceRefusalReason.ShouldBe("source_dirty", "H.LateIgnoredObstructionRefused");
        (await File.ReadAllTextAsync(sentinel)).ShouldBe("late ignored obstruction\n");
        AssertNoResetOrPublication(h);
    }

    [Test]
    [Arguments("live-request")]
    [Arguments("unknown-request")]
    [Arguments("live-journal")]
    [Arguments("unknown-journal")]
    public async Task C883_UncertainPriorChildRefuses(string variant)
    {
        await using var fixture = new LandHalfResetFixture();
        var h = fixture.Harness;
        var (local, reviewed, evidence, oldId) = await InterruptedAsync(fixture);
        var journalCase = variant.EndsWith("journal", StringComparison.Ordinal);
        if (!journalCase) await using (var db = h.CreateContext())
        {
            var old = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == oldId);
            old.SourceAdvanceChildProcessId = 883939;
            old.SourceAdvanceChildStartTicks = 883939;
            await db.SaveChangesAsync();
        }
        var custody = new LandHalfResetFixture.CustodyGit(Path.Combine(h.Fixture.Root, "home"), h.Fixture.TaskId)
        { ChildAlive = variant.StartsWith("live", StringComparison.Ordinal) ? true : null };
        h.GitOverride = custody;
        h.ConfigureServices = sc => Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<Antiphon.Server.Application.Interfaces.IRepositoryMutationLease>(sc, new Antiphon.Server.Infrastructure.Git.RepositoryMutationLease(custody));
        await h.RestartServicesAsync();
        Antiphon.Server.Infrastructure.Git.RepositoryChildJournal? journal = null;
        if (journalCase)
        {
            journal = await Antiphon.Server.Infrastructure.Git.RepositoryChildJournal.BeginAsync(h.Fixture.Repository, CancellationToken.None);
            await journal.StartedAsync(883939, 883939, CancellationToken.None); // Synthetic identity; the injected interface supplies liveness, no process starts.
        }
        try
        {
        var next = await h.RequestAsync(expectedSourceSha: reviewed, reviewEvidenceId: evidence, recoverReviewedSource: true);
        await h.RunQueuedAsync();
        await using var verify = h.CreateContext();
        var refused = await verify.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == next.RequestId);
        if (journalCase)
        {
            custody.LivenessReads.ShouldBe(0, "H.HeldLockRefusesWithoutPidRead");
            refused.State.ShouldBe(LandRequestState.Held, "H.JournalFencesAdmission");
            refused.HoldReasonCode.ShouldBe("repository_mutation_lease_busy");
            var common = await custody.CommonDirectoryAsync(h.Fixture.Repository, CancellationToken.None);
            (await Antiphon.Server.Infrastructure.Git.RepositoryChildJournal.HasUnfinishedAsync(common, custody, CancellationToken.None)).ShouldBeTrue("H.JournalPreserved");
        }
        else
        {
            custody.LivenessReads.ShouldBeGreaterThan(0, "H.PriorChildLivenessActuallyRead");
            refused.SourceRefusalReason.ShouldBe("interrupted_process_requires_inspection", "H.UncertainPriorChildRefused");
            (await verify.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == oldId)).SourceAdvanceChildProcessId.ShouldBe(883939);
        }
        (await h.Fixture.RequiredAsync(h.Fixture.Source, "write-tree")).Trim()
            .ShouldBe((await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", local + "^{tree}")).Trim());
        custody.Commands.ShouldNotContain(x => (x.Arguments[0] == "reset" || x.Arguments[0] == "clean" || x.Arguments[0] == "push"), "H.UncertainChildNoMutationOrKill");
        (await h.OperationAsync()).ShouldBeNull();
        }
        finally { journal?.NotStarted(); } // Only synthetic fixture custody; no child was created.
    }

    private static void AssertNoResetOrPublication(LandingSafetyHarness h)
    {
        h.Fixture.Git.Commands.Where(x => x.Arguments[0] == "reset").Select(x => string.Join(" ", x.Arguments)).ToArray().ShouldBeEmpty("H.NoResetOnRefusal");
        h.Fixture.Git.Commands.ShouldNotContain(x => x.Arguments[0] == "push" && x.Arguments.Any(a => a.Contains(":refs/heads/master", StringComparison.Ordinal)), "H.NoTargetPublicationOnRefusal");
    }

    private static async Task<(string Local, string Reviewed, Guid Evidence, Guid RequestId)> InterruptedAsync(
        LandHalfResetFixture fixture, bool bulk = false, bool sameRequest = false, bool equivalentOldTip = false, bool adoption = false)
    {
        var h = fixture.Harness;
        var (local, reviewed, evidence) = await fixture.SeedReviewedDescendantAsync(bulk, equivalentOldTip: equivalentOldTip, adoption: adoption);
        var first = await h.RequestAsync(expectedSourceSha: reviewed, reviewEvidenceId: evidence,
            recoverReviewedSource: !adoption, adoptFromTaskId: fixture.AdoptionSourceId);
        fixture.Interceptor.RequestId = first.RequestId;
        var conflict = await Should.ThrowAsync<DbUpdateConcurrencyException>(() => h.RunQueuedAsync());
        fixture.Boundary.Reached.ShouldBe(1, "H.HistoricalCutReached");
        if (sameRequest) await h.SweepAsync();
        else await h.FailAsync(conflict);
        return (local, reviewed, evidence, first.RequestId);
    }

    [Test]
    public async Task C883_A_checkout_moved_before_the_reset_is_refused()
    {
        await using var fixture = new LandHalfResetFixture();
        var h = fixture.Harness;
        var (_, reviewed, evidence) = await fixture.SeedReviewedDescendantAsync();
        var first = await h.RequestAsync(expectedSourceSha: reviewed, reviewEvidenceId: evidence, recoverReviewedSource: true);
        fixture.Interceptor.RequestId = first.RequestId;
        fixture.Boundary.ThrowConflict = false;
        var marker = "";
        fixture.Boundary.BeforeRefMove = async () =>
        {
            marker = Path.Combine(h.Fixture.Root, "trees", "moved-source");
            await h.Fixture.RequiredAsync(h.Fixture.Repository, "worktree", "move", h.Fixture.Source, marker);
        };
        await h.RunQueuedAsync();
        fixture.Boundary.BeforeRefReached.ShouldBe(1, "H.IdentityFinalBoundaryReached");
        await using var db = h.CreateContext();
        var row = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == first.RequestId);
        row.SourceRefusalReason.ShouldNotBeNull("H.ChangedIdentityRefused");
        Directory.Exists(marker).ShouldBeTrue("H.ChangedRegistrationPreserved");
        (await File.ReadAllTextAsync(Path.Combine(marker, "feature.txt"))).ShouldBe("valuable feature\n");
        (await h.Fixture.RequiredAsync(h.Fixture.Repository, "worktree", "list", "--porcelain")).ShouldContain(PorcelainPath(marker), customMessage: "H.ChangedRegistrationStillRegistered");
        AssertNoResetOrPublication(h);
    }

    [Test]
    public async Task C883_An_ordinary_land_never_asks_for_the_recovery_proof()
    {
        // Ordinary land publishes its branch and leaves dirty checkout residue without recovery probes.
        await using var ordinary = new LandingSafetyHarness();
        await ordinary.InitializeAsync();
        await ordinary.AddSourceAsync();
        await File.WriteAllTextAsync(Path.Combine(ordinary.Fixture.Source, "feature.txt"), "ordinary real edit\n");
        var probes = 0;
        ordinary.Fixture.Git.BeforeCommand = (_, args) =>
        {
            if (args[0] == "check-attr") probes++;
            return Task.FromResult<Antiphon.Server.Application.Dtos.LandingGitResult?>(null);
        };
        await ordinary.RequestAsync();
        await ordinary.RunQueuedAsync();
        probes.ShouldBe(0, "H.OrdinaryLandSkipsRecoveryProof");
        var op = (await ordinary.OperationAsync()).ShouldNotBeNull();
        new AgentTaskLandingState().HasPublication(op).ShouldBeTrue("H.OrdinaryDirtyCheckoutPublishes");
        op.Cleanup.ShouldNotBe(LandCleanupStatus.Complete, "H.OrdinaryDirtyCheckoutRetained");
        await ordinary.RequestCleanupRetryAsync(op.Id);
        await ordinary.RunQueuedAsync();
        probes.ShouldBe(0, "H.CleanupOnlySkipsRecoveryProof");
        (await File.ReadAllTextAsync(Path.Combine(ordinary.Fixture.Source, "feature.txt"))).ShouldBe("ordinary real edit\n");
    }
}

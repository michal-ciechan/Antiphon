using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
[Category("Slow")]
public sealed class AgentTaskLandBoundaryTests
{
    [Test]
    public async Task C448_V25_LocalMergeCannotAdoptACommitAfterItsRebase()
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        string? otherWriter = null;
        var fired = false;
        h.Fixture.Git.AfterCommand = async (_, args, result) =>
        {
            if (fired || !result.Succeeded || !args.Contains("rebase") || args.Contains("--abort")) return;
            fired = true;
            await h.Fixture.RequiredAsync(h.Fixture.Source, "commit", "--allow-empty", "-m", "another local child writer");
            otherWriter = (await h.Fixture.RequiredAsync(h.Fixture.Source, "rev-parse", "HEAD")).Trim();
        };
        await using var scope = h.Services.CreateAsyncScope();
        await using var db = h.CreateContext();
        var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == h.Fixture.TaskId);
        h.Fixture.Git.Trace.Clear();
        var result = await scope.ServiceProvider.GetRequiredService<DelegationWorktreeService>()
            .TryMergeBackAsync(task, CancellationToken.None);
        fired.ShouldBeTrue();
        result.Result.ShouldBe(DelegationWorktreeService.MergeResult.Failed,
            "local merge must refuse a commit created after its owned rebase result");
        Directory.Exists(h.Fixture.Source).ShouldBeTrue();
        h.Fixture.Git.Trace.ShouldNotContain(a => a.Contains("--ff-only") || a.Contains("remove") || a[0] == "push");
        (await h.Fixture.RequiredAsync(h.Fixture.Source, "rev-parse", "HEAD")).Trim().ShouldBe(otherWriter);
        (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", h.Fixture.TargetRef)).Trim().ShouldBe(h.Fixture.SeedSha);
        await h.Fixture.AssertRemoteSourceAsync();
    }

    [Test]
    public async Task C448_V32_RebaseConfigurationCannotStashOrRewriteUnrelatedRefs()
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var source = await h.AddSourceAsync();
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "branch", "other-owner", source);
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "commit", "--allow-empty", "-m", "different base");
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "push", "origin", h.Fixture.TargetRef);
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "config", "rebase.autoStash", "true");
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "config", "rebase.updateRefs", "true");
        h.Fixture.Git.Trace.Clear();
        await h.RunAsync();
        var rebase = h.Fixture.Git.Trace.Single(a => a.Contains("rebase") && !a.Contains("--abort"));
        rebase.ShouldContain("rebase.autoStash=false");
        rebase.ShouldContain("rebase.updateRefs=false");
        (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", "refs/heads/other-owner")).Trim().ShouldBe(source);
        (await h.Fixture.RequiredAsync(h.Fixture.Repository, "stash", "list")).ShouldBe("");
        var op = (await h.OperationAsync())!;
        op.VerifiedSourceSha.ShouldNotBe(source);
        op.VerificationPassed.ShouldBeTrue();
        op.Cleanup.ShouldBe(LandCleanupStatus.Complete);
        await h.Fixture.AssertRemoteSourceAsync();
    }

    [Test]
    public async Task C448_V36_CreationUsesTheRepositoryLeaseAndThreadsNestedOwnership()
    {
        await using var fixture = new LandingGitFixture();
        await fixture.InitializeAsync();
        var provider = new CountingCreationLease(new Antiphon.Server.Infrastructure.Git.RepositoryMutationLease(fixture.Git));
        var manager = new Antiphon.Server.Infrastructure.Git.WorktreeManager(
            Microsoft.Extensions.Options.Options.Create(new Antiphon.Server.Application.Settings.GitSettings { WorktreeBasePath = Path.Combine(fixture.Root, "trees") }),
            TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<Antiphon.Server.Infrastructure.Git.WorktreeManager>.Instance,
            leases: provider, landingGit: fixture.Git);
        await using var lease = await provider.TryAcquireAsync(fixture.Source, CancellationToken.None);
        lease.ShouldNotBeNull();
        var error = await Should.ThrowAsync<Antiphon.Server.Application.Exceptions.ConflictException>(
            () => manager.CreateAsync(fixture.Repository, "other", "master", CancellationToken.None));
        error.Message.ShouldBe("repository_busy_or_child_recovery_required");
        Directory.Exists(Path.Combine(fixture.Root, "trees", "card-other")).ShouldBeFalse();
        var beforeNested = provider.Acquisitions;
        Antiphon.Server.Application.Dtos.WorktreeInfo? created = null;
        Exception? nestedFailure = null;
        try { created = await manager.CreateAsync(fixture.Repository, "other", "master", lease, CancellationToken.None); }
        catch (Exception ex) { nestedFailure = ex; }
        provider.Acquisitions.ShouldBe(beforeNested, "nested creation must thread the existing lease without a second acquisition request");
        nestedFailure.ShouldBeNull();
        File.Exists(Path.Combine(created.ShouldNotBeNull().Path, "keep.txt")).ShouldBeTrue("nested creation with the original lease must make progress");
        provider.Owns(lease, lease.CommonDirectory).ShouldBeTrue();
        await fixture.AssertRemoteSourceAsync();
    }

    private sealed class CountingCreationLease(Antiphon.Server.Application.Interfaces.IRepositoryMutationLease inner)
        : Antiphon.Server.Application.Interfaces.IRepositoryMutationLease
    {
        public int Acquisitions { get; private set; }
        public Task<Antiphon.Server.Application.Interfaces.RepositoryLease?> TryAcquireAsync(string repository, Antiphon.Server.Application.Interfaces.RepositoryLeaseOwnerTag owner, CancellationToken ct)
        { Acquisitions++; return inner.TryAcquireAsync(repository, owner, ct); }
        public bool Owns(Antiphon.Server.Application.Interfaces.RepositoryLease lease, string commonDirectory)
            => inner.Owns(lease, commonDirectory);
    }
}

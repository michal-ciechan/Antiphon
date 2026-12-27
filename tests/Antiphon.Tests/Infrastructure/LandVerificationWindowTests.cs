using System.Diagnostics;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class LandVerificationWindowTests
{
    private sealed record LegacyMarker(int Schema, Guid Id, string Common, int ProcessId, long StartTicks,
        RepositoryVerificationIdentity Identity);

    private static RepositoryVerificationIdentity Identity(ScratchGitRepo repo) =>
        new(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), new string('a', 40),
            repo.WorktreeRoot, repo.Path, "refs/heads/source", "refs/heads/master");

    [Test]
    public async Task C668_RepairUpgradeAdmitsLegacyMarkerNamingThisServer()
    {
        using var repo = new ScratchGitRepo("c668-upgrade");
        var git = new LandingGit();
        var common = await git.CommonDirectoryAsync(repo.Path, CancellationToken.None);
        var directory = Directory.CreateDirectory(Path.Combine(common, "antiphon"));
        using var server = Process.GetCurrentProcess();
        var marker = new LegacyMarker(1, Guid.NewGuid(), common, server.Id,
            server.StartTime.ToUniversalTime().Ticks - 1, Identity(repo));
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "verification-window.json"), JsonSerializer.Serialize(marker));
        await using var lease = await new RepositoryMutationLease(git).TryAcquireAsync(repo.Path, CancellationToken.None);
        lease.ShouldNotBeNull("a previous coordinator had this PID before the upgrade");
    }

    [Test]
    public async Task C668_RepairRollbackMarkerKeepsLegacyUtcTicks()
    {
        using var repo = new ScratchGitRepo("c668-rollback");
        var git = new LandingGit();
        var leases = new RepositoryMutationLease(git);
        await using var execution = await new LandExecutionLease(git).TryAcquireAsync(repo.Path, CancellationToken.None);
        await using var mutation = await leases.TryAcquireAsync(repo.Path, CancellationToken.None);
        var identity = Identity(repo);
        await using var window = await leases.OpenVerificationWindowAsync(mutation.ShouldNotBeNull(),
            execution.ShouldNotBeNull(), identity, CancellationToken.None);
        var common = mutation.CommonDirectory;
        var bytes = await File.ReadAllBytesAsync(Path.Combine(common, "antiphon", "verification-window.json"));
        var legacy = JsonSerializer.Deserialize<LegacyMarker>(bytes).ShouldNotBeNull();
        legacy.StartTicks.ShouldBeInRange(DateTime.UnixEpoch.Ticks, DateTime.UtcNow.Ticks);
        legacy.ShouldBe(new LegacyMarker(1, window.ShouldNotBeNull().Id, common, Environment.ProcessId, legacy.StartTicks, identity));
        if (OperatingSystem.IsLinux())
            JsonSerializer.Deserialize<JsonElement>(bytes).GetProperty("KernelIdentity").GetString()
                .ShouldBe(RepositoryRecoveryCommand.KernelIdentity(Environment.ProcessId));
    }

    [Test]
    public async Task C668_RepairForeignNamespaceMarkerCannotAdmitAnAbsentPid()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var repo = new ScratchGitRepo("c668-namespace");
        var git = new LandingGit();
        var common = await git.CommonDirectoryAsync(repo.Path, CancellationToken.None);
        var directory = Directory.CreateDirectory(Path.Combine(common, "antiphon"));
        var marker = new
        {
            Schema = 1, Id = Guid.NewGuid(), Common = common, ProcessId = int.MaxValue,
            StartTicks = DateTime.UtcNow.Ticks, Identity = Identity(repo),
            KernelIdentity = RepositoryRecoveryCommand.KernelIdentity(Environment.ProcessId, "pid:[1]")
        };
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "verification-window.json"), JsonSerializer.Serialize(marker));
        await using var lease = await new RepositoryMutationLease(git).TryAcquireAsync(repo.Path, CancellationToken.None);
        lease.ShouldBeNull("the coordinator is not visible from this PID namespace");
    }

    [Test]
    public async Task C1379_LiveVerifierAdmitsOnlyScopedPreflight()
    {
        await using var fixture = new LandingGitFixture();
        await fixture.InitializeAsync();
        await using var child = new LandVerificationWindowHarness();
        var leases = new RepositoryMutationLease(fixture.Git);
        await using var execution = await new LandExecutionLease(fixture.Git)
            .TryAcquireAsync(fixture.Repository, CancellationToken.None);
        execution.ShouldNotBeNull();
        await using var mutation = await leases.TryAcquireAsync(fixture.Repository, CancellationToken.None);
        mutation.ShouldNotBeNull();
        var identity = new RepositoryVerificationIdentity(fixture.TaskId, Guid.NewGuid(), 1, Guid.NewGuid(),
            fixture.SeedSha, fixture.Source, fixture.Repository, fixture.SourceRef, fixture.TargetRef);
        await using var window = await leases.OpenVerificationWindowAsync(mutation, execution, identity, CancellationToken.None);
        window.ShouldNotBeNull();
        var common = mutation.CommonDirectory;
        await mutation.DisposeAsync();
        var verify = child.Verifier.VerifyAsync(fixture.Source, null,
            new(fixture.TaskId, identity.OperationId, identity.RequestId, CommonDirectory: common, WindowId: window.Id),
            CancellationToken.None);
        try
        {
            await child.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await using (var compatible = await leases.TryAcquirePreflightAsync(fixture.Repository,
                             RepositoryPreflight.Fetch(Guid.NewGuid(), fixture.SeedSha),
                             new(null, RepositoryLeasePurposes.StartRefFetch), CancellationToken.None))
                compatible.ShouldNotBeNull("c1379-live-preflight: a matching live verifier must admit the typed fetch");
            await using var ordinary = await leases.TryAcquireAsync(fixture.Repository,
                new(null, RepositoryLeasePurposes.StartRefFetch), CancellationToken.None);
            ordinary.ShouldBeNull("a purpose tag is not a capability");
            await using var foreign = await new RepositoryMutationLease(fixture.Git).TryAcquirePreflightAsync(
                fixture.Repository, RepositoryPreflight.Fetch(Guid.NewGuid(), fixture.SeedSha),
                new(null, RepositoryLeasePurposes.StartRefFetch), CancellationToken.None);
            foreign.ShouldBeNull("another provider has no live window capability");
            await using var secondLand = await new LandExecutionLease(fixture.Git)
                .TryAcquireAsync(fixture.Repository, CancellationToken.None);
            secondLand.ShouldBeNull();
        }
        finally
        {
            child.Release();
            (await verify).Passed.ShouldBeTrue();
        }
        await window.DisposeAsync();
        await using var after = await leases.TryAcquireAsync(fixture.Repository, CancellationToken.None);
        after.ShouldNotBeNull("the joined child and exact closed generation release admission");
    }
}

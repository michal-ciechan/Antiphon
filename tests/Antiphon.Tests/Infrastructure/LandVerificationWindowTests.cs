using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class LandVerificationWindowTests
{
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

    /// <summary>
    /// CARD-0743: the provider that owns the live window names the landing that is building. Every state it cannot
    /// prove healthy (another provider or process, an unfinished child, a closed window's marker) keeps the advice.
    /// </summary>
    [Test]
    public async Task C0743_only_a_proven_healthy_window_names_the_building_landing()
    {
        const string token = "verification_window_active_or_recovery_required";
        await using var fixture = new LandingGitFixture();
        await fixture.InitializeAsync();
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
        async Task<string?> DescribeAsync(RepositoryMutationLease provider) =>
            await provider.DescribeUnavailableAsync(fixture.Repository, CancellationToken.None);

        var healthy = (await DescribeAsync(leases)).ShouldNotBeNull();
        healthy.ShouldStartWith($"the landing of task {DelegationReportFormatter.Short(fixture.TaskId)} is running its verification build or waiting for a build slot, since ");
        healthy.ShouldContain(token);
        healthy.ShouldNotContain("inspect ");
        (await DescribeAsync(leases)).ShouldBe(healthy, "the text is the dedupe key of the hold");
        var held = DispatchHoldDetails.LeaseFenced(healthy);
        DispatchHoldDetails.Classify(held).Class.ShouldBe(ExpectationHoldClass.RepositoryVerification);
        DispatchHoldDetails.ClassOf(held).ShouldBe(DispatchHoldClass.Lease);
        DispatchHoldDetails.LandHolder(held).ShouldBeNull();

        var advice = token + "; inspect " + Path.Combine(common, "antiphon", "verification-window.json");
        (await DescribeAsync(new RepositoryMutationLease(fixture.Git))).ShouldBe(advice, "a copy cannot vouch for the window");

        // A running build journals its own live child under this window. That child is the build, not a fence.
        var build = await RepositoryChildJournal.BeginAsync(fixture.Repository,
            new RepositoryChildTag(fixture.TaskId, "land-verifier", window.Id), CancellationToken.None);
        using (var live = System.Diagnostics.Process.GetCurrentProcess())
            await build.StartedAsync(live, CancellationToken.None);
        (await DescribeAsync(leases)).ShouldBe(healthy, "the window's own live verifier needs no recovery");
        build.StreamsClosed();

        var child = Path.Combine(common, "antiphon", "children", "c0743.json");
        Directory.CreateDirectory(Path.GetDirectoryName(child)!);
        await File.WriteAllTextAsync(child, "{}");
        (await DescribeAsync(leases)).ShouldBe(advice, "an unfinished child still needs the operator");
        File.Delete(child);
        (await DescribeAsync(leases)).ShouldBe(healthy);

        await execution.DisposeAsync();
        (await DescribeAsync(leases)).ShouldBe(advice, "the landing no longer holds its execution lock");
    }
}

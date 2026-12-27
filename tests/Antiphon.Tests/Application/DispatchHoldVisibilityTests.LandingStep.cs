using System.Data.Common;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>CARD-0743: a lease hold behind a landing names the landing's current step and its start.</summary>
public sealed partial class DispatchHoldVisibilityTests
{
    private const string StepMarker = "; landing step: ";

    [Test]
    public async Task C0743_a_hold_behind_a_real_landing_names_each_step_once()
    {
        await using var land = new LandingProtocolHarness();
        await land.InitializeAsync();
        await land.AddSourceAsync();
        await using var world = CreateWorld(land.Schema.ConnectionString, TimeProvider.System,
            land.Services.GetRequiredService<IRepositoryMutationLease>());
        var queued = await SeedWaiterAsync(land);

        // Two dispatcher ticks at every git command of the landing: a step's text must not change within the step.
        var ticks = 0;
        var ticking = false;
        async Task TickTwiceAsync()
        {
            if (ticking) return;
            ticking = true;
            try
            {
                for (var i = 0; i < 2; i++)
                {
                    (await world.Dispatcher.TickAsync(CancellationToken.None)).Dispatched.ShouldBe(0);
                    ticks++;
                }
            }
            finally { ticking = false; }
        }
        land.Git.BeforeCommand = async (_, _) =>
        {
            if (await LandHoldsLeaseAsync(land)) await TickTwiceAsync();
            return null;
        };

        (await land.RunAsync()).ShouldBe(LandRunResult.Complete);

        (await land.OperationAsync()).ShouldNotBeNull().Publication.ShouldBe(LandPublicationOutcome.Landed);
        await using var verify = CreateContext(land.Schema);
        var held = (await HeldAsync(verify, queued.Id)).Select(e => e.Detail)
            .Where(d => d.Contains(" purpose=land ", StringComparison.Ordinal)).ToList();
        held.ShouldAllBe(d => DispatchHoldDetails.LeaseOwnerTaskId(d) == land.Git.TaskId);
        held.Where(d => d.Contains(StepMarker, StringComparison.Ordinal))
            .Select(d => d[(d.IndexOf(StepMarker, StringComparison.Ordinal) + StepMarker.Length)..d.IndexOf(", since ", StringComparison.Ordinal)])
            .ShouldBe([
                "fetching and checking the branches",
                "preparing the land worktree",
                "rebasing onto the target",
                "preparing the verification build",
                "last checks before the push",
                "pushing to the remote",
                "updating the main checkout",
                "cleaning up the task worktree",
            ]);
        ticks.ShouldBeGreaterThan(held.Count * 2, "each step must have been observed more than once");
        held.Count.ShouldBeLessThanOrEqualTo(10, "a landing adds one row per step, not one per tick");
    }

    [Test]
    [Arguments("failure")]
    [Arguments("cancellation")]
    public async Task C0743_a_step_of_a_stopped_landing_is_not_reported_for_the_next_hold(string stop)
    {
        await using var land = new LandingProtocolHarness();
        await land.InitializeAsync();
        await land.AddSourceAsync();
        var leases = land.Services.GetRequiredService<IRepositoryMutationLease>();
        await using var world = CreateWorld(land.Schema.ConnectionString, TimeProvider.System, leases);
        var queued = await SeedWaiterAsync(land);
        using var cancel = new CancellationTokenSource();
        land.Git.BeforeCommand = async (_, arguments) =>
        {
            if (!arguments.Contains("rebase")) return null;
            await world.Dispatcher.TickAsync(CancellationToken.None);
            if (stop == "failure") throw new InvalidOperationException("injected landing failure");
            await cancel.CancelAsync();
            cancel.Token.ThrowIfCancellationRequested();
            return null;
        };

        if (stop == "failure") await Should.ThrowAsync<InvalidOperationException>(() => land.RunAsync());
        else await Should.ThrowAsync<OperationCanceledException>(() => land.RunAsync(cancel.Token));

        // The operation still says it is rebasing. The next holder is a new acquisition of the same task.
        (await land.OperationAsync()).ShouldNotBeNull().Phase.ShouldBe(LandPhase.RebaseStarted);
        (await leases.FindOwnerAsync(land.Git.Repository, CancellationToken.None))!.State
            .ShouldBe(RepositoryLeaseOwnerState.Unknown);
        await using var again = await leases.TryAcquireAsync(land.Git.Repository,
            new RepositoryLeaseOwnerTag(land.Git.TaskId, RepositoryLeasePurposes.Land), CancellationToken.None);
        again.ShouldNotBeNull();
        await world.Dispatcher.TickAsync(CancellationToken.None);

        var owner = (await leases.FindOwnerAsync(land.Git.Repository, CancellationToken.None)).ShouldNotBeNull();
        await using var verify = CreateContext(land.Schema);
        var held = await HeldAsync(verify, queued.Id);
        held.Count.ShouldBe(2);
        held[0].Detail.ShouldContain(StepMarker + "rebasing onto the target, since ");
        held[1].Detail.ShouldBe(DispatchHoldDetails.LeaseHeldByOwner(owner.TaskId, owner.Purpose, owner.AcquiredAt));
    }

    [Test]
    public async Task C0743_the_step_belongs_to_the_landing_that_holds_the_lease()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var t0 = UtcMs();
        var clock = new FakeTimeProvider(new DateTimeOffset(t0, TimeSpan.Zero));
        var lease = new FakeLease { Held = true };
        await using var world = CreateWorld(schema.ConnectionString, clock, lease);
        var (agentId, _) = await ModelAvailabilityDispatcherTests.SeedWarmAgentAsync(
            schema.ConnectionString, workspace.Path);
        var queued = await SeedQueuedAsync(schema, workspace.Path, agentId, t0, repoPath: workspace.Path);
        var pushing = await SeedSucceededAsync(schema, workspace.Path, t0, "pushing land");
        await SeedRunningLandAsync(schema, pushing, t0.AddSeconds(-300));
        await SeedLandingAsync(schema, pushing, LandPhase.PushStarted, t0.AddSeconds(-200));
        var rebasing = await SeedSucceededAsync(schema, workspace.Path, t0, "rebasing land");
        await SeedRunningLandAsync(schema, rebasing, t0.AddSeconds(-90));
        await SeedLandingAsync(schema, rebasing, LandPhase.RebaseStarted, t0.AddSeconds(-40));
        var acquired = new DateTimeOffset(t0.AddSeconds(-100), TimeSpan.Zero);

        async Task<string> HoldAsync(Guid holder, string purpose)
        {
            lease.Owner = new RepositoryLeaseOwner(
                RepositoryLeaseOwnerState.Known, holder, purpose, Guid.NewGuid(), acquired);
            clock.Advance(TimeSpan.FromSeconds(1));
            await world.Dispatcher.TickAsync(CancellationToken.None);
            await using var verify = CreateContext(schema);
            return (await HeldAsync(verify, queued.Id))[^1].Detail;
        }

        string Plain(Guid holder, string purpose) => DispatchHoldDetails.LeaseHeldByOwner(holder, purpose, acquired);

        (await HoldAsync(rebasing.Id, RepositoryLeasePurposes.Land)).ShouldBe(
            Plain(rebasing.Id, RepositoryLeasePurposes.Land).TrimEnd('.')
            + StepMarker + $"rebasing onto the target, since {t0.AddSeconds(-40):O}.");
        // This one's push began under an earlier acquisition (a restart, or another run): no guess.
        (await HoldAsync(pushing.Id, RepositoryLeasePurposes.Land))
            .ShouldBe(Plain(pushing.Id, RepositoryLeasePurposes.Land));
        // The same task may hold the lease for something that is not a landing.
        (await HoldAsync(rebasing.Id, RepositoryLeasePurposes.WorktreeSettlement))
            .ShouldBe(Plain(rebasing.Id, RepositoryLeasePurposes.WorktreeSettlement));
    }

    /// <summary>The step only describes the hold: a failed read of it must not cost the task an admission retry.</summary>
    [Test]
    public async Task C0743_a_failed_step_read_leaves_the_plain_hold()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var t0 = UtcMs();
        var lease = new FakeLease { Held = true };
        var failure = new StepReadFailure();
        await using var world = CreateWorld(schema.ConnectionString,
            new FakeTimeProvider(new DateTimeOffset(t0, TimeSpan.Zero)), lease, interceptor: failure);
        var (agentId, _) = await ModelAvailabilityDispatcherTests.SeedWarmAgentAsync(
            schema.ConnectionString, workspace.Path);
        var queued = await SeedQueuedAsync(schema, workspace.Path, agentId, t0, repoPath: workspace.Path);
        var holder = await SeedSucceededAsync(schema, workspace.Path, t0, "rebasing land");
        await SeedRunningLandAsync(schema, holder, t0.AddSeconds(-90));
        await SeedLandingAsync(schema, holder, LandPhase.RebaseStarted, t0.AddSeconds(-40));
        var acquired = new DateTimeOffset(t0.AddSeconds(-100), TimeSpan.Zero);
        lease.Owner = new RepositoryLeaseOwner(
            RepositoryLeaseOwnerState.Known, holder.Id, RepositoryLeasePurposes.Land, Guid.NewGuid(), acquired);

        var tick = await world.Dispatcher.TickAsync(CancellationToken.None);

        failure.Thrown.ShouldBe(1);
        tick.HeldOnLease.ShouldBe(1);
        await using var verify = CreateContext(schema);
        (await HeldAsync(verify, queued.Id)).ShouldHaveSingleItem().Detail
            .ShouldBe(DispatchHoldDetails.LeaseHeldByOwner(holder.Id, RepositoryLeasePurposes.Land, acquired));
        (await verify.AgentTaskEvents.AsNoTracking().Where(e => e.AgentTaskId == queued.Id)
            .Select(e => e.Type).Distinct().ToListAsync()).ShouldBe([AgentTaskEventType.Held]);
    }

    private sealed class StepReadFailure : DbCommandInterceptor
    {
        public int Thrown { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!command.CommandText.Contains("\"CanonicalAdvanceStartedAt\"", StringComparison.Ordinal)) return ValueTask.FromResult(result);
            Thrown++;
            throw new Npgsql.NpgsqlException("injected step read failure", new TimeoutException());
        }
    }

    private static async Task<bool> LandHoldsLeaseAsync(LandingProtocolHarness land) =>
        await land.Services.GetRequiredService<IRepositoryMutationLease>()
            .FindOwnerAsync(land.Git.Repository, CancellationToken.None) is { State: RepositoryLeaseOwnerState.Known };

    private static async Task<AgentTask> SeedWaiterAsync(LandingProtocolHarness land)
    {
        var (agentId, _) = await ModelAvailabilityDispatcherTests.SeedWarmAgentAsync(
            land.Schema.ConnectionString, land.Git.Repository);
        return await SeedQueuedAsync(land.Schema, land.Git.Repository, agentId, UtcMs(), repoPath: land.Git.Repository);
    }

    private static async Task SeedLandingAsync(
        IsolatedTestSchema schema, AgentTask holder, LandPhase phase, DateTime stepAt)
    {
        var landing = new AgentTaskLanding
        {
            Id = Guid.NewGuid(), TaskId = holder.Id, SchemaVersion = 3, Phase = phase,
            CreatedAt = stepAt, UpdatedAt = stepAt,
            RebaseStartedAt = stepAt, PushStartedAt = phase == LandPhase.PushStarted ? stepAt : null,
        };
        await using var db = CreateContext(schema);
        db.AgentTaskLandings.Add(landing);
        (await db.AgentTasks.SingleAsync(t => t.Id == holder.Id)).ActiveLandingId = landing.Id;
        await db.SaveChangesAsync();
    }
}

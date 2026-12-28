using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(60_000)] // CARD-0824 provisional lifecycle budget; measure the first red/green pair.
public sealed class C0824RefOnlyProvisionTests
{
    [Test]
    public async Task Intent_precedes_git_and_never_creates_identity()
    {
        await using var f = await RefOnlySyncFixture.CreateAsync(producerSeed: true);
        // A fresh ordinary task has neither a recorded workspace nor a branch.
        // The fixture's other task/ref is a decoy that the producer must preserve.
        var id = Guid.NewGuid();
        var task = new Antiphon.Server.Domain.Entities.AgentTask
        {
            Id = id, RootTaskId = id, Workspace = WorkspaceMode.Worktree,
            RunnerId = "fixture-runner", Role = AgentTaskRole.Plan,
            RepoPath = f.Git.Desktop, WorkingDirectory = f.Git.Desktop,
            WorktreeBaseRequestedRef = f.Git.Baseline,
        };
        f.Db.AgentTasks.Add(task);
        await f.Db.SaveChangesAsync();
        var registrations = await f.Git.RunAsync(f.Git.Desktop, "worktree", "list", "--porcelain");
        var inventory = await f.InventoryAsync();
        await using var lease = await f.Git.Leases.TryAcquireAsync(f.Git.Desktop, default);
        lease.ShouldNotBeNull();
        var context = await Producer(f).PlanAsync(task, lease!, default);

        context.Kind.ShouldBe(DesktopWorkspaceKind.RefOnly, "new intent is persisted as RefOnly before ref creation");
        await using var reader = new Antiphon.Server.Infrastructure.Data.AppDbContext(
            TestDbFixture.CreateDbContextOptions(f.Schema.ConnectionString));
        var persisted = await reader.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == id);
        persisted.DesktopWorkspaceKind.ShouldBe(DesktopWorkspaceKind.RefOnly);
        persisted.TaskRefWorkspaceBindingId.ShouldBe(context.BindingId);
        var binding = await reader.TaskRefWorkspaceBindings.SingleAsync(b => b.Id == context.BindingId);
        binding.PreparationState.ShouldBe(TaskRefWorkspacePreparationState.Planned);
        binding.SelectedBaseSha.ShouldBe(f.Git.Baseline);
        Path.Exists(context.IdentityPath).ShouldBeFalse("identity is never a desktop directory");
        (await f.Git.RunAsync(f.Git.Desktop, "worktree", "list", "--porcelain")).ShouldBe(registrations);
        (await f.InventoryAsync()).ShouldBe(inventory, "planning mutates no ref");
    }

    [Test]
    public async Task Bases_and_short_name_collisions_preserve_ownership()
    {
        await using var f = await RefOnlySyncFixture.CreateAsync(producerSeed: true);
        await using var lease = await f.Git.Leases.TryAcquireAsync(f.Git.Desktop, default);
        lease.ShouldNotBeNull();
        var producer = Producer(f);
        foreach (var source in new[] { "explicit", "repair", "card", "target", "default" })
        {
            var task = NewTask(f);
            task.WorktreeBaseRequestedRef = source is "explicit" or "repair" ? f.Git.Baseline : null;
            task.MergeTargetRef = source == "target" ? "master" : null;
            task.RepairSourceTaskId = source == "repair" ? f.Task.Id : null;
            f.Db.AgentTasks.Add(task); await f.Db.SaveChangesAsync();
            var result = await producer.PlanAsync(task, lease!, source == "repair" ? f.Git.Baseline : null,
                source == "card" ? new(f.Git.Baseline, WorktreeBaseSource.CardCurrent, null) : null,
                f.Task.Id, f.Task.WorktreeBranch, default);
            result.BaseSha.ShouldBe(f.Git.Baseline);
            task.WorktreeBaseSource.ShouldBe(source switch
            {
                "explicit" => WorktreeBaseSource.Explicit, "repair" => WorktreeBaseSource.Repair,
                "card" => WorktreeBaseSource.CardCurrent, "target" => WorktreeBaseSource.MergeTarget,
                _ => WorktreeBaseSource.DefaultBranch,
            });
        }
        var collision = NewTask(f);
        collision.Id = Guid.ParseExact(f.Task.Id.ToString("N")[..8] + "111111111111111111111111", "N");
        collision.RootTaskId = collision.Id;
        f.Db.AgentTasks.Add(collision); await f.Db.SaveChangesAsync();
        (await Should.ThrowAsync<ConflictException>(() => producer.PlanAsync(collision, lease!, default)))
            .Code.ShouldBe("ref_only_legacy_ref_owner_conflict");
        (await f.TipAsync()).ShouldBe(f.Git.Baseline, "foreign equal-tip owner retained");
        Path.Exists(Path.Combine(f.Git.Root, ".ref-only", collision.Id.ToString("N"))).ShouldBeFalse();
    }

    [Test]
    public async Task Existing_mode_survives_gate_and_attempt_change()
    {
        await using var f = await RefOnlySyncFixture.CreateAsync(producerSeed: true);
        var initial = await f.Contexts.ResolveAsync(f.Task, default);
        f.Task.Attempt++; await f.Db.SaveChangesAsync();
        var disabled = new RefOnlyDesktopSettings();
        disabled.Enabled.ShouldBeFalse(); disabled.RunnerIds.ShouldBeEmpty(); disabled.Roles.ShouldBe("none");
        await using var lease = await f.Git.Leases.TryAcquireAsync(f.Git.Desktop, default);
        var result = await Producer(f).PlanAsync(f.Task, lease!, default);
        result.ShouldBe(initial, "recorded mode bypasses new admission");
        (await f.Db.TaskRefWorkspaceBindings.CountAsync(b => b.TaskId == f.Task.Id)).ShouldBe(1);
        Path.Exists(result.IdentityPath).ShouldBeFalse();
    }

    [Test]
    public async Task Selected_failure_never_falls_back_to_checkout()
    {
        {
            await using var f = await RefOnlySyncFixture.CreateAsync(producerSeed: true);
            var task = NewTask(f); f.Db.AgentTasks.Add(task); await f.Db.SaveChangesAsync();
            var inventory = await f.InventoryAsync();
            var registry = await f.Git.RunAsync(f.Git.Desktop, "worktree", "list", "--porcelain");
            await using var lease = await f.Git.Leases.TryAcquireAsync(f.Git.Desktop, default);
            var producer = Producer(f);
            var selected = await producer.PlanAsync(task, lease!, default);
            await f.Db.TaskRefWorkspaceBindings.Where(b => b.Id == selected.BindingId)
                .ExecuteUpdateAsync(u => u.SetProperty(b => b.SelectedBaseSha, new string('f', 40)));
            (await Should.ThrowAsync<ConflictException>(() => producer.PlanAsync(task, lease!, default)))
                .Code.ShouldBe("ref_only_binding_base_mismatch");
            (await f.InventoryAsync()).ShouldBe(inventory);
            (await f.Git.RunAsync(f.Git.Desktop, "worktree", "list", "--porcelain")).ShouldBe(registry);
            Path.Exists(selected.IdentityPath).ShouldBeFalse();
            (await f.Db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id))
                .DesktopWorkspaceKind.ShouldBe(DesktopWorkspaceKind.RefOnly);
        }

        await using var dispatched = await RefOnlyDispatchFixture.CreateAsync();
        var id = await dispatched.SeedAsync();
        var prepared = await dispatched.PrepareAsync(id);
        var before = await dispatched.Git.RunAsync(dispatched.Git.Desktop, "worktree", "list", "--porcelain");
        await using (var db = dispatched.Rig.NewDb())
            await db.TaskRefWorkspaceBindings.Where(b => b.Id == prepared.TaskRefWorkspaceBindingId)
                .ExecuteUpdateAsync(u => u.SetProperty(b => b.SelectedBaseSha, new string('f', 40)));
        await dispatched.Rig.TickAsync();
        var refused = await dispatched.Rig.ReadTaskAsync(id);
        refused.Status.ShouldBe(AgentTaskStatus.Failed);
        refused.FailureReason.ShouldContain("ref_only_binding_base_mismatch");
        refused.DesktopWorkspaceKind.ShouldBe(DesktopWorkspaceKind.RefOnly);
        refused.TaskRefWorkspaceBindingId.ShouldBe(prepared.TaskRefWorkspaceBindingId);
        dispatched.Rig.Sink.Specs.ShouldBeEmpty("a selected binding failure never launches a local fallback");
        Path.Exists(refused.WorktreePath).ShouldBeFalse();
        Path.Exists(dispatched.Root).ShouldBeFalse();
        (await dispatched.Git.RunAsync(dispatched.Git.Desktop, "worktree", "list", "--porcelain")).ShouldBe(before);
    }

    internal static AgentTask NewTask(RefOnlySyncFixture f)
    {
        var id = Guid.NewGuid();
        return new() { Id = id, RootTaskId = id, Workspace = WorkspaceMode.Worktree,
            RunnerId = "fixture-runner", Role = AgentTaskRole.Plan, RepoPath = f.Git.Desktop,
            WorkingDirectory = f.Git.Desktop, WorktreeBaseRequestedRef = f.Git.Baseline };
    }

    [Test]
    public async Task Dispatcher_creates_ref_without_desktop_checkout()
    {
        string? legacyRefusal = null;
        PhoneHomeTestHost? sharedHost = null;
        foreach (var scenario in new[] { "new-on", "new-off", "existing-checkout-on", "existing-checkout-off" })
        {
            var enabled = scenario.EndsWith("-on", StringComparison.Ordinal);
            var legacy = scenario.StartsWith("existing-", StringComparison.Ordinal);
            var refOnly = enabled && !legacy;
            await using var f = await RefOnlyDispatchFixture.CreateAsync(enabled);
            if (sharedHost is null) sharedHost = f.Rig.Host;
            else ReferenceEquals(sharedHost, f.Rig.Host).ShouldBeTrue("ordinary caller cases share one loopback host per run");
            var before = await f.Git.RunAsync(f.Git.Desktop, "worktree", "list", "--porcelain");
            var id = await f.SeedAsync(t =>
            {
                if (!legacy) return;
                t.WorktreeBranch = RemoteWorkspaceService.OwnedBranch(t.Id);
                t.WorktreeBaseRef = "master"; t.WorktreeBaseSha = f.Git.Baseline;
                t.WorktreeBaseSource = WorktreeBaseSource.Explicit;
            });
            if (legacy)
            {
                var old = await f.Rig.ReadTaskAsync(id);
                await f.Git.RunAsync(f.Git.Desktop, "update-ref", "refs/heads/" + old.WorktreeBranch, f.Git.Baseline);
            }
            await f.Rig.TickAsync();
            var planned = await f.Rig.ReadTaskAsync(id);
            if (legacy)
            {
                planned.Status.ShouldBe(AgentTaskStatus.Failed);
                // CARD-0695: the branch was seeded without a creation record, so nothing proves which task made it.
                // It stays refused, now with the missing fact and the operator's way out.
                planned.FailureReason.ShouldContain("Worktree branch already exists: " + planned.WorktreeBranch);
                planned.FailureReason.ShouldContain("no creation record under");
                planned.FailureReason.ShouldContain("nothing removed");
                planned.FailureReason.ShouldContain($"worktree add \"{Path.Combine(f.Root, "card-task-" + id.ToString("N")[..8])}\" \"{planned.WorktreeBranch}\"");
                var refusal = planned.FailureReason!.Replace(id.ToString("N")[..8], "<task>", StringComparison.Ordinal)
                    .Replace(f.Root, "<root>", StringComparison.Ordinal).Replace(f.Git.Desktop, "<repo>", StringComparison.Ordinal);
                if (legacyRefusal is null) legacyRefusal = refusal;
                else refusal.ShouldBe(legacyRefusal, "gate-on and gate-off retain the exact legacy recovery refusal");
                planned.DesktopWorkspaceKind.ShouldBe(DesktopWorkspaceKind.Checkout);
                planned.TaskRefWorkspaceBindingId.ShouldBeNull();
                Path.Exists(planned.WorktreePath).ShouldBeFalse();
                (await f.Git.RunAsync(f.Git.Desktop, "worktree", "list", "--porcelain")).ShouldBe(before);
                (await f.Git.RevParseAsync("refs/heads/" + planned.WorktreeBranch)).ShouldBe(f.Git.Baseline);
                f.MirrorCount(id).ShouldBe(0);
                continue;
            }
            planned.Status.ShouldBe(AgentTaskStatus.Queued, planned.FailureReason);
            planned.DesktopWorkspaceKind.ShouldBe(refOnly ? DesktopWorkspaceKind.RefOnly : DesktopWorkspaceKind.Checkout,
                "the production dispatcher selects ref-only only when admitted");
            if (refOnly)
            {
                Path.Exists(planned.WorktreePath).ShouldBeFalse("no desktop identity directory");
                Path.Exists(f.Root).ShouldBeFalse("no empty desktop workspace root");
                (await f.Git.RunAsync(f.Git.Desktop, "worktree", "list", "--porcelain")).ShouldBe(before);
            }
            else
            {
                Directory.Exists(planned.WorktreePath).ShouldBeTrue("gate-off legacy checkout is still created");
                planned.TaskRefWorkspaceBindingId.ShouldBeNull();
                planned.WorktreeBaseSha.ShouldBe(f.Git.Baseline);
                planned.WorktreeBaseSource.ShouldBe(WorktreeBaseSource.Explicit);
                (await f.Git.RunAsync(f.Git.Desktop, "worktree", "list", "--porcelain")).ShouldNotBe(before);
            }
            var request = await f.WaitForMirrorAsync(id);
            await f.Rig.Peer.EmitAsync(RemoteWorkspacePreparerFixture.MirrorResult(request, "/runner/source/" + id.ToString("N")));
            await f.Rig.Preparer.WhenIdleAsync();
            (await f.Git.RevParseAsync("refs/heads/" + planned.WorktreeBranch)).ShouldBe(f.Git.Baseline);
        }
    }

    [Test]
    public async Task Dispatcher_commits_preparation_before_network_work()
    {
        await using var f = await RefOnlyDispatchFixture.CreateAsync();
        var id = await f.SeedAsync();
        var observed = new TaskCompletionSource<(bool Unlocked, AgentTask? Task, TaskRefWorkspacePreparationState? State)>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Boundary.Callback = async (site, ct) =>
        {
            if (site != "before-push" || observed.Task.IsCompleted) return;
            await using var observer = f.Rig.NewDb();
            await using var tx = await observer.Database.BeginTransactionAsync(ct);
            try
            {
                var row = await observer.AgentTasks.FromSqlInterpolated(
                    $"SELECT * FROM \"AgentTasks\" WHERE \"Id\" = {id} FOR UPDATE NOWAIT").SingleAsync(ct);
                var state = await observer.TaskRefWorkspaceBindings.Where(b => b.Id == row.TaskRefWorkspaceBindingId)
                    .Select(b => (TaskRefWorkspacePreparationState?)b.PreparationState).SingleOrDefaultAsync(ct);
                observed.TrySetResult((true, row, state));
            }
            catch (Npgsql.PostgresException ex) when (ex.SqlState == Npgsql.PostgresErrorCodes.LockNotAvailable)
            { observed.TrySetResult((false, null, null)); }
        };
        await f.Rig.TickAsync();
        await Task.WhenAny(observed.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        observed.Task.IsCompleted.ShouldBeTrue("initial publication reached its real push boundary");
        var proof = await observed.Task;
        proof.Unlocked.ShouldBeTrue("actual push crossed a committed, unlocked queued intent");
        proof.Task.ShouldNotBeNull().Status.ShouldBe(AgentTaskStatus.Queued);
        proof.Task!.DesktopWorkspaceKind.ShouldBe(DesktopWorkspaceKind.RefOnly);
        proof.Task.TaskRefWorkspaceBindingId.ShouldNotBeNull();
        proof.Task.AgentSessionId.ShouldBeNull("publication precedes launch");
        proof.State.ShouldBe(TaskRefWorkspacePreparationState.RefCreated);
        var request = await f.WaitForMirrorAsync(id);
        await f.Rig.Peer.EmitAsync(RemoteWorkspacePreparerFixture.MirrorResult(request, "/runner/source/" + id.ToString("N")));
        await f.Rig.Preparer.WhenIdleAsync();
    }

    internal static RefOnlyDesktopProvisioner Producer(RefOnlySyncFixture f)
    {
        var settings = new GitSettings { WorktreeBasePath = f.Git.Root };
        var graph = DelegationTestServices.CreateGitGraph(settings, f.Db);
        return new(new RefOnlyPreparationStore(f.Db), new EfUnitOfWork(f.Db), new EfRowLocks(f.Db),
            f.Contexts, graph.Worktrees, f.Git.Git, f.Git.Git, f.Git.Leases, Options.Create(settings));
    }
}

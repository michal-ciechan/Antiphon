using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public sealed partial class CardWorktreeCleanupRecoveryTests
{
    private sealed class IntentCut : Exception;

    [Test]
    public async Task C1033_DirectAndRecoveryGatesHold()
    {
        await using var m = await CompletedCardMirrorFixture.CreateAsync(MirrorPreparation.Direct, trackPublicationChildren: false);
        var f = m.Card;
        await f.DiscoverAsync();
        await m.DiscoverAsync();
        var preview = await new CompletedCardSchedulingFixture(f).PreviewRunAsync();
        var done = await f.PersistedDoneAtAsync();
        var reached = new List<string>();
        async Task DeniedAsync(string phase)
        {
            await using var db = f.Host.CreateContext();
            var ids = await db.CardWorktreeCleanupEndpoints.OrderBy(e => e.Id).Select(e => e.OperationId).ToArrayAsync();
            var fences = await db.WorkspaceUseReservations.Where(r => r.Active).Select(r => r.Id).OrderBy(id => id).ToArrayAsync();
            foreach (var reason in new[] { "execute_disabled", "cutoff_absent", "historical_cohort", "preview" })
            {
                f.Residue.Execute = reason != "execute_disabled";
                f.SetCutoff(reason switch { "cutoff_absent" => null, "historical_cohort" => done, _ => done.AddDays(-1) });
                Guid? run = reason == "preview" ? preview : null;
                (await f.CleanupDirectAsync(run)).Residue.ShouldBe(reason);
                (await m.TryInRunAsync(run, default)).Reason.ShouldBe(reason);
                DestructiveCalls(f).ShouldBe(0);
                m.RemovalRequests.ShouldBe(0);
                (await f.SentinelAsync()).ShouldBe(f.OriginalBytes);
                (await File.ReadAllTextAsync(m.Sentinel)).ShouldBe("mirror evidence\n");
                (await db.CardWorktreeCleanupEndpoints.OrderBy(e => e.Id).Select(e => e.OperationId).ToArrayAsync()).ShouldBe(ids);
                (await db.WorkspaceUseReservations.Where(r => r.Active).Select(r => r.Id).OrderBy(id => id).ToArrayAsync()).ShouldBe(fences);
                reached.Add(phase + "/" + reason);
            }
        }

        await DeniedAsync("new");
        await f.SetCompletedAgeAsync(null);
        (await m.TryAsync()).Reason.ShouldBe("settling");
        await f.SetCompletedAgeAsync(TimeSpan.FromMinutes(120) - TimeSpan.FromMilliseconds(1));
        (await m.TryAsync()).Reason.ShouldBe("settling");
        m.RemovalRequests.ShouldBe(0);
        await f.SetCompletedAgeAsync(TimeSpan.FromMinutes(120));
        m.AfterIntent = _ => throw new IntentCut();
        await Should.ThrowAsync<IntentCut>(() => m.TryAsync());
        m.AfterIntent = null;
        await Should.ThrowAsync<IntentCut>(() => f.CleanupAsync(e => e.AfterIntentAsync = _ => throw new IntentCut()));
        (await f.IntentsAsync()).ShouldBe(2);
        await DeniedAsync("resume");
        var operation = (await m.EndpointAsync()).OperationId.ShouldNotBeNull();
        await m.RemovedAsync();
        m.SentOperationIds.ShouldBe(new[] { operation });
        (await f.CleanupDirectAsync()).IsClean.ShouldBeTrue();
        await f.AssertRemovedAsync();

        await using var published = await CompletedCardCleanupFixture.CreateAsync();
        var setup = new CompletedCardSchedulingFixture(published);
        var landing = await setup.PublishAsync();
        (await published.CleanupAsync()).Residue.ShouldBe("publication_cleanup_queued");
        await using var observer = published.Host.CreateContext();
        var request = await observer.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.IsPending);
        request.RequiredLandingOperationId.ShouldBe(landing);
        var before = DestructiveCalls(published);
        var previewId = await setup.PreviewRunAsync();
        var revision = await published.PersistedDoneAtAsync();
        foreach (var reason in new[] { "execute_disabled", "cutoff_absent", "historical_cohort", "preview" })
        {
            published.Residue.Execute = reason != "execute_disabled";
            published.SetCutoff(reason switch { "cutoff_absent" => null, "historical_cohort" => revision, _ => revision.AddDays(-1) });
            Guid? run = reason == "preview" ? previewId : null;
            await observer.AgentTaskLandRequests.Where(r => r.Id == request.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.SweepRunId, run));
            (await published.Host.RunRequestAsync(request.Id)).ShouldBe(LandRunResult.Held, reason);
            (await observer.AgentTaskLandRequests.SingleAsync(r => r.Id == request.Id && r.IsPending)).HoldReasonCode.ShouldBe(reason);
            observer.ChangeTracker.Clear();
            DestructiveCalls(published).ShouldBe(before);
            (await published.SentinelAsync()).ShouldBe(published.OriginalBytes);
            reached.Add("publication/" + reason);
        }
        await observer.AgentTaskLandRequests.Where(r => r.Id == request.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.SweepRunId, (Guid?)null));
        (await published.Host.RunQueuedAsync()).ShouldBe(LandRunResult.Complete);
        await published.AssertRemovedAsync();
        reached.ShouldBe(new[] { "new/execute_disabled", "new/cutoff_absent", "new/historical_cohort", "new/preview",
            "resume/execute_disabled", "resume/cutoff_absent", "resume/historical_cohort", "resume/preview",
            "publication/execute_disabled", "publication/cutoff_absent", "publication/historical_cohort", "publication/preview" });
    }

    [Test]
    public async Task C1033_PreviewDoesNotMutate()
    {
        await using var m = await CompletedCardMirrorFixture.CreateAsync(MirrorPreparation.Direct, trackPublicationChildren: false);
        var f = m.Card;
        var s = new CompletedCardSchedulingFixture(f, m);
        await f.DiscoverAsync();
        await m.DiscoverAsync();
        await s.AddLegacyAsync(false);
        await s.AddLegacyAsync(true);
        var g = f.Host.Fixture;
        var refs = await g.RequiredAsync(g.Repository, "show-ref");
        foreach (var issued in new[] { false, true })
        {
            if (issued)
            {
                await Should.ThrowAsync<IntentCut>(() => f.CleanupAsync(e => e.AfterIntentAsync = _ => throw new IntentCut()));
                m.AfterIntent = _ => throw new IntentCut();
                await Should.ThrowAsync<IntentCut>(() => m.TryAsync());
                m.AfterIntent = null;
                refs = await g.RequiredAsync(g.Repository, "show-ref");
            }
            var preview = await s.PreviewAsync();
            preview.Preview.ShouldBeTrue();
            preview.Execute.ShouldBeFalse();
            preview.ActionsAccepted.ShouldBe(0);
            var rows = await s.RowsAsync(preview.Id);
            rows.Select(r => r.Lane).Distinct().Order().ShouldBe(new[] { "CardDoneLocal", "CardDoneMirror", "Publication", "SettledTask" });
            rows.ShouldAllBe(r => r.AcceptedAt == null);
            (await f.IntentsAsync()).ShouldBe(issued ? 2 : 0);
            await using var db = f.Host.CreateContext();
            (await db.AgentTaskLandRequests.CountAsync()).ShouldBe(0);
            (await db.WorkspaceUseReservations.CountAsync(r => r.Active)).ShouldBe(issued ? 2 : 0);
            (await db.WorktreeResidueCandidateCursors.CountAsync()).ShouldBe(0);
            m.RemovalRequests.ShouldBe(0);
            DestructiveCalls(f).ShouldBe(0);
            (await f.SentinelAsync()).ShouldBe(f.OriginalBytes);
            (await File.ReadAllTextAsync(m.Sentinel)).ShouldBe("mirror evidence\n");
            (await g.RequiredAsync(g.Repository, "show-ref")).ShouldBe(refs);
        }
        f.Residue.Execute = false;
        var disabled = await s.RunAsync();
        disabled.ActionsAccepted.ShouldBe(0);
        (await s.RowsAsync(disabled.Id)).Count(r => r.EndpointId != null && r.ReasonCode == "execute_disabled").ShouldBe(2);
        m.RemovalRequests.ShouldBe(0);
        DestructiveCalls(f).ShouldBe(0);
        (await f.SentinelAsync()).ShouldBe(f.OriginalBytes);
        (await File.ReadAllTextAsync(m.Sentinel)).ShouldBe("mirror evidence\n");
    }

    [Test]
    public async Task C1033_UnknownOwnershipStaysHeld()
    {
        await using var f = await CompletedCardCleanupFixture.CreateAsync();
        await using var db = f.Host.CreateContext();
        var id = Guid.NewGuid();
        db.Agents.Add(new Agent { Id = id, Name = "stopped", Slug = "stopped", Status = AgentStatus.Stopped, WorkingDirectory = f.Tree });
        db.AgentSessions.Add(new AgentSession { Id = Guid.NewGuid(), StandingAgentId = id, Status = SessionStatus.Stopped,
            CreatedAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow, Cwd = f.Tree });
        await db.SaveChangesAsync();
        await f.ChangeTaskAsync(t => t.AgentId = id);
        (await f.CleanupAsync()).Residue.ShouldBe("process_ownership_unknown");
        var s = new CompletedCardSchedulingFixture(f);
        var run = await s.RunAsync();
        run.ActionsAccepted.ShouldBe(0);
        (await s.RowsAsync(run.Id)).Single(r => r.EndpointId == f.EndpointId).ReasonCode.ShouldBe("process_ownership_unknown");
        (await f.IntentsAsync()).ShouldBe(0);
        (await f.SentinelAsync()).ShouldBe(f.OriginalBytes);
        await f.ChangeTaskAsync(t => t.AgentId = null);
        (await s.RunAsync()).Removed.ShouldBe(1);
        await f.AssertRemovedAsync();
    }

    [Test]
    public async Task C1017_ActionBudgetIsShared()
    {
        await using var m = await CompletedCardMirrorFixture.CreateAsync(MirrorPreparation.Direct, trackPublicationChildren: false);
        var f = m.Card;
        var s = new CompletedCardSchedulingFixture(f, m);
        var tasks = new List<Guid> { f.TaskId };
        for (var i = 1; i < 6; i++)
        {
            await m.PrepareNextMirrorAsync(MirrorPreparation.Ready);
            tasks.Add(f.TaskId);
        }
        await f.CreateNextTaskAsync();
        tasks.Add(f.TaskId);
        await using var db = f.Host.CreateContext();
        await db.AgentTasks.Where(t => tasks.Contains(t.Id)).ExecuteUpdateAsync(x => x.SetProperty(t => t.CardId, f.CardId));
        await using (var scope = f.Host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<CardWorktreeCleanupService>().DiscoverAsync(f.CardId, default);
        var endpoints = await db.CardWorktreeCleanupEndpoints.Include(e => e.Target).ToListAsync();
        endpoints.Count.ShouldBe(13);
        var locals = tasks.Select(id => endpoints.Single(e => e.Target.TaskId == id && e.EndpointIdentity == "local")).ToArray();
        var mirrors = tasks.Take(6).Select(id => endpoints.Single(e => e.Target.TaskId == id && e.MirrorBindingId != null)).ToArray();
        var order = new List<string>();
        for (var i = 0; i < 7; i++)
        {
            var settled = await s.AddLegacyAsync(false);
            order.Add($"task:{settled:N}");
            if (i == 6) break;
            var published = await s.AddLegacyAsync(true);
            var op = await db.AgentTaskLandings.SingleAsync(o => o.TaskId == published);
            order.Add($"landing:{op.Id:N}");
            order.Add($"endpoint:{mirrors[i].Id:N}");
            order.Add($"endpoint:{locals[i].Id:N}");
        }
        var deferredEndpointId = locals[6].Id;
        order.Add($"endpoint:{deferredEndpointId:N}");
        var now = m.Clock.GetUtcNow().UtcDateTime;
        foreach (var i in Enumerable.Range(0, order.Count).Reverse())
            db.WorktreeResidueCandidateCursors.Add(new() { Id = Guid.NewGuid(), CandidateKey = order[i], LastEvaluatedAt = now.AddDays(-1).AddMinutes(i) });
        var cooling = await s.AddLegacyAsync(false);
        db.WorktreeResidueCandidateCursors.Add(new() { Id = Guid.NewGuid(), CandidateKey = $"task:{cooling:N}",
            LastEvaluatedAt = now.AddDays(-2), NotBefore = now.AddHours(1) });
        var excluded = await s.AddLegacyAsync(false);
        await db.AgentTasks.Where(t => t.Id == excluded).ExecuteUpdateAsync(x => x.SetProperty(t => t.Workspace, WorkspaceMode.Shared));
        await db.SaveChangesAsync();

        var accepted = new List<string>();
        s.Configure = context => context.SavedChanges += (_, _) =>
        {
            foreach (var row in context.WorktreeResidueRunCandidates.Local.Where(r => r.ActionKey != null))
                if (!accepted.Contains(row.ActionKey!)) accepted.Add(row.ActionKey!);
        };
        var run = await s.RunAsync();
        run.ActionsAccepted.ShouldBe(25);
        var rows = await s.RowsAsync(run.Id);
        rows.Count(r => r.AcceptedAt != null).ShouldBe(25);
        rows.Where(r => r.ActionKey != null).Select(r => r.Lane).GroupBy(x => x).OrderBy(g => g.Key)
            .Select(g => (g.Key, g.Count())).ShouldBe(new[] { ("CardDoneLocal", 6), ("CardDoneMirror", 6), ("Publication", 6), ("SettledTask", 7) });
        accepted.ShouldBe(order.Take(25));
        rows.Single(r => r.Outcome == "Deferred" && r.ReasonCode == "budget_exhausted").EndpointId.ShouldBe(deferredEndpointId);
        rows.Where(r => r.TaskId == cooling || r.TaskId == excluded).ShouldAllBe(r => r.AcceptedAt == null);
        m.RemovalRequests.ShouldBe(6);
        run.Queued.ShouldBe(6);
        (await db.AgentTaskLandRequests.CountAsync(r => r.IsPending)).ShouldBe(6);
        // A second eligible release now competes for the single visit. It was
        // evaluated more recently than the deferred local endpoint.
        await db.WorktreeResidueCandidateCursors.Where(c => c.CandidateKey == $"task:{cooling:N}")
            .ExecuteUpdateAsync(x => x.SetProperty(c => c.NotBefore, now));
        m.Clock.Advance(TimeSpan.FromMinutes(1));
        await f.Host.RestartServicesAsync();
        f.Residue.MaxActionsPerRun = 1;
        var next = await s.RunAsync();
        var nextAcceptedEndpoint = (await s.RowsAsync(next.Id)).Single(r => r.AcceptedAt != null).EndpointId;
        nextAcceptedEndpoint.ShouldBe(deferredEndpointId);
        await f.AssertRemovedAsync();
    }

    [Test]
    public async Task C1033_ScopeAndDedupAreExact()
    {
        await using var f = await CompletedCardCleanupFixture.CreateAsync();
        var s = new CompletedCardSchedulingFixture(f);
        var op = await s.PublishAsync();
        await f.DiscoverAsync();
        await using var db = f.Host.CreateContext();
        var board = (await db.Cards.Include(c => c.Board).SingleAsync(c => c.Id == f.CardId)).Board;
        await f.ChangeTaskAsync(t => t.ProjectId = board.ProjectId);
        var second = await s.AddBoardAsync(board.ProjectId);
        var other = await s.AddBoardAsync();
        var inProject = await s.AddLegacyAsync(true, second, board.ProjectId);
        var outside = await s.AddLegacyAsync(true, other);
        var inconsistent = await s.AddLegacyAsync(false, other, board.ProjectId);
        s.Inventory.Scan.Add(new("unbound", "unbound", f.Host.Fixture.Repository, false, true));
        var boardOnly = await s.PreviewAsync(null, board.Id);
        var projectOnly = await s.PreviewAsync(board.ProjectId);
        var intersection = await s.PreviewAsync(board.ProjectId, board.Id);
        foreach (var preview in new[] { boardOnly, intersection })
        {
            preview.Rows.Select(r => r.TaskId).ShouldBe(new Guid?[] { f.TaskId });
            preview.Rows.Single().Lane.ShouldBe("CardDoneLocal");
            preview.Rows.Where(r => r.TaskId == null).ShouldBeEmpty();
        }
        projectOnly.Rows.Select(r => r.TaskId).Distinct().Order().ShouldBe(new Guid?[] { f.TaskId, inProject }.Order());
        projectOnly.Rows.Where(r => r.Lane == "Publication").Select(r => r.TaskId).ShouldBe(new Guid?[] { inProject });
        projectOnly.Rows.Any(r => r.TaskId == outside || r.TaskId == inconsistent).ShouldBeFalse();
        (await s.PreviewAsync(Guid.NewGuid(), board.Id)).Rows.ShouldBeEmpty();
        (await s.PreviewAsync(null, Guid.NewGuid())).Rows.ShouldBeEmpty();
        var run = await s.RunAsync();
        var rows = await s.RowsAsync(run.Id);
        var physical = rows.Single(r => r.TaskId == f.TaskId && r.AcceptedAt != null);
        physical.EndpointId.ShouldBe(f.EndpointId);
        physical.LandingOperationId.ShouldBe(op);
        (await db.AgentTaskLandRequests.CountAsync(r => r.TaskId == f.TaskId && r.IsPending)).ShouldBe(1);
        rows.Any(r => r.TaskId == inconsistent).ShouldBeFalse();

        await using var m = await CompletedCardMirrorFixture.CreateAsync(MirrorPreparation.Direct, trackPublicationChildren: false);
        await m.AddBindingAsync(m.Binding with { BindingId = Guid.NewGuid(), PreparationId = Guid.NewGuid(),
            RunnerStoreId = Guid.NewGuid().ToString("D"), WorktreePath = m.Mirror + "-old" });
        var aliases = new CompletedCardSchedulingFixture(m.Card, m);
        await using (var scope = m.Card.Host.Services.CreateAsyncScope())
        {
            var task = await m.TaskAsync();
            await scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>().ReleaseAsync(task.Id,
                WorktreeRetirementCrashWorker.ReleaseBody(task, m.Card.Host.Fixture.SeedSha),
                new AgentTaskService.Caller(null, null, ""), default);
        }
        var aliasRun = await aliases.RunAsync();
        var visits = await aliases.RowsAsync(aliasRun.Id);
        visits.Count.ShouldBe(3);
        visits.Single(r => r.Lane == "CardDoneLocal").AcceptedAt.ShouldNotBeNull();
        visits.Single(r => r.RunnerStoreId == m.Binding.RunnerStoreId).AcceptedAt.ShouldNotBeNull();
        var stale = visits.Single(r => r.ReasonCode == "runner_store_mismatch");
        stale.AcceptedAt.ShouldBeNull();
        stale.OperationId.ShouldBeNull();
        aliasRun.ActionsAccepted.ShouldBe(2);
        m.EnteredRemovalOperationIds.Count.ShouldBe(1);
    }

    [Test]
    public async Task C1033_AdmissionPrecedesIo()
    {
        await using var f = await CompletedCardCleanupFixture.CreateAsync();
        await f.DiscoverAsync();
        var s = new CompletedCardSchedulingFixture(f);
        await using var observer = f.Host.CreateContext();
        var endpoint = await observer.CardWorktreeCleanupEndpoints.Include(e => e.Target).ThenInclude(t => t.Cleanup)
            .SingleAsync(e => e.Id == f.EndpointId);
        async Task<Guid> NewRunAsync()
        {
            var header = new WorktreeResidueRun { Id = Guid.NewGuid(), StartedAt = DateTime.UtcNow, Execute = true, ActionBudget = 25 };
            observer.WorktreeResidueRuns.Add(header);
            await observer.SaveChangesAsync();
            return header.Id;
        }
        async Task<string?> ClaimAsync(Guid id, bool fault = false)
        {
            await using var db = f.Host.CreateContext();
            if (fault) db.SavingChanges += (_, _) =>
            {
                if (db.WorktreeResidueRunCandidates.Local.Any(r => r.ActionKey != null)) throw new IntentCut();
            };
            var admission = new WorktreeResidueAdmission(new WorktreeResidueSweepStore(db), new EfUnitOfWork(db), f.Host.Clock);
            return await admission.AcceptAsync(WorktreeResidueSweepService.EndpointRow(endpoint, id, DateTime.UtcNow),
                $"endpoint:{endpoint.Id:N}", default);
        }
        var failed = await NewRunAsync();
        await Should.ThrowAsync<IntentCut>(() => ClaimAsync(failed, fault: true));
        (await observer.WorktreeResidueRuns.AsNoTracking().SingleAsync(r => r.Id == failed)).ActionsAccepted.ShouldBe(0);
        (await s.RowsAsync(failed)).ShouldBeEmpty();
        var concurrent = await NewRunAsync();
        var race = await Task.WhenAll(ClaimAsync(concurrent), ClaimAsync(concurrent));
        race.Count(c => c == null).ShouldBe(1);
        race.Count(c => c == "already_accepted").ShouldBe(1);
        (await observer.WorktreeResidueRuns.AsNoTracking().SingleAsync(r => r.Id == concurrent)).ActionsAccepted.ShouldBe(1);
        (await s.RowsAsync(concurrent)).Count.ShouldBe(1);
        await observer.WorktreeResidueRuns.ExecuteUpdateAsync(x => x.SetProperty(r => r.FinishedAt, DateTime.UtcNow));
        await CompletedCardCleanupCrashWorker.CrashAsync(f);
        var crashed = await observer.WorktreeResidueRuns.Where(r => r.FinishedAt == null).Select(r => r.Id).SingleAsync();
        var original = (await s.RowsAsync(crashed)).Single();
        original.EndpointId.ShouldBe(f.EndpointId);
        original.AcceptedAt.ShouldNotBeNull();
        original.OperationId.ShouldBeNull();
        (await f.IntentsAsync()).ShouldBe(0);
        (await f.SentinelAsync()).ShouldBe(f.OriginalBytes);
        await f.Host.RestartServicesAsync();
        // A second owned branch at the managed path is independently eligible.
        // Discovery will see both targets. The spent visit belongs only to the first.
        var git = f.Host.Fixture;
        var replacement = "feat/card-1017-code-" + f.TaskId.ToString("N")[..8];
        var oldBranch = "feat/card-task-" + f.TaskId.ToString("N")[..8];
        await git.RequiredAsync(f.Tree, "switch", "-c", replacement);
        await f.ChangeTaskAsync(t => t.WorktreeBranch = replacement);
        CardWorktreeCleanupService.ClassifyOwnership(await observer.AgentTasks.AsNoTracking().SingleAsync(), f.Tree,
            replacement, Path.GetDirectoryName(f.Tree)).ShouldBeNull();
        var changed = await s.RunAsync();
        changed.ActionsAccepted.ShouldBe(0);
        var replacementVisit = (await s.RowsAsync(changed.Id)).Single(r => r.Branch == "refs/heads/" + replacement);
        replacementVisit.ReasonCode.ShouldBe("admission_identity_changed");
        replacementVisit.EndpointId.ShouldNotBe(f.EndpointId);
        (await f.SentinelAsync()).ShouldBe(f.OriginalBytes);
        (await git.RequiredAsync(f.Tree, "rev-parse", "HEAD")).Trim().ShouldBe(git.SeedSha);
        await git.RequiredAsync(f.Tree, "switch", oldBranch);
        await f.ChangeTaskAsync(t => t.WorktreeBranch = oldBranch);

        var admissionVisibleAtIo = false;
        f.Host.Fixture.Git.BeforeCommandAsync = async (_, _, ct) =>
        {
            if (admissionVisibleAtIo) return;
            await using var db = f.Host.CreateContext();
            var row = await db.WorktreeResidueRunCandidates.SingleOrDefaultAsync(
                r => r.EndpointId == f.EndpointId && r.AcceptedAt != null && r.RunId != concurrent && r.RunId != crashed, ct);
            row.ShouldNotBeNull();
            row.ActionKey.ShouldBe($"endpoint:{f.EndpointId:N}");
            row.AcceptedAt.ShouldNotBeNull();
            (await db.WorktreeResidueRuns.SingleAsync(r => r.Id == row.RunId, ct)).ActionsAccepted.ShouldBe(1);
            admissionVisibleAtIo = true;
        };
        var run = await s.RunAsync();
        admissionVisibleAtIo.ShouldBeTrue();
        run.ActionsAccepted.ShouldBe(1);
        (await observer.WorktreeResidueRuns.AsNoTracking().SingleAsync(r => r.Id == crashed)).ActionsAccepted.ShouldBe(1);
        (await observer.TaskWorktreeRetirements.SingleAsync(r => r.TaskId == f.TaskId)).CommandIntentId
            .ShouldBe((await s.RowsAsync(run.Id)).Single(r => r.AcceptedAt != null).OperationId);
        var recovered = (await s.RowsAsync(crashed)).Single();
        recovered.Id.ShouldBe(original.Id);
        recovered.AcceptedAt.ShouldBe(original.AcceptedAt);
        recovered.EndpointId.ShouldBe(f.EndpointId);
        recovered.OperationId.ShouldBe((await observer.TaskWorktreeRetirements.SingleAsync()).CommandIntentId.ShouldNotBeNull());
        (await f.IntentsAsync()).ShouldBe(1);
        await f.AssertRemovedAsync();
    }

    [Test]
    public async Task C1033_ClaimsDoNotHoldDbAcrossIo()
    {
        await using var m = await CompletedCardMirrorFixture.CreateAsync(MirrorPreparation.Direct, trackPublicationChildren: false);
        var f = m.Card;
        var s = new CompletedCardSchedulingFixture(f, m);
        await m.DiscoverAsync();
        var reached = new List<string>();
        async Task WriterAsync(CompletedCardCleanupFixture owner, string seam)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var writer = owner.Host.CreateContext();
            var run = await writer.WorktreeResidueRuns.AsNoTracking().SingleAsync(r => r.FinishedAt == null, timeout.Token);
            var lane = seam is "runner" or "inspection" ? "CardDoneMirror" : "CardDoneLocal";
            var visits = await writer.WorktreeResidueRunCandidates.AsNoTracking()
                .Where(r => r.RunId == run.Id && r.AcceptedAt != null).ToListAsync(timeout.Token);
            visits.Count.ShouldBe(run.ActionsAccepted);
            var visit = visits.Single(r => r.Lane == lane);
            visit.ActionKey.ShouldBe($"endpoint:{visit.EndpointId!.Value:N}");
            visit.TaskId.ShouldBe(owner.TaskId);
            // Take the same row locks from another connection while the original call waits.
            await using var tx = await writer.Database.BeginTransactionAsync(timeout.Token);
            var locks = new EfRowLocks(writer);
            (await locks.LockAsync<WorktreeResidueRun>(run.Id, timeout.Token)).ShouldBeTrue(seam);
            (await locks.LockAsync<Card>(owner.CardId, timeout.Token)).ShouldBeTrue(seam);
            (await locks.LockAsync<AgentTask>(owner.TaskId, timeout.Token)).ShouldBeTrue(seam);
            (await locks.LockAsync<CardWorktreeCleanupEndpoint>(visit.EndpointId.Value, timeout.Token)).ShouldBeTrue(seam);
            await tx.CommitAsync(timeout.Token);
            reached.Add(seam);
        }
        f.Host.Fixture.Git.BeforeUnregister = _ => WriterAsync(f, "git");
        m.BeforeInspection = _ => WriterAsync(f, "inspection");
        m.BeforeRemoval = (_, _) => WriterAsync(f, "runner");
        var result = await s.RunAsync();
        result.ActionsAccepted.ShouldBe(2);
        m.EnteredRemovalOperationIds.Count.ShouldBe(1);
        await f.AssertRemovedAsync();
        Directory.Exists(m.Mirror).ShouldBeFalse();

        await using var published = await CompletedCardCleanupFixture.CreateAsync();
        var queue = new CompletedCardSchedulingFixture(published);
        await queue.PublishAsync();
        published.Host.Boundary = new QueueWitness(() => WriterAsync(published, "queue"));
        (await queue.RunAsync()).Queued.ShouldBe(1);
        reached.Order().ShouldBe(new[] { "git", "inspection", "queue", "runner" });

        await using var racing = await CompletedCardCleanupFixture.CreateAsync();
        var other = new CompletedCardSchedulingFixture(racing);
        var first = new CompletedCardSchedulingFixture(racing)
        {
            BeforeIntent = async ct =>
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(10));
                (await other.RunAsync(limit.Token)).Removed.ShouldBe(1);
            }
        };
        await first.RunAsync();
        await using var db = racing.Host.CreateContext();
        (await db.WorktreeResidueRuns.CountAsync(r => r.FinishedAt != null)).ShouldBe(2);
        (await db.TaskWorktreeRetirements.Select(r => r.CommandIntentId).Distinct().ToListAsync()).Single().ShouldNotBeNull();
        await racing.AssertRemovedAsync();

        await using var reopened = await CompletedCardCleanupFixture.CreateAsync();
        var losing = new CompletedCardSchedulingFixture(reopened) { BeforeIntent = ct => reopened.MoveAsync(reopened.ReviewColumnId, ct) };
        (await losing.RunAsync()).Refused.ShouldBe(1);
        (await reopened.IntentsAsync()).ShouldBe(0);
        (await reopened.SentinelAsync()).ShouldBe(reopened.OriginalBytes);
        await reopened.MoveAsync(reopened.DoneColumnId);
        var winning = new CompletedCardSchedulingFixture(reopened) { AfterIntent = ct => reopened.MoveAsync(reopened.ReviewColumnId, ct) };
        (await winning.RunAsync()).Removed.ShouldBe(1);
        await reopened.AssertRemovedAsync();
    }

    private sealed class QueueWitness(Func<Task> observe) : LandDeliveryBoundary
    {
        public override bool DropWakeup(string boundary, Guid identity)
        {
            if (boundary == "land-request") observe().GetAwaiter().GetResult();
            return false;
        }
    }

    [Test]
    public async Task C1033_DiscoveryRemainsOpen()
    {
        await using var f = await CompletedCardCleanupFixture.CreateAsync();
        var s = new CompletedCardSchedulingFixture(f);
        await using var db = f.Host.CreateContext();
        await db.CardWorktreeCleanups.Where(c => c.CardId == f.CardId).ExecuteDeleteAsync();
        (await s.RunAsync()).Removed.ShouldBe(1);
        await f.AssertRemovedAsync();
        await f.CreateNextTaskAsync();
        await f.ChangeTaskAsync(t => t.Attempt = 2);
        (await s.RunAsync()).Removed.ShouldBeGreaterThanOrEqualTo(1);
        await f.AssertRemovedAsync();
        (await db.CardWorktreeCleanupEndpoints.Where(e => e.State == CardWorktreeCleanupEndpointState.Complete)
            .OrderBy(e => e.Target.TaskAttempt).Select(e => e.Target.TaskAttempt).ToArrayAsync()).ShouldBe(new[] { 1, 2 });
        await f.CreateNextTaskAsync();
        await f.MoveAsync(f.ReviewColumnId);
        (await s.RunAsync()).ActionsAccepted.ShouldBe(0);
        await db.Cards.Where(c => c.Id == f.CardId).ExecuteUpdateAsync(x => x.SetProperty(c => c.Status, CardStatus.Done));
        var held = await s.RunAsync();
        held.ActionsAccepted.ShouldBe(0);
        (await s.RowsAsync(held.Id)).Single(r => r.TaskId == f.TaskId).ReasonCode.ShouldBe("done_revision_missing");
        (await f.SentinelAsync()).ShouldBe(f.OriginalBytes);
    }
}

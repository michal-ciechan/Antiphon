using Antiphon.Server.Composition;
using System.Diagnostics;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.TaskParkPublicationKit;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class TaskParkPublicationTests
{

    [Test]
    public async Task C1213_LocalParkBothForms()
    {
        // legacy-only local publisher target -> new park held; omit tail -> foreign accepted.
        foreach (var modern in new[] { false, true })
        {
            await using var w = await PublicationWorld.CreateAsync(cardBranch: modern);
            var tip = await w.CommitAsync("work.txt");
            var result = await w.PrepareAsync();
            result.Outcome.ShouldBe(TaskParkPublicationOutcome.Published, "local-park: " + result.Reason);
            (await w.RemoteShaAsync()).ShouldBe(tip, "local-park");
            result.Evidence!.Request.Binding.FullRef.ShouldBe(w.FullRef);
            (await w.VerifyAsync()).Evidence!.SourceSha.ShouldBe(tip);
            var local = new LocalTaskParkPublisher(w.Git, w.Leases);
            foreach (var foreign in new[] { "refs/heads/feat/card-task-ffffffff", "refs/heads/feat/card-1213-code-ffffffff" })
            {
                var request = result.Evidence.Request with { Binding = result.Evidence.Request.Binding with { FullRef = foreign } };
                (await local.InspectAsync(request, WorkspaceMode.Worktree, w.Repository, null, default)).Reason.ShouldBe("park_invalid_target", "foreign-local-park");
            }
        }
    }

    [Test]
    public async Task C1065_WorkspaceModesPreservePublicationAuthority()
    {
        var task = new AgentTask { Id = Guid.NewGuid(), Workspace = WorkspaceMode.Shared,
            Role = AgentTaskRole.Code, Goal = "Inspect landed source", SourceLandingOperationId = Guid.NewGuid() };
        DelegationReportFormatter.BuildBrief(task, new DelegationSettings())
            .Contains(DelegationReportFormatter.SharedWriteCommitLine, StringComparison.Ordinal)
            .ShouldBeFalse("G-73: SourceLanding custody overrides generic writable instructions");
        await using (var w = await PublicationWorld.CreateAsync())
        {
            var tip = await w.CommitAsync("local.txt");
            var published = await w.PrepareAsync();
            published.Outcome.ShouldBe(TaskParkPublicationOutcome.Published, published.Reason);
            published.Evidence!.SourceSha.ShouldBe(tip);
            (await w.RemoteShaAsync()).ShouldBe(tip);
            (await w.VerifyAsync()).Evidence.ShouldBe(published.Evidence);
            (await w.RowAsync()).PublicationReceiptId.ShouldBe(published.Evidence.ReceiptId);
            await w.EpisodeAsync();
            await File.WriteAllTextAsync(Path.Combine(w.Path, "untracked.cs"), "uncommitted source");
            (await w.PrepareAsync()).Reason.ShouldBe("park_dirty");
            (await w.RemoteShaAsync()).ShouldBe(tip);
            File.Delete(Path.Combine(w.Path, "untracked.cs"));
            await w.GitTextAsync(w.Path, "remote", "remove", "origin");
            (await w.PrepareAsync()).Outcome.ShouldBe(TaskParkPublicationOutcome.Unknown, "unavailable endpoint read");
        }
        foreach (var writer in new[] { "local", "foreign" })
        {
            // The desktop's first publication pushes first; only the refused push reads the remote to name why. A
            // writer whose commit this repository lacks (foreign) cannot be an ancestor either.
            await using var w = await PublicationWorld.CreateAsync();
            await w.CommitAsync("local.txt");
            string other;
            if (writer == "local")
            {
                await w.GitTextAsync(w.Repository, "commit", "--allow-empty", "-m", "remote writer");
                other = await w.GitTextAsync(w.Repository, "rev-parse", "HEAD");
                await w.GitTextAsync(w.Repository, "push", "origin", "HEAD:" + w.FullRef);
            }
            else
            {
                other = await w.GitTextAsync(w.Origin, "-c", "user.name=foreign", "-c", "user.email=foreign@example.invalid",
                    "commit-tree", w.Baseline + "^{tree}", "-p", w.Baseline, "-m", "foreign remote writer");
                await w.GitTextAsync(w.Origin, "update-ref", w.FullRef, other);
            }
            w.Git.Commands.Clear();
            var refused = await w.PrepareAsync();
            refused.Outcome.ShouldBe(TaskParkPublicationOutcome.Held, writer);
            refused.Reason.ShouldBe("park_remote_not_ancestor", writer);
            (await w.RemoteShaAsync()).ShouldBe(other, writer + " remote preserved");
            w.Git.Commands.Single(c => c[0] == "push").ShouldNotContain(a => a.StartsWith("--force") || a.StartsWith('+'), writer);
        }
        await using (var w = await PublicationWorld.CreateAsync(remote: true))
        {
            var tip = await w.CommitAsync("remote.txt");
            var published = await w.PrepareAsync();
            published.Outcome.ShouldBe(TaskParkPublicationOutcome.Published, published.Reason);
            published.Evidence!.SourceSha.ShouldBe(tip);
            (await w.RemoteShaAsync()).ShouldBe(tip);
            (await w.GitTextAsync(w.LocalPath, "rev-parse", "HEAD")).ShouldBe(w.Baseline);
            w.Directory.Client.Calls.ShouldBeGreaterThanOrEqualTo(2);
            (await w.VerifyAsync()).Evidence.ShouldBe(published.Evidence);
            await File.WriteAllTextAsync(System.IO.Path.Combine(w.Path, "dirty.txt"), "source");
            (await w.VerifyAsync()).Outcome.ShouldBe(TaskParkPublicationOutcome.Held);
        }
        await using (var w = await PublicationWorld.CreateAsync(WorkspaceMode.Shared))
        {
            await w.PushAsync();
            w.Git.Commands.Clear();
            (await w.PrepareAsync()).Outcome.ShouldBe(TaskParkPublicationOutcome.Published, "G-68: published Shared");
            w.Git.Commands.Any(c => c[0] == "push").ShouldBeFalse("G-68: Shared never pushes");
            await w.EpisodeAsync();
            await w.CommitAsync("shared-unpublished.txt");
            w.Git.Commands.Clear();
            (await w.PrepareAsync()).Reason.ShouldBe("park_publish_unconfirmed");
            w.Git.Commands.Any(c => c[0] == "push").ShouldBeFalse("G-68: unpublished Shared stays held");
            await w.PushAsync();
            var reservation = await w.Reservations.TryAdmitConsumerAsync(new(w.Key, WorkspaceReservationKind.Launch,
                Guid.NewGuid(), Guid.NewGuid()), default);
            (await w.PrepareAsync()).Reason.ShouldBe("park_other_writer", "G-70");
            await w.Reservations.ReleaseConsumerAsync(reservation.Snapshot!.Id, reservation.Snapshot.Generation, default);
            var otherId = Guid.NewGuid();
            await using (var db = w.Fixture.Db())
            {
                db.AgentTasks.Add(new AgentTask { Id = otherId, RootTaskId = otherId, Goal = "Other writer",
                    Status = AgentTaskStatus.Working, Workspace = WorkspaceMode.Shared, AgentSessionId = w.Fixture.SessionId,
                    WorkingDirectory = w.LocalPath, CreatedAt = DateTime.UtcNow });
                await db.SaveChangesAsync();
            }
            (await w.PrepareAsync()).Reason.ShouldBe("park_other_writer", "G-70 current task owner");
            await using (var db = w.Fixture.Db()) await db.AgentTasks.Where(t => t.Id == otherId).ExecuteDeleteAsync();
            await w.ChangeTaskAsync(t => t.ProgressBaselineJson = TaskProgressJson.SerializeBaseline(
                TaskProgressJson.TryReadBaseline(t.ProgressBaselineJson)! with { Primary = w.Source with { FullRef = "refs/heads/master" } }));
            (await w.PrepareAsync()).Reason.ShouldBe("park_ownership_unknown", "G-69");
        }
        await using (var w = await PublicationWorld.CreateAsync(WorkspaceMode.ReadOnly))
        {
            var clean = await w.PrepareAsync();
            clean.Outcome.ShouldBe(TaskParkPublicationOutcome.NoSourceChanges, clean.Reason);
            clean.Evidence!.SourceSha.ShouldBe(w.Baseline);
            clean.Evidence.RemoteSha.ShouldBeNull();
            (await w.VerifyAsync()).Evidence.ShouldBe(clean.Evidence);
            await w.EpisodeAsync();
            await File.WriteAllTextAsync(System.IO.Path.Combine(w.Path, "write.txt"), "unauthorized");
            (await w.PrepareAsync()).Reason.ShouldBe("park_dirty", "G-71");
            await w.GitTextAsync(w.Path, "add", "write.txt");
            await w.GitTextAsync(w.Path, "commit", "-m", "discovered readonly mutation");
            (await w.PrepareAsync()).Reason.ShouldBe("park_readonly_changed", "G-72");
            w.Git.Commands.Any(c => c[0] == "push").ShouldBeFalse();
        }
    }

    [Test]
    public async Task C1065_CommitInstructionsAndRefusalsRespectOverrides()
    {
        var task = new AgentTask { Id = Guid.NewGuid(), Workspace = WorkspaceMode.Worktree,
            Role = AgentTaskRole.Code, Goal = "Implement the assigned change" };
        var brief = DelegationReportFormatter.BuildBrief(task, new DelegationSettings());
        brief.Contains("Before reporting blocked", StringComparison.Ordinal).ShouldBeTrue("G-76: ordinary writable brief must require publication before block");
        brief.Contains("truthful WIP commit", StringComparison.Ordinal).ShouldBeTrue("G-76");
        foreach (var mode in new[] { WorkspaceMode.Worktree, WorkspaceMode.Shared })
        {
            task.Workspace = mode;
            task.CommitOnSettle = CommitOnSettlePolicy.Never;
            task.RunnerId = "fixture";
            task.RemoteWorktreePath = "/unreachable/owned-mirror";
            task.WorktreeBranch = RemoteWorkspaceService.OwnedBranch(task.Id);
            var excluded = DelegationReportFormatter.BuildBrief(task, new DelegationSettings());
            excluded.Contains("truthful WIP commit", StringComparison.Ordinal).ShouldBeFalse("G-77 NoCommit");
            excluded.ShouldContain(DelegationReportFormatter.DoNotCommitLine);
            excluded.Contains("push after every slice", StringComparison.Ordinal).ShouldBeFalse();
        }
        task.CommitOnSettle = null;
        task.Workspace = WorkspaceMode.ReadOnly;
        DelegationReportFormatter.BuildBrief(task, new DelegationSettings()).Contains("truthful WIP commit", StringComparison.Ordinal).ShouldBeFalse("G-77 ReadOnly");
        task.Workspace = WorkspaceMode.Shared;
        task.SourceLandingOperationId = Guid.NewGuid();
        DelegationReportFormatter.BuildBrief(task, new DelegationSettings()).Contains("truthful WIP commit", StringComparison.Ordinal).ShouldBeFalse("G-77 SourceLanding");

        await using var w = await PublicationWorld.CreateAsync();
        var originalHead = await w.GitTextAsync(w.Path, "rev-parse", "HEAD");
        await File.WriteAllTextAsync(Path.Combine(w.Path, "do-not-autosave.txt"), "retained uncommitted source");
        await w.ChangeTaskAsync(t => t.CommitOnSettle = CommitOnSettlePolicy.Never);
        (await w.PrepareAsync()).Reason.ShouldBe("park_no_commit", "G-74");
        await w.ChangeTaskAsync(t => t.CommitOnSettle = null);
        await using (var sourceLanding = await PublicationWorld.CreateAsync(sourceLanding: true))
        {
            var sourceHead = await sourceLanding.GitTextAsync(sourceLanding.Path, "rev-parse", "HEAD");
            await File.WriteAllTextAsync(Path.Combine(sourceLanding.Path, "retained-source.txt"), "do not autosave");
            (await sourceLanding.PrepareAsync()).Reason.ShouldBe("park_source_landing", "G-73");
            (await sourceLanding.GitTextAsync(sourceLanding.Path, "rev-parse", "HEAD")).ShouldBe(sourceHead);
            (await sourceLanding.GitTextAsync(sourceLanding.Path, "status", "--porcelain")).ShouldContain("retained-source.txt");
            sourceLanding.Directory.Client.Calls.ShouldBe(0);
        }
        await using (var db = w.Fixture.Db())
        {
            db.AgentTaskEvents.Add(new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = w.Fixture.TaskId,
                Type = AgentTaskEventType.CommitRecoveryStarted, Detail = "unresolved", At = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        (await w.PrepareAsync()).Reason.ShouldBe("park_commit_recovery", "G-75");
        await using (var db = w.Fixture.Db())
        {
            (await db.AgentTasks.CountAsync(t => t.ParentTaskId == w.Fixture.TaskId && t.Role == AgentTaskRole.Commit))
                .ShouldBe(0, "no automatic Commit child");
            await db.AgentTaskEvents.Where(e => e.AgentTaskId == w.Fixture.TaskId && e.Type == AgentTaskEventType.CommitRecoveryStarted).ExecuteDeleteAsync();
        }
        await w.ChangeTaskAsync(t => t.ProgressBaselineJson = null);
        (await w.PrepareAsync()).Outcome.ShouldBe(TaskParkPublicationOutcome.Held, "uncertain owner");
        (await w.GitTextAsync(w.Path, "rev-parse", "HEAD")).ShouldBe(originalHead);
        (await w.GitTextAsync(w.Path, "status", "--porcelain")).ShouldContain("do-not-autosave.txt");
        w.Directory.Client.Calls.ShouldBe(0);
    }

    [Test]
    public async Task C1065_PublicationReceiptCannotAuthorizeChangedAttempt()
    {
        // Original observed G-92 regression remains independently executable.
        await using (var f = await BlockedTaskParkFixture.CreateAsync())
        {
            f.Options.Enabled = true;
            var id = (await f.RegisterAsync()).ShouldNotBeNull();
            await using (var db = f.Db())
            {
                var task = await db.AgentTasks.SingleAsync(t => t.Id == f.TaskId);
                task.Result = "A different report after the captured block";
                await db.SaveChangesAsync();
            }
            (await f.AdvanceAsync(id, AgentTaskParkState.Published)).ShouldBeFalse("G-92: report changed");
        }
        await using var w = await PublicationWorld.CreateAsync();
        await w.CommitAsync("receipt-source.txt");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiptReady = new TaskCompletionSource<TaskParkPublicationEvidence>(TaskCreationOptions.RunContinuationsAsynchronously);
        var saveReceipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        w.BeforeReceiptSave = async proof =>
        {
            receiptReady.TrySetResult(proof);
            await saveReceipt.Task.WaitAsync(TimeSpan.FromSeconds(30));
        };
        w.Git.Before = async args =>
        {
            if (args[0] != "status") return;
            entered.TrySetResult();
            await proceed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        };
        var prepare = w.PrepareAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await using var db = w.Fixture.Db();
            await using var tx = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"""SELECT "Id" FROM "AgentTasks" WHERE "Id" = {w.Fixture.TaskId} FOR UPDATE NOWAIT""");
            var intent = await db.AgentTaskParks.SingleAsync(p => p.Id == w.ParkId);
            intent.RepositoryIdentity.ShouldNotBeNull("G-93: committed intent visible while Git is paused");
            intent.PublicationReceiptId.ShouldBeNull();
            await tx.CommitAsync();
        }
        catch
        {
            proceed.TrySetResult(); saveReceipt.TrySetResult();
            await prepare;
            throw;
        }
        finally { proceed.TrySetResult(); }
        w.Git.Before = null;
        var proof = await receiptReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
        var binding = proof.Request.Binding;
        var changes = new (string Label, WorkspaceParkBinding Value)[]
        {
            ("G-78 park", binding with { ParkId = Guid.NewGuid() }),
            ("G-78 action", binding with { ActionId = Guid.NewGuid() }),
            ("G-79 task", binding with { TaskId = Guid.NewGuid() }),
            ("G-80 attempt", binding with { Attempt = binding.Attempt + 1 }),
            ("G-81 block", binding with { BlockEventId = Guid.NewGuid() }),
            ("G-82 token", binding with { TaskConcurrencyToken = Guid.NewGuid() }),
            ("G-83 agent", binding with { AgentId = Guid.NewGuid() }),
            ("G-84 runner", binding with { RunnerId = "replacement" }),
            ("G-85 store", binding with { RunnerStoreId = Guid.NewGuid() }),
            ("G-86 session", binding with { SessionId = Guid.NewGuid() }),
            ("G-87 generation", binding with { AcceptedStartedAt = binding.AcceptedStartedAt.AddSeconds(1) }),
            ("G-88 repository", binding with { RepositoryIdentity = new string('B', 64) }),
            ("G-89 endpoint", binding with { EndpointFingerprint = new string('C', 64) }),
            ("G-90 ref", binding with { FullRef = "refs/heads/master" }),
            ("G-92 report", binding with { ReportDigest = new string('D', 64) }),
            ("baseline", binding with { BaselineSha = new string('e', 40) }),
        };
        foreach (var (label, changed) in changes)
            (await w.AcceptAsync(proof with { Request = proof.Request with { Binding = changed } })).ShouldBeFalse(label);
        foreach (var altered in new[] { proof with { SourceSha = w.Baseline }, proof with { RemoteSha = w.Baseline },
            proof with { Clean = false }, proof with { DescendsFromBaseline = false }, proof with { ReceiptId = Guid.Empty },
            proof with { Request = proof.Request with { Path = w.Repository } } })
            (await w.AcceptAsync(altered)).ShouldBeFalse("G-91 source/receipt alteration");
        (await w.RowAsync()).PublicationReceiptId.ShouldBeNull("wrong receipts never overwrite source intent");
        }
        finally { saveReceipt.TrySetResult(); await prepare; }
        var result = await prepare;
        result.Outcome.ShouldBe(TaskParkPublicationOutcome.Published, result.Reason);
        (await w.AcceptAsync(proof)).ShouldBeTrue("positive control: same source accepted by fresh service");
        (await w.AcceptAsync(proof with { ReceiptId = Guid.NewGuid() })).ShouldBeFalse("immutable receipt id");
        (await w.RowAsync()).SourceSha.ShouldBe(proof.SourceSha);
        (await w.RowAsync()).RunnerSeatReleaseId.ShouldBeNull("publication never reserves release");
        var changedAtIo = false;
        w.Git.Before = async args =>
        {
            if (args[0] != "status" || changedAtIo) return;
            changedAtIo = true;
            await using var db = w.Fixture.Db();
            await db.AgentTaskParks.Where(p => p.Id == w.ParkId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.EndpointFingerprint, new string('F', 64)));
        };
        (await w.AcceptAsync(proof)).ShouldBeFalse("intent changed during the fresh source read");
        w.Git.Before = null;
        await using (var db = w.Fixture.Db())
            await db.AgentTaskParks.Where(p => p.Id == w.ParkId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.EndpointFingerprint, proof.Request.Binding.EndpointFingerprint));
        await w.ChangeTaskAsync(t => t.Result += " changed");
        (await w.AcceptAsync(proof)).ShouldBeFalse("G-92 fresh DB report changed");
        await using var verify = w.Fixture.Db();
        (await verify.RunnerSeatReleases.CountAsync()).ShouldBe(0);
    }
}

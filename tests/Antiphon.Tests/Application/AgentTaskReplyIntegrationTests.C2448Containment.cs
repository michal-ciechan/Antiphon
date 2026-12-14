using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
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
/// CARD-2448 D-4/D-5 (V-4, V-5, R-6, R-7): a Succeeded Merge helper supersedes its owner's pending
/// NeedsResolution land request only when the fetched destination contains the reviewed SHA R and the
/// publication is Preserved (the tip is R, or a merge whose second parent is R). Every other outcome
/// leaves the owner Blocked and the request open, and says why.
/// </summary>
public partial class AgentTaskReplyIntegrationTests
{
    private const string ContainmentUnconfirmed = "merge_helper_containment_unconfirmed";
    private const string IndexPath = "tests/derived-impact-index.json";

    [Test]
    [Timeout(120_000)]
    public async Task C2448_needs_resolution_stays_open_when_the_target_does_not_contain_the_reviewed_sha()
    {
        // Unmoved target: the helper pushed nothing the destination contains.
        var unmoved = await SettleContainmentAsync("unmoved", (_, _) => Task.CompletedTask);
        await AssertStillOpenAsync(unmoved, "unmoved");
        (await ConflictedAsync(unmoved)).ShouldContain(unmoved.ReviewedSha, customMessage: "unmoved");
        (await NotificationsAsync(unmoved)).ShouldBe(1, "unmoved");

        // Content edit: the helper rebased the owner branch and changed a reviewed path.
        string? contentTip = null;
        var content = await SettleContainmentAsync("content", async (repo, reviewed) =>
        {
            contentTip = await PushOwnerBranchEditAsync(repo, reviewed, "work.md", "resolved by hand\n");
        });
        await AssertStillOpenAsync(content, "content");
        var contentDetail = await ConflictedAsync(content);
        contentDetail.ShouldContain(contentTip!, customMessage: "content");
        contentDetail.ShouldContain($"needs a Review whose ReviewedSourceSha is {contentTip}", customMessage: "content");

        // Index-only: the pushed tip differs from R only in the derived-impact index.
        string? indexTip = null;
        var index = await SettleContainmentAsync("index", async (repo, reviewed) =>
        {
            indexTip = await PushOwnerBranchEditAsync(repo, reviewed, IndexPath, "{\"regenerated\":true}\n");
        });
        await AssertStillOpenAsync(index, "index");
        var indexDetail = await ConflictedAsync(index);
        indexDetail.ShouldContain(indexTip!, customMessage: "index");
        indexDetail.ShouldNotContain("needs a Review", customMessage: "an index-only successor needs no new Review");

        // The three unconfirmed arrangements put R on the target first, so only the guard keeps them open.
        var lease = await SettleContainmentAsync("lease-miss", async (repo, reviewed) =>
        {
            await FastForwardTargetAsync(repo, reviewed);
        }, holdLease: true);
        await AssertUnconfirmedAsync(lease, "lease-miss");

        var fetch = await SettleContainmentAsync("fetch-fail", async (repo, reviewed) =>
        {
            await FastForwardTargetAsync(repo, reviewed);
            await repo.GitAsync("fetch", "origin");
            await repo.GitAsync("remote", "set-url", "origin", Path.Combine(repo.Path, "missing-remote.git"));
        });
        await AssertUnconfirmedAsync(fetch, "fetch-fail");

        // CK_AgentTaskLandRequests_OidShape admits only a full lowercase id or null, so the non-full R is null.
        var noFullId = await SettleContainmentAsync("non-full-id", async (repo, reviewed) =>
        {
            await FastForwardTargetAsync(repo, reviewed);
        }, expected: _ => null);
        await AssertUnconfirmedAsync(noFullId, "non-full-id");
    }

    [Test]
    [Timeout(60_000)]
    public async Task C2448_needs_resolution_is_superseded_when_the_target_contains_the_reviewed_sha()
    {
        // P == R: the target fast-forwards to the reviewed commit, which has one parent.
        var fastForward = await SettleContainmentAsync("p-equals-r", async (repo, reviewed) =>
        {
            await FastForwardTargetAsync(repo, reviewed);
        });
        await AssertSupersededAsync(fastForward, "p-equals-r");

        // P^2 == R: the target moved, and the helper merged R from the target tip and pushed the merge.
        var merged = await SettleContainmentAsync("p2-equals-r", async (repo, reviewed) =>
        {
            await repo.GitAsync("checkout", "master");
            await repo.CommitFileAsync("other.md", "target moved\n");
            (await ScratchGitRepo.GitInAsync(repo.Path, "merge", "--no-ff", "--no-edit", reviewed)).Ok.ShouldBeTrue();
            (await ScratchGitRepo.GitInAsync(repo.Path, "rev-parse", "HEAD^2")).StdOut.Trim().ShouldBe(reviewed);
            await repo.GitAsync("push", "origin", "master");
        });
        await AssertSupersededAsync(merged, "p2-equals-r");
    }

    private sealed record ContainmentArrangement(Guid OwnerId, Guid RequestId, Guid HelperId, string ReviewedSha);

    /// <summary>
    /// A scratch repository with a local bare origin, a reviewed commit R on the owner branch, a Blocked
    /// Worktree owner whose pending NeedsResolution request (RecoveryMode None) expects R, and a Merge
    /// child settled Succeeded through OnTurnEndAsync. <paramref name="arrange"/> moves refs before settlement.
    /// </summary>
    private static async Task<ContainmentArrangement> SettleContainmentAsync(string name,
        Func<ScratchGitRepo, string, Task> arrange, bool holdLease = false, Func<string, string?>? expected = null)
    {
        using var repo = new ScratchGitRepo("antiphon-c2448-" + name);
        using var remote = new DelegationWorktreeTests.TemporaryDirectory("antiphon-c2448-" + name + "-remote");
        await ScratchGitRepo.GitInAsync(remote.Path, "init", "--bare");
        await repo.CommitFileAsync("shared.md", "base\n");
        await repo.GitAsync("remote", "add", "origin", remote.Path);
        await repo.GitAsync("push", "-u", "origin", "master");
        const string branch = "feat/card-task-c2448";
        await repo.GitAsync("checkout", "-b", branch);
        await repo.CommitFileAsync("work.md", "reviewed work\n");
        var reviewed = (await ScratchGitRepo.GitInAsync(repo.Path, "rev-parse", "HEAD")).StdOut.Trim();
        await repo.GitAsync("push", "origin", $"HEAD:refs/heads/{branch}");
        await arrange(repo, reviewed);

        var ownerId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        await using (var db = CreateContext())
        {
            db.AgentTasks.Add(new AgentTask
            {
                Id = ownerId, RootTaskId = ownerId, Title = "C2448 owner " + name, Goal = "land the reviewed work",
                Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
                WorkingDirectory = repo.Path, WorktreePath = repo.Path, RepoPath = repo.Path,
                WorktreeBranch = branch, MergeTargetRef = "master",
                Status = AgentTaskStatus.Blocked, FailureReason = "Landing rebase conflicted.",
                CurrentLandRequestId = requestId, LandRequestedAt = DateTime.UtcNow.AddMinutes(-5),
                LandStartedAt = DateTime.UtcNow.AddMinutes(-4), LandAttempt = 1, CreatedAt = DateTime.UtcNow,
            });
            db.AgentTaskLandRequests.Add(new AgentTaskLandRequest
            {
                Id = requestId, TaskId = ownerId, RequestedAt = DateTime.UtcNow.AddMinutes(-5),
                LastEvaluatedAt = DateTime.UtcNow, LastProgressAt = DateTime.UtcNow,
                State = LandRequestState.NeedsResolution, IsPending = true, RecoveryMode = LandRecoveryMode.None,
                ReplyTo = AgentTaskReplyTo.Session, ParentSessionId = null,
                ExpectedSourceSha = expected is null ? reviewed : expected(reviewed),
            });
            await db.SaveChangesAsync();
        }
        var (helper, sessionId) = await SeedDispatchedTaskAsync(repo.Path, configure: t =>
        {
            t.RootTaskId = ownerId;
            t.ParentTaskId = ownerId;
            t.Role = AgentTaskRole.Merge;
            t.ModelLevel = AgentModelLevel.High;
        });
        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(helper.Id), "Resolved and pushed.");

        var git = new LandingGit();
        var leases = new RepositoryMutationLease(git);
        var factory = new TestScopeFactory(configureServices: services =>
        {
            services.AddSingleton<ILandingGit>(git);
            services.AddSingleton<IRepositoryMutationLease>(leases);
        });
        RepositoryLease? held = null;
        try
        {
            if (holdLease)
                held = (await new RepositoryMutationLease(git).TryAcquireAsync(repo.Path, CancellationToken.None))
                    .ShouldNotBeNull(name + ": the test holds the repository lease");
            await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);
        }
        finally
        {
            if (held is not null) await held.DisposeAsync();
        }

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == helper.Id)).Status.ShouldBe(AgentTaskStatus.Succeeded, name);
        return new ContainmentArrangement(ownerId, requestId, helper.Id, reviewed);
    }

    private static async Task FastForwardTargetAsync(ScratchGitRepo repo, string reviewed) =>
        await repo.GitAsync("push", "origin", $"{reviewed}:refs/heads/master");

    /// <summary>A linear successor of R that changes one path, pushed over the owner branch. Returns P.</summary>
    private static async Task<string> PushOwnerBranchEditAsync(ScratchGitRepo repo, string reviewed, string path, string content)
    {
        await repo.GitAsync("checkout", "--detach", reviewed);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(repo.Path, path))!);
        await File.WriteAllTextAsync(Path.Combine(repo.Path, path), content);
        await repo.GitAsync("add", path);
        await repo.GitAsync("commit", "-m", "helper edit " + path);
        var pushed = (await ScratchGitRepo.GitInAsync(repo.Path, "rev-parse", "HEAD")).StdOut.Trim();
        await repo.GitAsync("push", "--force", "origin", "HEAD:refs/heads/feat/card-task-c2448");
        return pushed;
    }

    private static async Task AssertStillOpenAsync(ContainmentArrangement arranged, string name)
    {
        await using var db = CreateContext();
        var request = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == arranged.RequestId);
        request.State.ShouldBe(LandRequestState.NeedsResolution, name);
        request.IsPending.ShouldBeTrue(name);
        request.TerminalEventId.ShouldBeNull(name);
        var owner = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == arranged.OwnerId);
        owner.Status.ShouldBe(AgentTaskStatus.Blocked, name);
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == arranged.OwnerId
            && e.Type == AgentTaskEventType.Warning)).ShouldBe(1, name);
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == arranged.OwnerId
            && e.Type == AgentTaskEventType.Merged)).ShouldBe(0, name);
    }

    private static async Task<string> ConflictedAsync(ContainmentArrangement arranged)
    {
        await using var db = CreateContext();
        var conflict = await db.AgentTaskEvents.AsNoTracking().SingleAsync(e => e.AgentTaskId == arranged.OwnerId
            && e.Type == AgentTaskEventType.Conflicted && e.LandRequestId == arranged.RequestId);
        conflict.Detail.ShouldContain(DelegationReportFormatter.Short(arranged.HelperId));
        return conflict.Detail;
    }

    private static async Task<int> NotificationsAsync(ContainmentArrangement arranged)
    {
        await using var db = CreateContext();
        return await db.AgentTaskLandNotifications.CountAsync(n => n.RequestId == arranged.RequestId
            && n.Kind == LandNotificationKind.Conflict);
    }

    private static async Task AssertUnconfirmedAsync(ContainmentArrangement arranged, string name)
    {
        await using var db = CreateContext();
        var warning = await db.AgentTaskEvents.AsNoTracking().SingleAsync(e => e.AgentTaskId == arranged.OwnerId
            && e.Type == AgentTaskEventType.Warning);
        warning.Detail.ShouldContain(ContainmentUnconfirmed, customMessage: name);
        var request = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == arranged.RequestId);
        request.State.ShouldBe(LandRequestState.NeedsResolution, name);
        request.IsPending.ShouldBeTrue(name);
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == arranged.OwnerId)).Status
            .ShouldBe(AgentTaskStatus.Blocked, name);
    }

    private static async Task AssertSupersededAsync(ContainmentArrangement arranged, string name)
    {
        await using var db = CreateContext();
        var request = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == arranged.RequestId);
        request.State.ShouldBe(LandRequestState.Superseded, name);
        request.IsPending.ShouldBeFalse(name);
        var owner = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == arranged.OwnerId);
        owner.Status.ShouldBe(AgentTaskStatus.Succeeded, name);
        var merged = await db.AgentTaskEvents.AsNoTracking().SingleAsync(e => e.AgentTaskId == arranged.OwnerId
            && e.Type == AgentTaskEventType.Merged);
        merged.Id.ShouldBe(request.TerminalEventId!.Value, name);
        merged.Detail.ShouldContain("contains", customMessage: name);
        merged.Detail.ShouldContain(arranged.ReviewedSha, customMessage: name);
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == arranged.OwnerId
            && e.Type == AgentTaskEventType.Warning)).ShouldBe(0, name);
    }
}

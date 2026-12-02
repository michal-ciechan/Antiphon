using Antiphon.SessionRunner.Contracts;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Inventories exact task attempts for a Done generation. Discovery never grants deletion
/// authority and continues after every known endpoint completes, including after restart.
/// </summary>
public sealed class CardWorktreeCleanupService(ICardWorktreeCleanupStore store, IUnitOfWork unitOfWork,
    ITaskWorkspaceContextReader workspaces, TimeProvider clock, CardWorktreeCleanupExecutor? executor = null)
{
    internal Func<CancellationToken, Task>? BeforeInventorySaveAsync { get; set; }

    public async Task<WorktreeRemoval> TryCleanupLocalAsync(Guid targetId, Guid? runId, CancellationToken ct)
    {
        if (executor is null) return new(false, false, false, "cleanup_executor_unavailable");
        var target = await store.ReadTargetWithEndpointsAsync(targetId, ct);
        var task = await store.ReadTaskAsync(target.TaskId, ct);
        if (await DesktopWorkspaceCleanup.DecideAsync(workspaces, task, ct) is { } desktop)
        {
            if (desktop.DesktopCleanupDisposition == DesktopCleanupDisposition.NotRequired)
            {
                target.DesktopWorkspaceKind = task.DesktopWorkspaceKind;
                target.TaskRefWorkspaceBindingId = task.TaskRefWorkspaceBindingId;
                target.DesktopCleanupDisposition = DesktopCleanupDisposition.NotRequired;
                await unitOfWork.SaveAsync(ct);
            }
            return desktop;
        }
        var endpoint = target.Endpoints.SingleOrDefault(e => e.EndpointIdentity == "local");
        if (endpoint is null)
        {
            endpoint = new CardWorktreeCleanupEndpoint
            {
                Id = Guid.NewGuid(), TargetId = target.Id, EndpointIdentity = "local", RepositoryPath = target.RepositoryPath,
                WorktreePath = target.WorktreePath, SourceFullRef = target.SourceFullRef, UpdatedAt = clock.GetUtcNow().UtcDateTime
            };
            target.Endpoints.Add(endpoint);
            store.Add(endpoint);
            await unitOfWork.SaveAsync(ct);
        }
        return await executor.TryAsync(endpoint.Id, runId, ct);
    }

    public async Task<IReadOnlyList<Guid>> DiscoverAsync(Guid cardId, CancellationToken ct)
    {
        // Inventory is non-destructive. Uniqueness converges competing callbacks; deletion
        // admission must independently serialize with the card writer and workspace users.
        await using var transaction = await unitOfWork.BeginAsync(ct, joinExisting: false);
        var card = await store.FindCardAsync(cardId, ct);
        if (card is null || card.Status != CardStatus.Done)
        {
            await RevokeUnissuedAsync(cardId, null, ct);
            await unitOfWork.SaveAsync(ct);
            await transaction.CommitAsync(ct);
            return [];
        }

        // Archive/content edits are not generations. A Done-to-Done column move does not
        // manufacture another authority; the last transition into Done owns the generation.
        var revision = await store.FindDoneRevisionAsync(cardId, ct);
        if (revision is null)
        {
            await transaction.CommitAsync(ct);
            return []; // A legacy status without an immutable move is not deletion authority.
        }
        await RevokeUnissuedAsync(cardId, revision.Id, ct);
        var cleanup = await store.FindCleanupAsync(cardId, revision.Id, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        if (cleanup is null)
        {
            cleanup = new CardWorktreeCleanup
            {
                Id = Guid.NewGuid(), CardId = cardId, DoneRevisionId = revision.Id,
                DoneAt = revision.CreatedAt, CreatedAt = now
            };
            store.Add(cleanup);
        }
        var existing = await store.ReadTargetsAsync(cleanup.Id, ct);
        var tasks = await store.ReadCardTasksAsync(cardId, ct);
        var taskIds = tasks.Select(t => t.Id).ToArray();
        var bindings = await store.ReadMirrorBindingsAsync(taskIds, ct);
        var mirrorEndpoints = await store.ReadMirrorEndpointsAsync(cleanup.Id, ct);
        var current = new List<Guid>();
        foreach (var task in tasks)
        {
            var repository = WorkspaceReservationKey.NormalizePath(task.RepoPath);
            var path = WorkspaceReservationKey.NormalizePath(task.WorktreePath);
            var branch = WorkspaceReservationKey.NormalizeRef(task.WorktreeBranch);
            var identity = Digest(repository + "\n" + path + "\n" + branch);
            var desktop = await DesktopWorkspaceCleanup.DecideAsync(workspaces, task, ct);
            var target = existing.SingleOrDefault(t => t.TaskId == task.Id && t.TaskAttempt == task.Attempt && t.WorkspaceIdentity == identity);
            if (target is null)
            {
                target = new CardWorktreeCleanupTarget
                {
                    Id = Guid.NewGuid(), CleanupId = cleanup.Id, TaskId = task.Id,
                    TaskAttempt = task.Attempt, WorkspaceIdentity = identity, RepositoryPath = repository,
                    WorktreePath = path, SourceFullRef = branch, CreatedAt = now,
                    DesktopWorkspaceKind = task.DesktopWorkspaceKind, TaskRefWorkspaceBindingId = task.TaskRefWorkspaceBindingId,
                    DesktopCleanupDisposition = desktop?.DesktopCleanupDisposition ?? DesktopCleanupDisposition.Required,
                    ExclusionReason = ClassifyOwnership(task, path, branch) ?? desktop?.Residue
                };
                store.Add(target);
                if (target.ExclusionReason is null && desktop is null)
                    target.Endpoints.Add(new CardWorktreeCleanupEndpoint
                    {
                        Id = Guid.NewGuid(), TargetId = target.Id, EndpointIdentity = "local",
                        RepositoryPath = repository, WorktreePath = path, SourceFullRef = branch,
                        State = CardWorktreeCleanupEndpointState.Pending, UpdatedAt = now
                    });
                // A historical remote path alone does not identify a runner store or task
                // creation. Guarded mirror discovery must provide that independent binding.
            }
            target.DesktopWorkspaceKind = task.DesktopWorkspaceKind;
            target.TaskRefWorkspaceBindingId = task.TaskRefWorkspaceBindingId;
            target.DesktopCleanupDisposition = desktop?.DesktopCleanupDisposition ?? DesktopCleanupDisposition.Required;
            target.ExclusionReason = ClassifyOwnership(task, path, branch) ?? desktop?.Residue;
            current.Add(target.Id);
            // C1017_MultipleMirrorsRemainDistinct: binding rows, including historical stores,
            // own endpoint identity; local completion does not suppress their discovery.
            foreach (var binding in bindings.Where(b => b.TaskId == task.Id))
            {
                var mirrorTarget = target;
                if (binding.Attempt != task.Attempt)
                {
                    mirrorTarget = existing.SingleOrDefault(t => t.TaskId == task.Id
                        && t.TaskAttempt == binding.Attempt && t.WorkspaceIdentity == identity);
                    if (mirrorTarget is null)
                    {
                        mirrorTarget = new CardWorktreeCleanupTarget
                        {
                            Id = Guid.NewGuid(), CleanupId = cleanup.Id, TaskId = task.Id,
                            TaskAttempt = binding.Attempt, WorkspaceIdentity = identity,
                            RepositoryPath = repository, WorktreePath = path, SourceFullRef = branch,
                            CreatedAt = now, ExclusionReason = ClassifyOwnership(task, path, branch) ?? desktop?.Residue,
                            DesktopWorkspaceKind = task.DesktopWorkspaceKind, TaskRefWorkspaceBindingId = task.TaskRefWorkspaceBindingId,
                            DesktopCleanupDisposition = desktop?.DesktopCleanupDisposition ?? DesktopCleanupDisposition.Required
                        };
                        existing.Add(mirrorTarget);
                        store.Add(mirrorTarget);
                    }
                }
                if (mirrorEndpoints.Any(e => e.TargetId == mirrorTarget.Id && e.MirrorBindingId == binding.Id)) continue;
                var mirror = new CardWorktreeCleanupEndpoint
                {
                    Id = Guid.NewGuid(), TargetId = mirrorTarget.Id, EndpointIdentity = "mirror:" + binding.Id.ToString("D"),
                    MirrorBindingId = binding.Id, RunnerId = binding.RunnerId, RunnerStoreId = binding.RunnerStoreId,
                    RepositoryPath = binding.RepositoryIdentity, WorktreePath = binding.WorktreePath,
                    SourceFullRef = binding.SourceFullRef, CommonDirectory = binding.CommonDirectory,
                    GitDirectory = binding.GitDirectory, UpdatedAt = now,
                    State = CardWorktreeCleanupEndpointState.Pending
                };
                mirrorEndpoints.Add(mirror);
                store.Add(mirror);
            }
        }
        cleanup.LastDiscoveredAt = now;
        if (BeforeInventorySaveAsync is not null) await BeforeInventorySaveAsync(ct);
        if (await unitOfWork.TrySaveAsync(ct, captureConcurrencyConflict: false) is SaveOutcome.DuplicateKey)
        {
            // Another discovery committed this generation/attempt first. Read its durable
            // result after rolling back our whole inventory; no failed tracked row survives.
            await transaction.RollbackAsync(ct);
            await transaction.DisposeAsync();
            unitOfWork.Discard();
            return await store.ReadCommittedTargetIdsAsync(cardId, revision.Id, ct);
        }
        await transaction.CommitAsync(ct);
        return current;
    }

    private async Task RevokeUnissuedAsync(Guid cardId, Guid? currentRevision, CancellationToken ct)
    {
        var endpoints = await store.ReadRevocableEndpointsAsync(cardId, currentRevision, ct);
        foreach (var endpoint in endpoints)
        {
            endpoint.State = CardWorktreeCleanupEndpointState.Revoked;
            endpoint.Reason = "done_generation_revoked";
            endpoint.UpdatedAt = clock.GetUtcNow().UtcDateTime;
            endpoint.ConcurrencyToken = Guid.NewGuid();
        }
    }

    internal static string? ClassifyOwnership(AgentTask task, string path, string branch, string? managedRoot = null)
    {
        if (task.SourceLandingOperationId is not null) return "source_landing_excluded";
        if (task.Workspace != WorkspaceMode.Worktree) return "shared_or_borrowed_workspace";
        if (string.IsNullOrWhiteSpace(task.RepoPath) || string.IsNullOrWhiteSpace(path)) return "identity_unknown";
        if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly)
            return task.TaskRefWorkspaceBindingId is null || task.TaskRefWorkspaceBindingId == Guid.Empty
                ? "ref_only_binding_required" : null;
        if (DesktopWorkspaceCleanup.Reason(task) is { } desktopReason) return desktopReason;
        var shortId = task.Id.ToString("N")[..8];
        if (Path.GetFileName(path) != "card-task-" + shortId || !DelegateBranchName.IsOwned(branch, task.Id))
            return "ordinary_owner_required";
        if (WorkspaceReservationKey.PathsEqual(path, task.RepoPath)
            || managedRoot is not null && !WorkspaceReservationKey.PathsEqual(Path.GetDirectoryName(path) ?? "", managedRoot))
            return "ordinary_owner_required";
        return null;
    }

    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

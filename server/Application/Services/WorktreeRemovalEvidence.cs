using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Server.Infrastructure.Files;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class WorktreeRemovalEvidence(IServiceScopeFactory scopes) : IWorktreeRemovalEvidence
{
    public async Task<AgentTaskLanding?> ReadAsync(Guid operationId, CancellationToken ct)
    {
        // Independent context: unsaved tracked mutations cannot authorize deletion.
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorktreeRemovalEvidenceStore>();
        var op = await store.ReadLandingAsync(operationId, ct);
        if (op is null) return null;
        var task = await store.ReadTaskAsync(op.TaskId, ct);
        if (task is null || task.ActiveLandingId != op.Id
            || task.SourceLandingOperationId is not null || task.Role == AgentTaskRole.Mutation
            || (op.RecoveryMode == LandRecoveryMode.None
                ? task.Status != AgentTaskStatus.Succeeded
                : task.Role != AgentTaskRole.Code || op.RecoveryOwnerStatus is not { } approved
                    || !LandApproval.RecoveryStatusEligible(approved)
                    || LandApproval.RecoveryOwnerInUse(task.Status))
            || FullRef(task.WorktreeBranch) != op.SourceFullRef
            || FullRef(task.MergeTargetRef ?? "master") != op.TargetFullRef
            || !SamePath(task.RepoPath, op.RepositoryPath) || !SamePath(task.WorktreePath, op.WorktreePath)) return null;
        return op;
    }

    public async Task<VerificationRemovalAuthority?> ReadVerificationAsync(WorktreeRemovalRequest request, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorktreeRemovalEvidenceStore>();
        var git = scope.ServiceProvider.GetRequiredService<ILandingGit>();
        var manager = scope.ServiceProvider.GetRequiredService<IWorktreeManager>();
        try
        {
            var task = await store.ReadTaskAsync(request.Source.TaskId, ct);
            if (request.Purpose != WorktreeRemovalPurpose.Verification || task is null
                || task.Role != AgentTaskRole.Mutation || task.Workspace != WorkspaceMode.Worktree
                || task.Status is not (AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Canceled)
                || task.SourceLandingOperationId is not Guid operationId || task.VerificationCustodyContractVersion != 1
                || task.VerificationCleanupSealJson is null || task.VerificationCreationJson is null
                || task.SourceLandingSha != request.ExpectedSourceSha || task.WorktreeBaseSha != task.SourceLandingSha
                || task.MergeTargetRef is not null || string.IsNullOrWhiteSpace(task.Result)) return null;
            var seal = JsonSerializer.Deserialize<VerificationCleanupSeal>(task.VerificationCleanupSealJson)!;
            var creation = JsonSerializer.Deserialize<VerificationCreationCoordinates>(task.VerificationCreationJson)!;
            if (seal.Id != request.VerificationSealId || seal.Revision != task.VerificationExecutionRevision
                || seal.Creation != creation || creation.Branch != $"feat/card-task-{DelegationReportFormatter.Short(task.Id)}"
                || task.WorktreeBranch != creation.Branch || request.Source.SourceFullRef != "refs/heads/" + creation.Branch
                || !SamePath(creation.RepositoryPath, request.Source.RepositoryPath)
                || !SamePath(task.RepoPath, creation.RepositoryPath) || !SamePath(task.WorktreePath, creation.WorktreePath)
                || !SamePath(creation.WorktreePath, request.Source.WorktreePath)
                || !SamePath(creation.WorktreeGitDirectory, request.GitDirectory)
                || !SamePath(creation.CommonGitDirectory, request.CommonDirectory)) return null;
            var op = await store.ReadLandingAsync(operationId, ct);
            if (op is null || !new AgentTaskLandingState().HasPublication(op) || op.VerifiedSourceSha != task.SourceLandingSha
                || !SamePath(op.CommonDirectory, creation.CommonGitDirectory)) return null;
            // CARD-0604 D-19 / G-38. For a task bound to a remote runner the snapshot, its
            // metadata and its restoration record are all on that runner. Every read below goes
            // through the workspace seam, and the desktop filesystem is never consulted -- a
            // local read here would answer "absent" about a snapshot that exists and is intact.
            var remote = task.RunnerId is null ? null
                : scope.ServiceProvider.GetService<IVerificationWorkspaceDirectory>()?.Resolve(task.RunnerId);
            if (remote is not null)
            {
                var inspection = await remote.InspectAsync(creation.WorktreePath, ct);
                if (inspection.CreationId != creation.CreationId || inspection.InitialSha != task.SourceLandingSha
                    || !string.Equals(inspection.Branch, creation.Branch, StringComparison.Ordinal)
                    || !string.Equals(inspection.RepositoryPath, creation.RepositoryPath, StringComparison.Ordinal)
                    || !string.Equals(inspection.WorktreePath, creation.WorktreePath, StringComparison.Ordinal)
                    || !string.Equals(inspection.GitDirectory, creation.WorktreeGitDirectory, StringComparison.Ordinal)) return null;
            }
            else
            {
                var metadata = await manager.ReadVerificationCreationAsync(creation.WorktreePath, ct);
                if (metadata is null || metadata.CreationId != creation.CreationId || metadata.InitialSha != task.SourceLandingSha
                    || metadata.Branch != creation.Branch || !SamePath(metadata.RepositoryPath, creation.RepositoryPath)
                    || !SamePath(metadata.WorktreePath, creation.WorktreePath) || !SamePath(metadata.GitDirectory, creation.WorktreeGitDirectory)) return null;
            }
            var executions = await store.ReadExecutionsAsync(task.Id, ct);
            if (executions.Count != seal.Revision || !executions.Select(e => e.Id).Order().SequenceEqual(seal.Executions.Order())
                || executions.Count == 0 && !seal.NeverReserved) return null;
            foreach (var row in executions)
            {
                var binding = JsonSerializer.Deserialize<VerificationExecutionBinding>(row.BindingJson)!;
                if (binding.Source != new VerificationSourceIdentity(task.Id, operationId, task.SourceLandingSha!)
                    || binding.Creation != creation || binding.CustodyContractVersion != 1
                    // CARD-0604 D-19: membership, not a Windows literal. Which backend this
                    // particular execution had to use is settled at reservation against the
                    // runner that produced it, not re-guessed while reading its restoration.
                    || !VerificationCustodyBackends.IsSupported(binding.Backend)) return null;
                new VerificationReceiptPolicy().ValidateImported(row, binding);
            }
            var sessionIds = executions.Select(e => e.SessionId).ToList();
            if (await store.HasLiveSessionAsync(sessionIds, ct)
                || await store.HasLiveAgentAsync(task.AgentId, ct)) return null;
            var livePaths = await store.ReadLivePathsAsync(task.Id, ct);
            foreach (var path in livePaths)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                if (DelegationWorkspaceResolver.IsWithinRoot(path, creation.WorktreePath)) return null;
                if (Directory.Exists(path) && DelegationWorkspaceResolver.IsWithinRoot(await git.CanonicalDirectoryAsync(path, ct), creation.WorktreePath)) return null;
            }
            byte[] evidenceBytes;
            if (remote is not null)
            {
                // The runner applies the identical common-git-dir rule and symlink refusal on its
                // own side; what arrives here is bytes or nothing.
                if (await remote.ReadRestorationAsync(creation.CommonGitDirectory, operationId, task.Id, ct)
                    is not { } bytes) return null;
                evidenceBytes = bytes;
            }
            else
            {
                var root = Path.Combine(creation.CommonGitDirectory, "antiphon", "verification", operationId.ToString("N"), task.Id.ToString("N"));
                var canonicalRoot = await git.CanonicalDirectoryAsync(root, ct);
                if (!SamePath(root, canonicalRoot) || canonicalRoot.StartsWith(creation.WorktreePath + Path.DirectorySeparatorChar,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return null;
                var evidencePath = Path.Combine(root, "restoration.json");
                if ((File.GetAttributes(evidencePath) & FileAttributes.ReparsePoint) != 0) return null;
                evidenceBytes = await File.ReadAllBytesAsync(evidencePath, ct);
            }
            var restoration = JsonSerializer.Deserialize<VerificationRestoration>(evidenceBytes, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (restoration is null || restoration.SchemaVersion != 1 || !restoration.Restored
                || restoration.Source != new VerificationSourceIdentity(task.Id, operationId, task.SourceLandingSha!)
                || restoration.CreationId != creation.CreationId || string.IsNullOrWhiteSpace(restoration.Disposition)
                || restoration.Outputs is null
                || restoration.ReportSha256 != Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(task.Result)))) return null;
            return new(seal, restoration, task.VerificationCleanupStartedAt);
        }
        catch (Exception ex) when (ex is JsonException or VerificationCustodyException or IOException or UnauthorizedAccessException or ArgumentException)
        { return null; }
    }

    public async Task<TaskWorktreeRetirement?> ReadRetirementAsync(Guid retirementId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorktreeRemovalEvidenceStore>();
        var row = await store.ReadRetirementAsync(retirementId, ct);
        if (row is null || !row.Active || row.SchemaVersion != 1) return null;
        var task = await store.ReadTaskAsync(row.TaskId, ct);
        var cardDone = await store.HasCardDoneIntentAsync(retirementId, row.CommandIntentId, ct);
        if (task is null || task.Attempt != row.TaskAttempt
            || !cardDone && (task.Role == AgentTaskRole.Mutation || task.SourceLandingOperationId is not null
                || task.RepairSourceTaskId is not null)
            || task.Status is not (AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Canceled))
            return null;
        // An obligation can be declared after retirement read the owner, even at the same revision.
        if (row.CallerIdentity == TaskWorktreeRetirementService.SystemCallerIdentity && row.ReportDigest is null
            && !TaskWorktreeRetirementService.MatchesReportAbsence(row, task))
            return null;
        return row;
    }

    public async Task<UnclaimedCreationVerdict> ReadUnclaimedCreationAsync(WorktreeCreationRecord creation, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<IWorktreeRemovalEvidenceStore>();
        // The record on disk, not the caller's copy: a new creation at this path writes a new one before anything else.
        var saved = await services.GetRequiredService<IWorktreeManager>().ReadCreationAsync(creation.WorktreePath, ct);
        if (saved is null || saved.CreationId != creation.CreationId || saved.Branch != creation.Branch
            || saved.StartSha != creation.StartSha || !SamePath(saved.RepositoryPath, creation.RepositoryPath)
            || !SamePath(saved.WorktreePath, creation.WorktreePath))
            return new(null, "creation_record_changed");
        if (!DelegateBranchName.TryParse(saved.Branch, out var name)
            || Path.GetFileName(Path.TrimEndingDirectorySeparator(saved.WorktreePath)) != "card-task-" + name.ShortId)
            return new(null, "creation_owner_unknown");
        // No row at all proves nothing: another server with another database can have made this folder.
        var owners = await store.ReadTasksByShortIdAsync(name.ShortId, ct);
        if (owners.Count != 1) return new(null, owners.Count == 0 ? "creation_owner_unknown" : "creation_owner_ambiguous");
        var task = owners[0];
        UnclaimedCreationVerdict Keep(string reason) => new(task.Id, reason);
        if (await store.IsWorktreeRecordedAsync(saved.WorktreePath, saved.Branch, ct)
            || !string.IsNullOrWhiteSpace(task.WorktreePath) || !string.IsNullOrWhiteSpace(task.WorktreeBranch))
            return Keep("creation_claimed");
        if (task.Status is not (AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Canceled))
            return Keep("creation_owner_live");
        if (DesktopWorkspaceCleanup.Reason(task) is not null || task.Role == AgentTaskRole.Mutation
            || task.SourceLandingOperationId is not null || task.VerificationCreationJson is not null
            || task.RepoPath is not null && !SamePath(task.RepoPath, saved.RepositoryPath))
            return Keep("creation_owner_special");
        var settled = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime
            - TimeSpan.FromMinutes((services.GetService<IOptions<WorktreeResidueSettings>>()?.Value ?? new()).MinSettledMinutes);
        if (task.CompletedAt is not { } ended || ended > settled || saved.LastTouchedAt.UtcDateTime > settled)
            return Keep("creation_owner_settling");
        if (services.GetService<WorkspaceUseAdmission>() is not { } admission)
            return Keep("creation_use_unknown");
        if (task.RemoteWorkspaceSlotId is not null && task.RemoteWorkspaceSlotReleasedAt is null
            || await admission.HasLiveUseAsync(saved.WorktreePath, "refs/heads/" + saved.Branch, saved.RepositoryPath, task.Id, ct)
            || await IsNamedByOpenTaskAsync(services.GetRequiredService<IPublishedBranchDeletionDependentsStore>(), task.Id, saved.Branch, ct))
            return Keep("creation_in_use");
        return new(task.Id, null);
    }

    /// <summary>An open task that merges into the branch, starts from it, or follows, repairs or reviews its owner.</summary>
    private static async Task<bool> IsNamedByOpenTaskAsync(
        IPublishedBranchDeletionDependentsStore store, Guid owner, string branch, CancellationToken ct) =>
        await PublishedBranchDeletionDependents.FindOpenAsync(store, owner, "refs/heads/" + branch, ct) is not null
        || (await store.ListOpenLinksAsync(owner, ct)).Exists(t =>
            t.ParentTaskId == owner || t.FollowUpOfTaskId == owner || t.ReviewSubjectTaskId == owner || t.VerificationSubjectTaskId == owner
            || new[] { t.MergeTargetRef, t.WorktreeBaseRequestedRef, t.WorktreeBaseRef, t.WorktreeBaseBranch }
                .Any(name => DesktopLegacyReleasePolicyService.NamesBranch(name, branch)));

    public async Task<bool> CanDisposeCardDoneAsync(WorktreeRemovalRequest request, CancellationToken ct)
    {
        if (request.CardDoneEndpointId is not Guid endpointId || !request.HasDeletionIntent) return false;
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorktreeRemovalEvidenceStore>();
        var endpoint = await store.ReadEndpointAsync(endpointId, ct);
        if (endpoint?.OperationId is not Guid operationId || endpoint.IntentAt is null
            || endpoint.State is CardWorktreeCleanupEndpointState.Pending or CardWorktreeCleanupEndpointState.Revoked
            || endpoint.Target.TaskId != request.Source.TaskId || endpoint.Target.RetirementId != request.RetirementId
            || endpoint.SourceSha != request.ExpectedSourceSha || endpoint.SourceFullRef != request.Source.SourceFullRef
            || !SamePath(endpoint.RepositoryPath, request.Source.RepositoryPath)
            || !SamePath(endpoint.WorktreePath, request.Source.WorktreePath)
            || !SamePath(endpoint.CommonDirectory, request.CommonDirectory)
            || !SamePath(endpoint.GitDirectory, request.GitDirectory)) return false;
        var task = await store.ReadTaskAsync(endpoint.Target.TaskId, ct);
        if (task is null || task.CardId != endpoint.Target.Cleanup.CardId || task.Attempt != endpoint.Target.TaskAttempt
            || task.Status is not (AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Canceled)
            || CardDoneArtifactPreservation.Digest(task.Result) != endpoint.ReportDigest
            || !SamePath(task.RepoPath, endpoint.RepositoryPath) || !SamePath(task.WorktreePath, endpoint.WorktreePath)
            || FullRef(task.WorktreeBranch) != endpoint.SourceFullRef) return false;
        if (CardWorktreeCleanupService.ClassifyOwnership(task, endpoint.WorktreePath, endpoint.SourceFullRef) is not null)
            return false;
        // Reopen after the committed intent does not revoke this exact command. The durable
        // reservation still fences these coordinates; another endpoint must obtain a new intent.
        var missingReviewed = false;
        if (endpoint.Target.LandingOperationId is Guid publicationId)
        {
            if (request.Purpose != WorktreeRemovalPurpose.Publication || request.LandingId != publicationId
                || task.ActiveLandingId != publicationId || request.CleanupContext?.RequestId != operationId
                || !await store.HasPendingCleanupAsync(operationId, task.Id, publicationId, ct)) return false;
            var fences = await store.ReadHistoricalFencesAsync(task.Id, ct);
            var key = WorkspaceReservationKey.For(endpoint.WorktreePath, endpoint.SourceFullRef, endpoint.RepositoryPath);
            if (!fences.Any(r => WorkspaceReservationKey.Same(r.CanonicalPath, r.SourceFullRef, r.CommonDirectory, key))) return false;
        }
        else
        {
            var retirement = await store.ReadRetirementAsync(request.RetirementId, ct);
            if (request.Purpose != WorktreeRemovalPurpose.SettledTask || retirement?.CommandIntentId != operationId || !retirement.Active
                || !await store.HasRetirementReservationAsync(retirement.Id, ct)) return false;
            missingReviewed = retirement.MissingReportReviewed;
        }
        var artifacts = scope.ServiceProvider.GetService<CardDoneArtifactPreservation>();
        return artifacts is not null && await artifacts.VerifyAsync(task,
            CardDoneArtifactRoots.Expand(await store.ReadArtifactRootPathsAsync(endpoint.Target.CleanupId, ct)), missingReviewed, ct);
    }

    public async Task<AgentTask?> ReadTaskAsync(Guid taskId, CancellationToken ct)
    {
        // Independent context, like ReadAsync: a tracked, unsaved pointer change is not evidence.
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorktreeRemovalEvidenceStore>();
        return await store.ReadTaskAsync(taskId, ct);
    }

    public async Task<bool> RecordVerificationRemovalStartAsync(WorktreeRemovalRequest request, CancellationToken ct)
    {
        if (await ReadVerificationAsync(request, ct) is null) return false;
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorktreeRemovalEvidenceStore>();
        var work = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await using var tx = await work.BeginAsync(ct, joinExisting: false);
        var task = await store.LockTaskForRemovalAsync(request.Source.TaskId, ct);
        if (task?.VerificationCleanupSealJson is null
            || JsonSerializer.Deserialize<VerificationCleanupSeal>(task.VerificationCleanupSealJson)?.Id != request.VerificationSealId) return false;
        task.VerificationCleanupStartedAt ??= scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        await work.SaveAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private static string? FullRef(string? value) => value is null ? null
        : value.StartsWith("refs/", StringComparison.Ordinal) ? value : "refs/heads/" + value;
    private static bool SamePath(string? left, string right) => left is not null && string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

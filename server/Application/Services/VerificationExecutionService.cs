using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>Reservation and runner-call intent share the task row lock with irreversible cleanup sealing.</summary>
public sealed class VerificationExecutionService(IVerificationExecutionStore store, IUnitOfWork unitOfWork,
    ISetBasedWriter writer, SourceLandingAdmission admission, TimeProvider clock, ILandingGit git)
{
    public async Task<VerificationExecutionBinding> ReserveAsync(AgentTask task, AgentSession session, CancellationToken ct)
    {
        if (!unitOfWork.InTransaction) throw new InvalidOperationException("Reservation requires the task admission transaction.");
        if (task.VerificationCleanupSealJson is not null || task.VerificationCustodyContractVersion != 1
            || task.VerificationCreationJson is null || task.SourceLandingOperationId is not Guid operation
            || task.SourceLandingSha is null || session.SessionBackend != SessionBackend.PtyHost)
            throw new ConflictException("verification_reservation_refused");
        if (await store.HasUnresolvedExecutionAsync(task.Id, ct))
            throw new ConflictException("Previous verification execution has unresolved custody.", "verification_custody_unresolved");
        // CARD-0604 D-19: the binding records the backend AND the store of the runner this task
        // is bound to. Both travel with the reservation so every later boundary can ask equality
        // instead of membership.
        var support = await admission.RequireSupportAsync(task.RunnerId, ct);
        session.StartedAt = new DateTime(session.StartedAt.Ticks - session.StartedAt.Ticks % 10, DateTimeKind.Utc);
        var binding = new VerificationExecutionBinding(Guid.NewGuid(), new(task.Id, operation, task.SourceLandingSha),
            new(session.Id, session.StartedAt), JsonSerializer.Deserialize<VerificationCreationCoordinates>(task.VerificationCreationJson)
                ?? throw new ConflictException("verification_creation_identity_mismatch"),
            Backend: support.Backend, RunnerStoreId: support.RunnerStoreId);
        store.AddExecution(new()
        {
            Id = binding.ExecutionId, TaskId = task.Id, SourceLandingOperationId = operation,
            SessionId = session.Id, AcceptedStartedAt = session.StartedAt,
            BindingJson = JsonSerializer.Serialize(binding), CreatedAt = clock.GetUtcNow().UtcDateTime,
            CustodyReason = VerificationCustodyState.Starting.ToString(),
        });
        task.VerificationExecutionRevision++;
        return binding;
    }

    public async Task<AgentLaunchSpec> PrepareLaunchAsync(AgentSession session, AgentLaunchSpec spec, CancellationToken ct)
    {
        // Search retained history, not only today's task-to-session pointer. Legacy launch requests
        // cannot bypass custody by dropping the optional wire binding or reusing a SessionId.
        var attempts = await store.ReadAttemptsAsync(session.Id, ct);
        var sourcedTask = await store.FindSourcedTaskAsync(session.Id, ct);
        var snapshots = await store.ReadSnapshotPathsAsync(ct);
        // CARD-0645: the containment scan protects DESKTOP snapshot worktrees from a process whose
        // cwd sits inside one. A runner session's spec.Cwd is a runner-side POSIX path; the process
        // runs on the runner's filesystem and cannot reach a desktop snapshot, and canonicalizing
        // that path here resolves it against the desktop (C:\work\...) and fails. The custody
        // checks below still apply to runner sessions.
        if (snapshots.Count != 0 && session.RunnerId is null)
        {
            var cwd = await git.CanonicalDirectoryAsync(spec.Cwd, ct);
            foreach (var snapshot in snapshots)
                if (Directory.Exists(snapshot.WorktreePath)
                    && DelegationWorkspaceResolver.IsWithinRoot(cwd, await git.CanonicalDirectoryAsync(snapshot.WorktreePath!, ct)))
                {
                    if (sourcedTask != snapshot.Id) throw new ConflictException("verification_snapshot_owned_by_another_task");
                }
        }
        if (attempts.Count == 0 && sourcedTask is null && spec.VerificationBinding is null) return spec;
        var execution = attempts.SingleOrDefault(e => e.AcceptedStartedAt == session.StartedAt);
        if (execution is null) throw new ConflictException("verification_binding_required");
        await using var tx = await unitOfWork.BeginAsync(ct, joinExisting: false);
        var task = await store.ReadLockedTaskAsync(execution.TaskId, ct);
        var current = await store.ReadSessionAsync(session.Id, ct);
        var binding = JsonSerializer.Deserialize<VerificationExecutionBinding>(execution.BindingJson)
            ?? throw new ConflictException("verification_binding_required");
        if (binding.ExecutionId != execution.Id || binding.Source.TaskId != task.Id
            || binding.Generation != new VerificationSessionGeneration(session.Id, execution.AcceptedStartedAt)
            || binding.CustodyContractVersion != 1 || !VerificationCustodyBackends.IsSupported(binding.Backend)
            || binding.RunnerStoreId == Guid.Empty
            || task.VerificationCleanupSealJson is not null || task.Status is not (AgentTaskStatus.Dispatched or AgentTaskStatus.Working)
            || task.AgentSessionId != session.Id || current.StartedAt != binding.Generation.AcceptedStartedAt
            || current.Status is not (SessionStatus.Starting or SessionStatus.Running)
            || task.SourceLandingOperationId != binding.Source.SourceOperationId || task.SourceLandingSha != binding.Source.LandedSha
            || task.VerificationCreationJson != JsonSerializer.Serialize(binding.Creation)
            || spec.VerificationBinding is not null && spec.VerificationBinding != binding
            || spec.Backend != SessionBackend.PtyHost || spec.Cwd != binding.Creation.WorktreePath)
            throw new ConflictException("verification_custody_identity_mismatch_or_sealed");
        var intentAt = clock.GetUtcNow().UtcDateTime;
        var starting = VerificationCustodyState.Starting.ToString();
        await writer.UpdateAsync<VerificationExecution>(e => e.Id == execution.Id && e.RunnerCallIntentAt == null,
            [ColumnValue<VerificationExecution>.Of(e => e.RunnerCallIntentAt, intentAt),
             ColumnValue<VerificationExecution>.Of(e => e.CustodyReason, starting)], ct);
        await tx.CommitAsync(ct);
        return spec with { VerificationBinding = binding };
    }
}

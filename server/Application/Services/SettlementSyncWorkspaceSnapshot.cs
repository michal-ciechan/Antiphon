using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Domain;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>The accepted ref workspace episode, persisted with the debt, never reconstructed from disk.</summary>
internal sealed record SettlementSyncWorkspaceSnapshot(
    int Version, Guid TaskId, int Attempt, Guid TaskRevision,
    DesktopWorkspaceKind Kind, Guid BindingId, long BindingRevision,
    string BaselineJson, string RepositoryPath, string IdentityPath,
    string RunnerId, string RemoteWorktreePath)
{
    public static async Task<string?> CaptureAsync(ICurrentTaskWorkspaceReader workspaces, AgentTask task, CancellationToken ct)
    {
        if (task.DesktopWorkspaceKind != DesktopWorkspaceKind.RefOnly) return null;
        var context = await workspaces.ResolveCurrentAsync(task, ct);
        if (context.PreparationState != TaskRefWorkspacePreparationState.Published
            || context.BindingId is not Guid binding || context.BindingRevision is not long revision
            || string.IsNullOrWhiteSpace(task.ProgressBaselineJson)
            || string.IsNullOrWhiteSpace(task.RunnerId) || string.IsNullOrWhiteSpace(task.RemoteWorktreePath))
            throw new InvalidOperationException("ref_only_debt_snapshot_unavailable");
        return JsonSerializer.Serialize(new SettlementSyncWorkspaceSnapshot(1, task.Id, task.Attempt,
            task.ConcurrencyToken, context.Kind, binding, revision, task.ProgressBaselineJson,
            context.GitWorkingDirectory, context.IdentityPath, task.RunnerId, task.RemoteWorktreePath));
    }

    // Only a live, separate slot may be returned. On restart the debt keeps its
    // original path even though the confirmed release cleared the task's copy.
    internal static bool CanRelease(AgentTask task, AgentTaskSyncDebt debt) =>
        task.RemoteWorkspaceSlotReleasedAt is null && MatchesPersisted(task, debt, forRelease: true, out _);

    internal static bool MatchesSource(AgentTask task, AgentTaskSyncDebt debt) =>
        MatchesPersisted(task, debt, forRelease: false, out _);

    private static bool MatchesPersisted(AgentTask task, AgentTaskSyncDebt debt, bool forRelease,
        out SettlementSyncWorkspaceSnapshot? snapshot)
    {
        snapshot = null;
        var baseline = TaskProgressJson.TryReadBaseline(task.ProgressBaselineJson);
        if (baseline?.Primary is not { Remote: not null } source
            || !RemoteWorkspaceService.IsEligible(task) || debt.TaskId != task.Id || debt.Attempt != task.Attempt
            || debt.WorktreePath != task.WorktreePath || debt.RepositoryPath != task.RepoPath
            || debt.RunnerId != task.RunnerId || debt.BaselineSha != source.LocalSha
            || debt.FullRef != source.FullRef || debt.EndpointFingerprint != source.Remote.EndpointFingerprint
            || !GitObjectId.IsFull(debt.SourceSha))
            return false;

        // A drain redirect can leave the previous slot's stamp alongside a live per-task mirror.
        var cleared = task.RemoteWorktreePath is null;
        if (cleared)
        {
            if (task.RemoteWorkspaceSlotReleasedAt is null) return false;
        }
        else if (string.IsNullOrWhiteSpace(task.RemoteWorktreePath) || task.RemoteWorktreePath != debt.RemoteWorktreePath)
            return false;

        if ((forRelease || cleared) && !IsPublishedMirror(task, debt, source)) return false;

        // A snapshot cannot become Checkout debt by changing the live mode or binding.
        if (debt.WorkspaceSnapshotJson is null)
            return task.DesktopWorkspaceKind == DesktopWorkspaceKind.Checkout && task.TaskRefWorkspaceBindingId is null;
        try { snapshot = JsonSerializer.Deserialize<SettlementSyncWorkspaceSnapshot>(debt.WorkspaceSnapshotJson); }
        catch (JsonException) { return false; }
        return snapshot is { Version: 1, Kind: DesktopWorkspaceKind.RefOnly, BindingRevision: >= 0 }
            && task.DesktopWorkspaceKind == snapshot.Kind && task.Id == snapshot.TaskId
            && task.Attempt == snapshot.Attempt && task.ConcurrencyToken == snapshot.TaskRevision
            && snapshot.BindingId != Guid.Empty && task.TaskRefWorkspaceBindingId == snapshot.BindingId
            && task.ProgressBaselineJson == snapshot.BaselineJson && task.RepoPath == snapshot.RepositoryPath
            && task.WorktreePath == snapshot.IdentityPath && task.RunnerId == snapshot.RunnerId
            && debt.RemoteWorktreePath == snapshot.RemoteWorktreePath
            && baseline.SchemaVersion == 2 && source.DesktopWorkspaceKind == snapshot.Kind
            && source.TaskRefWorkspaceBindingId == snapshot.BindingId;
    }

    private static bool IsPublishedMirror(AgentTask task, AgentTaskSyncDebt debt, ProgressSourceBaseline source)
    {
        if (task.Status is not (AgentTaskStatus.Succeeded or AgentTaskStatus.Failed)
            || task.Id == Guid.Empty || task.Attempt < 1 || task.ConcurrencyToken == Guid.Empty
            || task.ObservedPlatform != RunnerPlatformWire.Linux
            || task.RequiredPlatform is not (RequiredPlatform.Any or RequiredPlatform.Linux)
            || RunnerRequestIntent.IsDesktopAlias(task.RunnerId)
            || task.RemoteWorkspaceSlotGeneration is not > 0
            || !IsSlotPath(debt.RemoteWorktreePath, task.RemoteWorkspaceSlotId)
            || !IsDesktopPath(task.WorktreePath, debt.RemoteWorktreePath)
            || !IsDesktopPath(task.RepoPath, debt.RemoteWorktreePath)
            || string.IsNullOrWhiteSpace(source.CanonicalCommonDirectory)
            || debt.SettlementEventId == Guid.Empty || !GitObjectId.IsFull(debt.BaselineSha)
            || string.IsNullOrWhiteSpace(debt.EndpointFingerprint)
            || RemoteWorkspaceService.OwnedBranch(task) is not { } branch || debt.FullRef != "refs/heads/" + branch
            || source.OwnerTaskId != task.Id || !WorkspaceReservationKey.PathsEqual(task.RepoPath!, source.CanonicalRepository))
            return false;
        return task.DesktopWorkspaceKind == DesktopWorkspaceKind.Checkout
            ? source.DesktopWorkspaceKind == DesktopWorkspaceKind.Checkout && source.TaskRefWorkspaceBindingId is null
                && !string.IsNullOrWhiteSpace(source.RegisteredCheckout)
                && WorkspaceReservationKey.PathsEqual(task.WorktreePath!, source.RegisteredCheckout)
            : source.RegisteredCheckout is null && task.WorktreeBaseSha == source.LocalSha;
    }

    private static bool IsDesktopPath(string? path, string? mirror) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && !path.Any(char.IsControl)
        && WorkspaceReservationKey.NormalizePath(path) != mirror;

    // This is a Linux wire path. Never resolve it on the desktop or consult a later lessee.
    private static bool IsSlotPath(string? path, string? slotId)
    {
        if (!TerminalSlotRelease.IsSlotId(slotId) || path is null || !path.StartsWith('/')
            || path.Contains('\\') || path.Any(char.IsControl)
            || path.Contains("//") || path.Contains("/../") || path.Contains("/./"))
            return false;
        var lastSlash = path.LastIndexOf('/');
        if (!path.AsSpan(0, lastSlash).EndsWith("/worktrees", StringComparison.Ordinal)) return false;
        var leaf = path[(lastSlash + 1)..];
        if (leaf == slotId) return true;
        var prefix = slotId + "-d";
        return leaf.StartsWith(prefix, StringComparison.Ordinal)
            && int.TryParse(leaf.AsSpan(prefix.Length), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var generation)
            && generation > 1 && leaf[prefix.Length] != '0';
    }

    public static async Task<bool> MatchesAsync(TaskWorkspaceContextResolver workspaces, AgentTask task, AgentTaskSyncDebt debt,
        CancellationToken ct)
    {
        if (!MatchesPersisted(task, debt, forRelease: false, out var snapshot)) return false;
        if (snapshot is null) return true;
        try
        {
            var current = await workspaces.ResolveCurrentAsync(task, ct);
            return current.PreparationState == TaskRefWorkspacePreparationState.Published
                && current.BindingRevision == snapshot.BindingRevision;
        }
        catch (ConflictException) { return false; }
    }

    public static async Task<bool> MatchesParkAsync(TaskWorkspaceContextResolver workspaces, AgentTask task, AgentTaskPark park,
        bool resumed, CancellationToken ct)
    {
        if (park.WorkspaceSnapshotJson is null)
            return task.DesktopWorkspaceKind == DesktopWorkspaceKind.Checkout && task.TaskRefWorkspaceBindingId is null;
        SettlementSyncWorkspaceSnapshot? snapshot;
        try { snapshot = JsonSerializer.Deserialize<SettlementSyncWorkspaceSnapshot>(park.WorkspaceSnapshotJson); }
        catch (JsonException) { return false; }
        if (snapshot is null || snapshot.Version != 1 || snapshot.Kind != DesktopWorkspaceKind.RefOnly
            || task.DesktopWorkspaceKind != snapshot.Kind || task.Id != snapshot.TaskId || park.TaskId != snapshot.TaskId
            || park.Attempt != snapshot.Attempt || park.TaskConcurrencyToken != snapshot.TaskRevision
            || task.Attempt != snapshot.Attempt + (resumed ? 1 : 0)
            || !resumed && task.ConcurrencyToken != snapshot.TaskRevision
            || resumed && (task.ReleasedSeatAnswerReleaseId != park.RunnerSeatReleaseId
                || task.ReleasedSeatAnswerTargetAttempt != task.Attempt || task.ReleasedSeatAnswerId is null)
            || task.TaskRefWorkspaceBindingId != snapshot.BindingId
            || task.ProgressBaselineJson != snapshot.BaselineJson || task.RepoPath != snapshot.RepositoryPath
            || task.WorktreePath != snapshot.IdentityPath || park.WorktreePath != snapshot.IdentityPath
            || task.RunnerId != snapshot.RunnerId || park.RunnerId != snapshot.RunnerId
            || task.RemoteWorktreePath != snapshot.RemoteWorktreePath || park.RemoteWorktreePath != snapshot.RemoteWorktreePath)
            return false;
        var baseline = TaskProgressJson.TryReadBaseline(snapshot.BaselineJson);
        if (baseline is not { SchemaVersion: 2 } || baseline.Primary.FullRef != park.FullRef
            || baseline.Primary.LocalSha != park.BaselineSha) return false;
        try
        {
            var context = await workspaces.ResolveCurrentAsync(task, ct);
            return RefOnlyCommittedSource.BaselineMatches(task, context, baseline)
                && context.BindingRevision == snapshot.BindingRevision;
        }
        catch (ConflictException) { return false; }
    }
}

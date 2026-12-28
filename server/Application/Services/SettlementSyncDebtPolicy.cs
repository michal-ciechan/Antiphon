using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-1082 D-1/D-2. Pure rule for desktop sync debt. Settlement classifies once in
/// PrepareRemoteAsync, before progress, the block decision, and the debt row.
/// With <see cref="DelegationSettings.RunnerSyncDebtOnSettlement"/> off, every
/// method that classifies returns the sync result unchanged.
/// </summary>
public static class SettlementSyncDebtPolicy
{
    /// <summary>Keep the report in the transcript for the next sweep while the sync gate is busy.</summary>
    internal static bool IsWaiting(RemoteSettlementSyncResult? result) =>
        result?.Reason == RemoteSettlementSyncReasons.LeaseWaiting
        || IsWaitingForAdmission(result);

    internal static bool IsWaitingForAdmission(RemoteSettlementSyncResult? result) =>
        result is { State: RemoteSettlementSyncState.Unavailable, Reason: WorkspaceAdmissionBusyException.ProblemCode };

    /// <summary>
    /// Returns <paramref name="result"/> with state <see cref="RemoteSettlementSyncState.Pending"/>
    /// when the only failure is a spent desktop lease, or workspace admission still busy when the
    /// sync budget ran out (CARD-2397), and the server observed a full tip on the task's own owned ref. Otherwise the same instance. Role does not decide eligibility.
    /// An ordinary Code report with no progress evidence, and an indeterminate Code read, still block
    /// through <see cref="BlockReason"/>.
    /// </summary>
    public static RemoteSettlementSyncResult Classify(
        AgentTask task, RemoteSettlementSyncResult result, DelegationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(settings);
        if (!Eligible(task, result, settings))
            return result;
        return result with { State = RemoteSettlementSyncState.Pending };
    }

    /// <summary>
    /// Pending blocks only a Code task without direct landing permission:
    /// no progress evidence blocks as <see cref="RemoteSettlementSyncReasons.ProgressUnverified"/>,
    /// and an indeterminate read blocks with that evidence's reason, or ProgressUnverified when
    /// the reason is absent or is the lease reason. CARD-1802 D-2: an unfetched owned tip
    /// (<see cref="RemoteSettlementSyncReasons.SourceUnfetched"/>) does not block, because the
    /// debt sweep fetches it; so no Pending block reason is ever the lease reason. Every other
    /// Pending result may keep its own verdict. The non-Pending arms are unchanged.
    /// </summary>
    public static string? BlockReason(
        AgentTask task, RemoteSettlementSyncResult? prepared, CompletionProgressEvidence? evidence)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (prepared is null || prepared.State == RemoteSettlementSyncState.NotApplicable)
            return null;
        // The advisory master check says nothing about whether the runner workspace synced.
        var requiresProgress = task.Role == AgentTaskRole.Code && task.MayPushMaster != true;
        if (prepared.State == RemoteSettlementSyncState.Pending)
        {
            if (!requiresProgress)
                return null;
            if (evidence is null)
                return RemoteSettlementSyncReasons.ProgressUnverified;
            if (evidence.Assessment == CompletionProgressAssessment.Indeterminate)
                return evidence.Reason switch
                {
                    RemoteSettlementSyncReasons.SourceUnfetched => null,
                    null or RemoteSettlementSyncReasons.LeaseBusy => RemoteSettlementSyncReasons.ProgressUnverified,
                    var reason => reason,
                };
            return null;
        }

        if (!prepared.Confirmed)
            return prepared.Reason ?? RemoteSettlementSyncReasons.InspectionUnavailable;
        if (requiresProgress
            && evidence is { Assessment: CompletionProgressAssessment.Indeterminate } uncertain)
            return uncertain.Reason ?? RemoteSettlementSyncReasons.InspectionUnavailable;
        return null;
    }

    /// <summary>
    /// Caller warning for a Pending settlement. Names the observed tip and says the desktop
    /// checkout will be fast-forwarded later. The text does not ask for a reply. CARD-1802 D-5:
    /// when the server never read ancestry (the objects are not local) it says the sweep fetches them.
    /// </summary>
    public static string PendingWarning(AgentTask task, RemoteSettlementSyncResult result)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(result);
        RequirePending(result);
        var sha = result.RemoteSha;
        return "Runner sync pending: " + (result.Reason ?? RemoteSettlementSyncReasons.LeaseBusy)
            + ". Origin " + result.FullRef + " is at " + sha
            + "; the desktop checkout " + task.WorktreePath
            + " will be fast-forwarded by the settlement sync sweep (synced later). "
            + "No reply is needed; Review and land use the pushed branch at " + sha + "."
            + (result.SourceDescends is null
                ? " The pushed objects are not yet in the desktop repository; the settlement sync sweep "
                  + "fetches them under the lease before the fast-forward."
                : "");
    }

    /// <summary>Workspace header bit: the branch is left for review against the observed tip.</summary>
    public static string WorkspaceNote(AgentTask task, RemoteSettlementSyncResult result)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(result);
        RequirePending(result);
        return "branch " + task.WorktreeBranch + " left for review; source " + result.RemoteSha
            + " (desktop-sync=pending)";
    }

    private static void RequirePending(RemoteSettlementSyncResult result)
    {
        if (result.State != RemoteSettlementSyncState.Pending)
            throw new ArgumentException(
                "Pending text requires a Pending result; got " + result.State + ".", nameof(result));
    }

    private static bool Eligible(AgentTask task, RemoteSettlementSyncResult result, DelegationSettings settings) =>
        settings.RunnerSyncDebtOnSettlement
        && (result is { State: RemoteSettlementSyncState.Unavailable, Reason: RemoteSettlementSyncReasons.LeaseBusy }
            || result is { State: RemoteSettlementSyncState.Refused, Reason: WorkspaceAdmissionBusyException.ProblemCode })
        && GitObjectId.IsFull(result.RemoteSha)
        && RemoteWorkspaceService.OwnedBranch(task) is not null
        && string.Equals(
            result.FullRef,
            "refs/heads/" + RemoteWorkspaceService.OwnedBranch(task),
            StringComparison.Ordinal);
}

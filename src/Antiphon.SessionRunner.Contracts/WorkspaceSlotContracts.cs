using System.Text.Json.Serialization;

namespace Antiphon.SessionRunner.Contracts;

/// <summary>CARD-0824 S1. Typed refusal details for workspace slot operations.</summary>
public static class WorkspaceSlotCodes
{
    /// <summary>The pool is at a bound; the detail names <see cref="OverflowCap"/> or <see cref="DiskBudget"/>.</summary>
    public const string Unavailable = "workspace_slot_unavailable";
    public const string OverflowCap = "overflow_cap";
    public const string DiskBudget = "disk_budget";
    public const string TaskCapacity = "task_capacity";

    /// <summary>More quarantined directories are open than the runner admits; dispatch holds.</summary>
    public const string PoolDegraded = "workspace_slot_pool_degraded";

    /// <summary>A legacy removal path named a slot directory: nothing to remove, the pool owns it.</summary>
    public const string SlotManaged = "slot_managed";
    public const string GenerationMismatch = "slot_generation_mismatch";
    public const string TaskMismatch = "slot_task_mismatch";
    public const string UnknownSlot = "slot_unknown";
    public const string BranchCheckedOut = "branch_checked_out";
    public const string Disabled = "workspace_slots_disabled";

    /// <summary>A cold reset that does not name exactly one slot.</summary>
    public const string ColdResetNeedsOneSlot = "workspace_slot_cold_reset_one_slot";

    public const string Overflow = "workspace_slot_overflow";
    public const string Quarantined = "workspace_slot_quarantined";
    public const string QuarantineAutoReleased = "workspace_slot_quarantine_auto_released";
    public const string Rehomed = "workspace_slot_rehomed";
    public const string RehomeFailed = "workspace_slot_rehome_failed";
    public const string Retired = "workspace_slot_retired";
    public const string EvidenceTruncated = "evidence_truncated";

    /// <summary>D-3: a drain re-arm holds a slot-bound task until its old runner confirms the slot released.</summary>
    public const string ReleasePending = "workspace_slot_release_pending";

    /// <summary>D-3: the runner could not confirm the slot or generation. Retries are bounded.</summary>
    public const string ReleaseUnknown = "workspace_slot_release_unknown";

    /// <summary>D-3: the bounded <see cref="ReleaseUnknown"/> retries are spent; the reconciler and the drain rebind stop asking and an operator decides.</summary>
    public const string ReleaseStuck = "workspace_slot_release_stuck";

    /// <summary>Review f4c293bc D-1: an operator recorded the release of a <see cref="ReleaseStuck"/> slot by hand.</summary>
    public const string ReleaseRecorded = "workspace_slot_release_recorded";

    /// <summary>Q-1: a Claude <c>--continue</c> resumes the newest conversation in the cwd, another lessee's in a slot.</summary>
    public const string ContinueInSharedWorkspace = "continue_in_shared_workspace";

    /// <summary>True when the last path segment is a slot directory (<c>ws-NN</c> or <c>ws-NN-dK</c>).</summary>
    public static bool IsSlotPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var leaf = path.Replace('\\', '/').TrimEnd('/');
        leaf = leaf[(leaf.LastIndexOf('/') + 1)..];
        return System.Text.RegularExpressions.Regex.IsMatch(leaf, "^ws-[0-9]{2,}(-d[0-9]+)?$");
    }

    /// <summary>Formats the refusal message the server parses: <c>workspace_slot_unavailable:&lt;bound&gt;</c>.</summary>
    public static string UnavailableDetail(string bound) => Unavailable + ":" + bound;

    /// <summary>True for a lease refusal the server must hold on without a fallback mirror.</summary>
    public static bool TryParseUnavailable(string? message, out string bound)
    {
        bound = "";
        if (string.IsNullOrEmpty(message))
            return false;
        var index = message.IndexOf(Unavailable + ":", StringComparison.Ordinal);
        if (index < 0)
            return message.Contains(PoolDegraded, StringComparison.Ordinal) && (bound = PoolDegraded).Length > 0;
        var rest = message[(index + Unavailable.Length + 1)..];
        bound = rest.StartsWith(OverflowCap, StringComparison.Ordinal) ? OverflowCap
            : rest.StartsWith(DiskBudget, StringComparison.Ordinal) ? DiskBudget : "";
        return bound.Length > 0;
    }
}

/// <summary>Release of one leased slot. Only the terminal-task reconciler sets <c>TaskSettled</c>.</summary>
public sealed record PhoneHomeWorkspaceSlotReleaseRequest(
    string SlotId, int Generation, Guid TaskId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool TaskSettled = false);

/// <summary>Evidence of a completed release, independent of the slot's current lease.</summary>
public sealed record WorkspaceSlotSettlement(
    string RunnerId, Guid RunnerStoreId, string SlotId, int Generation, Guid TaskId, string Outcome)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PreparationId { get; init; }
}

public sealed record TerminalSlotRelease(
    string RunnerId, Guid RunnerStoreId, string SlotId, int Generation, Guid TaskId, int Attempt,
    Guid Revision, Guid PreparationId, string Branch, string Path)
{
    public static bool IsSlotId(string? value) => value is { Length: >= 5 } && value.StartsWith("ws-", StringComparison.Ordinal)
        && int.TryParse(value.AsSpan(3), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
            out var number) && number > 0 && number.ToString("D2", System.Globalization.CultureInfo.InvariantCulture) == value[3..];

    // Only bounded custody codes cross into operator output and audit logs.
    public static string RefusalCode(string? reason) => reason switch
    {
        WorkspaceSlotCodes.UnknownSlot or WorkspaceSlotCodes.GenerationMismatch or WorkspaceSlotCodes.TaskMismatch
            or WorkspaceRetentionCodes.WorkspaceInUse or "identity" or "runner_store_mismatch"
            or "workspace_in_use_or_unknown" or "holders" or "holder_scan_incomplete" or "origin_unavailable"
            or "task_ref_missing" or "unpushed_or_history_unknown" or "dirty_or_status_unknown"
            or "nested_dirty" or "nested_unpushed" or "nested_unknown" or "nested_limit" or "release_pending"
            or "workspace_slot_release_task_live" or "workspace_slot_release_changed" or "workspace_slot_release_attempt_mismatch"
            => reason,
        _ => "workspace_slot_release_unconfirmed",
    };

    public bool Matches(WorkspaceSlotSettlement receipt) =>
        receipt.RunnerId == RunnerId && receipt.RunnerStoreId == RunnerStoreId && receipt.SlotId == SlotId
        && receipt.Generation == Generation && receipt.TaskId == TaskId && receipt.PreparationId == PreparationId
        && receipt.Outcome is "released" or "quarantined";
}

public sealed record SlotReleaseAuthorityCheck(TerminalSlotRelease Lease, long Epoch, Guid RequestId);
public sealed record SlotReleaseAuthority(Guid RequestId, bool Permitted, string? Reason = null);

/// <summary><c>Outcome</c> is released, already_free, deferred or quarantined.</summary>
public sealed record PhoneHomeWorkspaceSlotReleaseResponse(string Outcome, string SlotId, int Generation, string? Detail = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? AgeSeconds { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkspaceSlotSettlement? Settlement { get; init; }
}

/// <summary>Runner-clock observation only. A delay does not establish that the writer has exited.</summary>
public sealed record WorkspaceSlotTransition(
    string SlotId, int Generation, string State, DateTimeOffset SinceUtc, long AgeSeconds);

/// <summary>
/// CARD-0824 S1 D-C. Slots holds exactly one slot id, and Targets at most one; a runner refuses anything else.
/// <c>All</c> stays on the wire so that a request from an older server for every slot is recognised and refused.
/// </summary>
public sealed record PhoneHomeWorkspaceSlotColdResetRequest(
    Guid RequestId, IReadOnlyList<string>? Slots, bool All, string Requester, string Reason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<WorkspaceSlotColdResetTarget>? Targets = null);

public sealed record WorkspaceSlotColdResetTarget(string SlotId, int Generation, Guid PreparationId);

public sealed record PhoneHomeWorkspaceSlotColdResetOutcome(string SlotId, string Outcome);

public sealed record PhoneHomeWorkspaceSlotColdResetResponse(
    Guid RequestId, IReadOnlyList<PhoneHomeWorkspaceSlotColdResetOutcome> Slots);

/// <summary>CARD-0824 S1 D-D. Disposition is Pushed, AcceptLoss or Removed.</summary>
public sealed record PhoneHomeWorkspaceSlotQuarantineReleaseRequest(string DirId, string Disposition, string Reason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? DirectoryGeneration = null);

public sealed record PhoneHomeWorkspaceSlotQuarantineReleaseResponse(string DirId, string Outcome, string? Detail = null);

public static class DirectWorkspaceSlotWire
{
    public const string Route = "workspaces/slots";
    public static readonly TimeSpan MutationTimeout = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(90);
}

public sealed record DirectWorkspaceSlotRequest<T>(Guid StoreId, T Request) where T : class;

/// <summary>
/// CARD-2140 S3b-2. The direct runner's slot ledger as the operator reads it (<c>GET workspaces/slots/ledger</c>): every slot
/// and the open quarantined directories. <see cref="WorkspaceSlotLedgerSlot.PreparationId"/> and
/// <see cref="WorkspaceSlotLedgerQuarantine.DirectoryGeneration"/> are the coordinates a direct cold reset and quarantine
/// release must name.
/// </summary>
public sealed record WorkspaceSlotLedgerView(
    Guid StoreId, IReadOnlyList<WorkspaceSlotLedgerSlot> Slots, IReadOnlyList<WorkspaceSlotLedgerQuarantine> Quarantines);

public sealed record WorkspaceSlotLedgerSlot(
    string SlotId, string State, int Generation, Guid? PreparationId, Guid? TaskId, string? Branch, string? Sha, string Path,
    DateTimeOffset? LeasedAt, bool ReleaseRequested, string? Detail);

public sealed record WorkspaceSlotLedgerQuarantine(
    string DirId, string SlotId, int DirectoryGeneration, string Path, Guid? TaskId, string? Branch, string? Head,
    string Reason, long Bytes, DateTimeOffset At);

public sealed record DirectWorkspaceSlotPublish(
    Guid StoreId, string SlotId, int Generation, Guid TaskId, PhoneHomeWorkspacePublishRequest Request);

/// <summary>
/// CARD-0824 S1 §3.4. The pure reset decision table shared by every host. A warm reset keeps exactly
/// the native build output and, except on Windows, the CLI's build cache; a cold reset keeps nothing. Paths are slash-separated, relative to the slot.
/// </summary>
public static class WorkspaceSlotResetPolicy
{
    /// <summary>The <c>git clean -e</c> exclusions of a warm reset (H-3, D-14).</summary>
    public static IReadOnlyList<string> KeepList { get; } = KeepListFor(OperatingSystem.IsWindows());

    /// <summary>
    /// The keep-list by host. Where the host runs <c>scripts/antiphon</c> the CLI's build cache stays too: that launcher
    /// checks a kept build's content before it runs it. The Windows launchers do not, so there each reset removes it.
    /// </summary>
    public static IReadOnlyList<string> KeepListFor(bool windows) => windows
        ? ["**/obj/", "**/bin/", "**/node_modules/", "/client/dist/"]
        : ["**/obj/", "**/bin/", "**/node_modules/", "/client/dist/", "/bin-launcher/"];

    /// <summary>Sequencer state a free slot must never carry, relative to the worktree git dir.</summary>
    public static readonly IReadOnlyList<string> SequencerMarkers =
        ["rebase-merge", "rebase-apply", "MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "sequencer", "BISECT_LOG"];

    /// <summary>The clean argv after <c>git</c>: <c>-ffdx</c> always, the keep-list only when warm.</summary>
    public static IReadOnlyList<string> CleanArguments(bool cold)
    {
        var args = new List<string> { "clean", "-ffdx" };
        if (!cold)
        {
            foreach (var keep in KeepList)
            {
                args.Add("-e");
                args.Add(keep);
            }
        }

        return args;
    }

    /// <summary>True when a path (as git status prints it) lies inside the warm keep-list.</summary>
    public static bool IsKeepListPath(string relativePath)
    {
        var path = relativePath.Replace('\\', '/').TrimStart('/');
        if (path.StartsWith("client/dist/", StringComparison.Ordinal) || path == "client/dist")
            return true;
        if (!OperatingSystem.IsWindows() && (path == "bin-launcher" || path.StartsWith("bin-launcher/", StringComparison.Ordinal)))
            return true;
        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment is "obj" or "bin" or "node_modules")
                return true;
        }

        return false;
    }
}

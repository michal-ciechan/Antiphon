using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>CARD-0824 S1 §3.3. Slot states. Quarantine applies to a directory, never to a slot.</summary>
public static class WorkspaceSlotStates
{
    public const string Free = "Free";
    public const string Leasing = "Leasing";
    public const string Leased = "Leased";
    public const string Releasing = "Releasing";
    public const string ColdResetting = "ColdResetting";
    public const string Rehoming = "Rehoming";
    public const string Retiring = "Retiring";
    public const string Failed = "Failed";
    public const string Retired = "Retired";

    public static bool IsActive(string state) => state is not (Failed or Retired);
}

public sealed class WorkspaceSlotRecord
{
    public string Id { get; set; } = "";
    public int Number { get; set; }
    public string State { get; set; } = WorkspaceSlotStates.Free;
    public int DirectoryGeneration { get; set; } = 1;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkspaceSlotCreation? Creation { get; set; }
    public string Path { get; set; } = "";
    public int LeaseGeneration { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkspaceSlotRecipient? Recipient { get; set; }
    public Guid? TaskId { get; set; }
    public Guid? PreparationId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? LastPreparationId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? BoundAttempt { get; set; }
    public string? Branch { get; set; }
    public string? Sha { get; set; }
    public bool Cold { get; set; }
    public DateTimeOffset? LeasedAt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? TransitionStartedAtUtc { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ReleaseRequestedAtUtc { get; set; }
    public DateTimeOffset? IdleSince { get; set; }
    public string CreatedAs { get; set; } = "base";
    public Guid? CreatedByTask { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public WorkspaceSlotColdResetRecord? ColdResetPending { get; set; }
    public WorkspaceSlotColdResetRecord? LastColdReset { get; set; }
    public string? LastResetKind { get; set; }
    public List<DateTimeOffset> Rehomes { get; set; } = [];
    public int LingerAttempts { get; set; }
    // CARD-2689: settled-release history read failures, budgeted apart from lingering holders.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int HistoryAttempts { get; set; }
    public DateTimeOffset? NextLingerAt { get; set; }
    public bool ReleaseRequested { get; set; }
    public bool SettledRelease { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TerminalReleaseVerified { get; set; }
    public Guid? LastTaskId { get; set; }
    public string? Detail { get; set; }
}

public sealed record WorkspaceSlotRecipient(string RunnerId, Guid StoreId);
public sealed record WorkspaceSlotCreation(int Generation, string Sha, int Attempt = 1);

public sealed class WorkspaceSlotColdResetRecord
{
    public string RequestId { get; set; } = "";
    public string Requester { get; set; } = "";
    public string Reason { get; set; } = "";
    public DateTimeOffset At { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool BoundToLease { get; set; }
}

public sealed class QuarantinedDirectoryRecord
{
    public string DirId { get; set; } = "";
    public string Path { get; set; } = "";
    public string SlotId { get; set; } = "";
    public int DirectoryGeneration { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DirectoryIdentity { get; set; }
    public string Class { get; set; } = "";
    public string Reason { get; set; } = "";
    public string Error { get; set; } = "";
    public string? Branch { get; set; }
    public string? Head { get; set; }
    public Guid? TaskId { get; set; }
    public long Bytes { get; set; }
    public bool Locked { get; set; }
    public string? LockError { get; set; }
    public DateTimeOffset At { get; set; }
    public string? Disposition { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public string? Outcome { get; set; }
    public int? SettledLeaseGeneration { get; set; }
    public DateTimeOffset? LastAutoCheckAt { get; set; }
    public bool AutoRemovalStarted { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? TrimmedOutputBytes { get; set; }

    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal QuarantineTrimIntent? OutputTrim { get; set; }

    [JsonInclude]
    internal QuarantineRegistrationProof? AutoRemovalRegistration { get; set; }

    public bool IsOpen => ClosedAt is null;
}

internal sealed record QuarantineTrimIntent(long Bytes, Dictionary<string, string> Roots);

// Null WorktreeRemoved is a pre-CARD-2744 proof that omitted the field. False is an explicit unfinished receipt.
internal sealed record QuarantineRegistrationProof(
    string Path, RunnerWorkspaceNoFollowDelete.LinuxLeaf Leaf, string GitDirPointer,
    RunnerWorkspaceNoFollowDelete.Entry[] Entries, bool? WorktreeRemoved = null, bool RegistrationRemovalStarted = false);

public sealed class WorkspaceSlotAttention
{
    public string Key { get; set; } = "";
    public string SlotId { get; set; } = "";
    public string? Path { get; set; }
    public string? Detail { get; set; }
    public DateTimeOffset At { get; set; }
}

public sealed class WorkspaceSlotLedgerState
{
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal OriginRefreshFailure? LastOriginFailure { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkspaceSlotLedgerOwner? Owner { get; set; }
    public List<WorkspaceSlotRecord> Slots { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<WorkspaceSlotSettlement>? Settlements { get; set; }

    internal WorkspaceSlotSettlement? Settlement(PhoneHomeWorkspaceSlotReleaseRequest request) =>
        Settlements?.FindLast(s => s.SlotId == request.SlotId && s.Generation == request.Generation && s.TaskId == request.TaskId);

    // Direct preparations already issued, including those whose slot was later freed or re-used.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HashSet<Guid>? IssuedPreparations { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<Guid, int>? HighestAdmittedAttempt { get; set; }
    public List<QuarantinedDirectoryRecord> QuarantinedDirectories { get; set; } = [];
    public List<WorkspaceSlotAttention> Attention { get; set; } = [];
    public List<string> ColdResetRequests { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<Guid, DirectColdResetReceipt>? DirectColdResetReceipts { get; set; }

    public WorkspaceSlotRecord? Slot(string id) => Slots.FirstOrDefault(slot => slot.Id == id);

    internal WorkspaceSlotPoolSummary PoolSummary(int maximum)
    {
        var open = 0;
        // An invalid or unrepresentable estimate stays unknown. Keep counting open rows.
        long? bytes = 0;
        foreach (var entry in QuarantinedDirectories)
        {
            if (!entry.IsOpen) continue;
            open++;
            bytes = entry.Bytes >= 0 && entry.Bytes <= long.MaxValue - bytes ? bytes + entry.Bytes : null;
        }
        return new(open, maximum)
        {
            QuarantinedBytes = bytes,
            OriginFailure = LastOriginFailure is { Degraded: true } failure ? failure.Detail : null,
        };
    }
}

public sealed record DirectColdResetReceipt(
    IReadOnlyList<WorkspaceSlotColdResetTarget> Targets, Dictionary<string, string> Completed);

/// <summary>
/// CARD-0824 S1. The durable slot ledger beside the binding store (<c>&lt;allowed&gt;/workspace-slots/</c>).
/// Every state transition is written before the git work it announces, as the binding store does,
/// so a crash leaves an intent that recovery evaluates. Writes are atomic replace.
/// </summary>
public sealed record WorkspaceSlotLedgerOwner(Guid StoreId, string Mode, string RootIdentity, string RepositoryIdentity);

public sealed class RunnerWorkspaceSlotLedger(string stateRoot) : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private int? _observedLimit;
    private volatile WorkspaceSlotPoolSummary? _lastCommitted;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _reportedDrops = new(StringComparer.Ordinal);

    internal static RunnerWorkspaceSlotLedger ForWorkspace(string allowedCwd) =>
        new(allowedCwd.Replace('\\', '/').TrimEnd('/') + "/workspace-slots");

    internal WorkspaceSlotPoolSummary? LastCommittedSummary => _lastCommitted;

    // Seed once before connecting. An unreadable store stays unknown until a successful write.
    internal void ObservePool(int maximum, ILogger logger)
    {
        _observedLimit = maximum;
        try
        {
            _lastCommitted = (LoadIfPresent() ?? new WorkspaceSlotLedgerState()).PoolSummary(maximum);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Workspace slot pool observation unavailable at startup ({Error})", ex.GetType().Name);
        }
    }

    public string StateRoot { get; } = stateRoot;

    public string LedgerPath => StateRoot + "/ledger.json";
    private Func<WorkspaceSlotLedgerOwner>? _ownerSource;
    private WorkspaceSlotLedgerOwner? _owner;
    private FileStream? _ownership;
    internal bool IsDirect => _owner is not null;

    internal void OpenDirect(string root, string repository, Func<Guid> storeId)
    {
        WorkspaceSlotLedgerOwner CurrentOwner()
        {
            var id = storeId();
            if (id == Guid.Empty)
                throw new InvalidDataException("Workspace slot store identity is unavailable.");
            var git = Path.Combine(repository, ".git");
            RequirePlainEntry(git, directory: true);
            return new(id, "direct", RunnerWorkspaceNoFollowDelete.Identity(root, directStore: true),
                RunnerWorkspaceNoFollowDelete.Identity(git, directStore: true));
        }

        WorkspaceSlotLedgerState ReadCandidate(WorkspaceSlotLedgerOwner expected)
        {
            RequirePlainEntry(StateRoot, directory: true);
            RequirePlainEntry(LedgerPath, directory: false);
            var state = LoadIfPresent() ?? new();
            if (state.Owner is not null)
                RequireHeader(state, expected);
            else if (state.Slots.Count != 0 || state.QuarantinedDirectories.Count != 0)
                throw new InvalidDataException("Workspace slot ledger has prior custody without a store owner.");
            return state;
        }

        var expected = CurrentOwner();
        // Refusing known legacy custody leaves even the lock path untouched.
        ReadCandidate(expected);
        var lockPath = Path.Combine(root, "workspace-slot-owner.lock");
        RequirePlainEntry(lockPath, directory: false);
        var ownership = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (CurrentOwner() != expected)
                throw new InvalidDataException("Workspace slot store changed while opening.");
            var state = ReadCandidate(expected);
            _owner = expected;
            _ownerSource = CurrentOwner;
            if (state.Owner is null)
            {
                state.Owner = expected;
                Write(state);
            }
            _ownership = ownership;
        }
        catch
        {
            ownership.Dispose();
            throw;
        }
    }

    public WorkspaceSlotLedgerState Read()
    {
        RequireOwner();
        var state = IsDirect
            ? LoadIfPresent() ?? throw new InvalidDataException("Workspace slot ledger is missing.")
            : File.Exists(LedgerPath) ? Load() : new();
        RequireHeader(state, _owner);
        return state;
    }

    // Unlike File.Exists, distinguish an absent ledger from an unreadable one when seeding diagnostics.
    internal WorkspaceSlotLedgerState? LoadIfPresent()
    {
        try
        {
            var state = Load();
            return state.Slots is not null && state.QuarantinedDirectories is not null
                ? state : throw new InvalidDataException("Workspace slot ledger custody is unreadable.");
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private WorkspaceSlotLedgerState Load()
    {
        // A spill may be reading the previous snapshot when a sibling replaces it on Windows.
        using var reader = new StreamReader(File.Open(LedgerPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
        var text = reader.ReadToEnd();
        var state = JsonSerializer.Deserialize<WorkspaceSlotLedgerState>(text, Json)
                    ?? throw new InvalidDataException("Workspace slot ledger is unreadable.");
        DropWholePoolColdResets(state);
        return state;
    }

    /// <summary>Told once per request that a pending cold reset of more than one slot was dropped.</summary>
    internal Action<string, IReadOnlyList<string>>? ColdResetDropped { get; set; }

    // One request resets one slot. Older runners marked every slot weekly ("schedule:") and took one request for the
    // whole pool, which left its id on each slot. Drop those marks here, before any reader can act on them; the next
    // write removes them. A slot such a request has already reset still names it as its last reset, and a direct request
    // keeps its targets, so the last pending slot is recognised too. A cold lease ("lease:") belongs to one task.
    private void DropWholePoolColdResets(WorkspaceSlotLedgerState state)
    {
        var slots = (state.Slots ?? []).Where(slot => slot is not null).ToList();
        if (slots.All(slot => slot.ColdResetPending is null))
            return;
        var named = slots.SelectMany(slot => new[] { slot.ColdResetPending?.RequestId, slot.LastColdReset?.RequestId }
            .OfType<string>().Distinct(StringComparer.Ordinal)).ToLookup(id => id, StringComparer.Ordinal);
        var dropped = slots.Where(slot => slot.ColdResetPending?.RequestId is { } id
            && !id.StartsWith("lease:", StringComparison.Ordinal)
            && (id.StartsWith("schedule:", StringComparison.Ordinal) || named[id].Skip(1).Any()
                || Guid.TryParse(id, out var request) && state.DirectColdResetReceipts?.GetValueOrDefault(request)?.Targets.Count > 1))
            .GroupBy(slot => slot.ColdResetPending!.RequestId, StringComparer.Ordinal).ToList();
        foreach (var request in dropped)
        {
            foreach (var slot in request.ToList())
                slot.ColdResetPending = null;
            if (ColdResetDropped is { } report && _reportedDrops.TryAdd(request.Key, true))
                report(request.Key, request.Select(slot => slot.Id).ToList());
        }
    }

    public void Write(WorkspaceSlotLedgerState state)
    {
        RequireOwner();
        RequireHeader(state, _owner);
        Directory.CreateDirectory(StateRoot);
        if (IsDirect)
        {
            WriteDirect(state);
            return;
        }
        var temporary = LedgerPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(state, Json));
        File.Move(temporary, LedgerPath, overwrite: true);
        if (_observedLimit is int maximum)
            _lastCommitted = state.PoolSummary(maximum);
    }

    private void WriteDirect(WorkspaceSlotLedgerState state)
    {
        var temporary = LedgerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
            {
                JsonSerializer.Serialize(stream, state, Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, LedgerPath, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private void RequireOwner()
    {
        if (_ownerSource is null)
            return;
        if (_ownerSource() != _owner)
            throw new InvalidDataException("Workspace slot store owner changed.");
        RequirePlainEntry(StateRoot, directory: true);
        RequirePlainEntry(LedgerPath, directory: false);
    }

    private static void RequireHeader(WorkspaceSlotLedgerState state, WorkspaceSlotLedgerOwner? expected)
    {
        if (expected is not null && state.Owner != expected)
            throw new InvalidDataException("Workspace slot ledger belongs to another store, mode or repository.");
    }

    private static void RequirePlainEntry(string path, bool directory)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0
                || attributes.HasFlag(FileAttributes.Directory) != directory)
                throw new InvalidDataException("Workspace slot store path has unsafe type.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    internal static bool Overlaps(string first, string? second)
    {
        if (string.IsNullOrWhiteSpace(second))
            return false;
        var left = RunnerWorkspaceService.TryResolveFinal(first);
        var right = RunnerWorkspaceService.TryResolveFinal(second);
        return left is null || right is null || Contains(left, right) || Contains(right, left);
    }

    private static bool Contains(string root, string child)
    {
        if (RunnerWorkspaceService.PathsEqual(root, child) || RunnerWorkspaceService.IsInside(child, root))
            return true;
        if (!Directory.Exists(root))
            return false;
        var id = RunnerWorkspaceNoFollowDelete.Identity(root, directStore: true);
        for (DirectoryInfo? current = new(child); current is not null; current = current.Parent)
            if (current.Exists && RunnerWorkspaceNoFollowDelete.Identity(current.FullName, directStore: true) == id)
                return true;
        return false;
    }

    public void Dispose() => _ownership?.Dispose();
}

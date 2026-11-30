using System.Text.Json;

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
    public string Path { get; set; } = "";
    public int LeaseGeneration { get; set; }
    public Guid? TaskId { get; set; }
    public Guid? PreparationId { get; set; }
    public Guid? LastPreparationId { get; set; }
    public int? BoundAttempt { get; set; }
    public string? Branch { get; set; }
    public string? Sha { get; set; }
    public bool Cold { get; set; }
    public DateTimeOffset? LeasedAt { get; set; }
    public DateTimeOffset? IdleSince { get; set; }
    public string CreatedAs { get; set; } = "base";
    public Guid? CreatedByTask { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public WorkspaceSlotColdResetRecord? ColdResetPending { get; set; }
    public WorkspaceSlotColdResetRecord? LastColdReset { get; set; }
    public string? LastResetKind { get; set; }
    public List<DateTimeOffset> Rehomes { get; set; } = [];
    public int LingerAttempts { get; set; }
    public DateTimeOffset? NextLingerAt { get; set; }
    public bool ReleaseRequested { get; set; }
    public bool SettledRelease { get; set; }
    public Guid? LastTaskId { get; set; }
    public string? Detail { get; set; }
}

public sealed class WorkspaceSlotColdResetRecord
{
    public string RequestId { get; set; } = "";
    public string Requester { get; set; } = "";
    public string Reason { get; set; } = "";
    public DateTimeOffset At { get; set; }
    public bool BoundToLease { get; set; }
}

public sealed class QuarantinedDirectoryRecord
{
    public string DirId { get; set; } = "";
    public string Path { get; set; } = "";
    public string SlotId { get; set; } = "";
    public int DirectoryGeneration { get; set; }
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

    public bool IsOpen => ClosedAt is null;
}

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
    public WorkspaceSlotLedgerOwner? Owner { get; set; }
    public List<WorkspaceSlotRecord> Slots { get; set; } = [];
    // Direct preparations already issued, including those whose slot was later freed or re-used.
    public HashSet<Guid> IssuedPreparations { get; set; } = [];
    public Dictionary<Guid, int> HighestAdmittedAttempt { get; set; } = [];
    public List<QuarantinedDirectoryRecord> QuarantinedDirectories { get; set; } = [];
    public List<WorkspaceSlotAttention> Attention { get; set; } = [];
    public DateTimeOffset? LastScheduledBoundary { get; set; }
    public int ScheduledMarks { get; set; }
    public List<string> ColdResetRequests { get; set; } = [];

    public WorkspaceSlotRecord? Slot(string id) => Slots.FirstOrDefault(slot => slot.Id == id);
}

/// <summary>
/// CARD-0824 S1. The durable slot ledger beside the binding store (<c>&lt;allowed&gt;/workspace-slots/</c>).
/// Every state transition is written before the git work it announces, as the binding store does,
/// so a crash leaves an intent that recovery evaluates. Writes are atomic replace.
/// </summary>
public sealed record WorkspaceSlotLedgerOwner(Guid StoreId, string Mode, string RootIdentity, string RepositoryIdentity);

public sealed class RunnerWorkspaceSlotLedger(string stateRoot) : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public string StateRoot { get; } = stateRoot;

    public string LedgerPath => StateRoot + "/ledger.json";
    private Func<WorkspaceSlotLedgerOwner>? _ownerSource;
    private WorkspaceSlotLedgerOwner? _owner;
    private FileStream? _ownership;
    private bool _hasLedger;

    internal void Open(string root, string repository, Func<Guid> storeId, string mode)
    {
        WorkspaceSlotLedgerOwner CurrentOwner()
        {
            var id = storeId();
            if (id == Guid.Empty)
                throw new InvalidDataException("Workspace slot store identity is unavailable.");
            var git = Path.Combine(repository, ".git");
            RequirePlainEntry(git, directory: true);
            return new(id, mode, RunnerWorkspaceNoFollowDelete.Identity(root),
                RunnerWorkspaceNoFollowDelete.Identity(git));
        }

        var expected = CurrentOwner();
        var lockPath = Path.Combine(root, "workspace-slot-owner.lock");
        RequirePlainEntry(lockPath, directory: false);
        var ownership = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            RequirePlainEntry(StateRoot, directory: true);
            RequirePlainEntry(LedgerPath, directory: false);
            RequirePlainEntry(LedgerPath + ".tmp", directory: false);
            if (CurrentOwner() != expected)
                throw new InvalidDataException("Workspace slot store changed while opening.");
            if (File.Exists(LedgerPath))
            {
                var state = Read();
                // Pre-S1 phone-home stores have no header. A direct installation always has a separate store anchor.
                if (state.Owner is null && mode == "phone-home"
                    && !Path.Exists(Path.Combine(root, "workspace-store-id"))
                    && !Path.Exists(Path.Combine(root, "direct-owner.lock")))
                {
                    state.Owner = expected;
                    Write(state);
                }
                RequireHeader(state, expected);
                _hasLedger = true;
            }
            _owner = expected;
            _ownerSource = CurrentOwner;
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
        if (!File.Exists(LedgerPath))
        {
            if (_hasLedger)
                throw new InvalidDataException("Workspace slot ledger is missing.");
            return new WorkspaceSlotLedgerState { Owner = _owner };
        }
        var text = File.ReadAllText(LedgerPath);
        var state = JsonSerializer.Deserialize<WorkspaceSlotLedgerState>(text, Json)
               ?? throw new InvalidDataException("Workspace slot ledger is unreadable.");
        RequireHeader(state, _owner);
        return state;
    }

    public void Write(WorkspaceSlotLedgerState state)
    {
        RequireOwner();
        RequireHeader(state, _owner);
        Directory.CreateDirectory(StateRoot);
        var temporary = LedgerPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(state, Json));
        File.Move(temporary, LedgerPath, overwrite: true);
        _hasLedger = _owner is not null;
    }

    private void RequireOwner()
    {
        if (_ownerSource is null)
            return;
        if (_ownerSource() != _owner)
            throw new InvalidDataException("Workspace slot store owner changed.");
        RequirePlainEntry(StateRoot, directory: true);
        RequirePlainEntry(LedgerPath, directory: false);
        RequirePlainEntry(LedgerPath + ".tmp", directory: false);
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
        var id = RunnerWorkspaceNoFollowDelete.Identity(root);
        for (DirectoryInfo? current = new(child); current is not null; current = current.Parent)
            if (current.Exists && RunnerWorkspaceNoFollowDelete.Identity(current.FullName) == id)
                return true;
        return false;
    }

    public void Dispose() => _ownership?.Dispose();
}

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Antiphon.SessionRunner.Contracts;

public static class PhoneHomeProtocol
{
    public const int Version = 1;
    public const string RegisterPath = "/api/session-runners/register";
    public const string ConnectPath = "/api/session-runners/{runnerId}/connect";
    public const string StatusPath = "/api/session-runners/{runnerId}/status";
    public const string SecretHeader = "X-Antiphon-Runner-Secret";
    public const string TicketHeader = "X-Antiphon-Runner-Ticket";
    public const string LocalRunnerId = "local";
    public const int DefaultMaxInFlightRequests = 32;
    public const int DefaultMaxMessageUtf8Bytes = 16 * 1024 * 1024;
    public const int DefaultMaxPendingEvents = 8192;
    public const int DefaultMaxPendingEventBytes = 16 * 1024 * 1024;
    public const int DefaultHeartbeatSeconds = 15;

    /// <summary>
    /// The one time limit of a remote launch. The server waits this long for the answer, and the
    /// runner ends a launch it accepted that is still starting after it (CARD-0683).
    /// </summary>
    public static readonly TimeSpan LaunchTimeout = TimeSpan.FromMinutes(2);
    public const int DefaultLeaseSeconds = 90;
    public const int DefaultHeartbeatDeadlineSeconds = 60;

    /// <summary>CARD-0716 D-1: how long a stopping host waits for the close handshake before Abort.</summary>
    public const int CloseHandshakeSeconds = 3;
}

/// <summary>SessionTranscript arrays are opt-in. Each element still consumes one event credit.</summary>
public static class PhoneHomeEventPayload
{
    public const string TranscriptProtocol = "antiphon.transcripts.v1";
    public const int MaxBatchBytes = 32 * 1024;
    public const int MaxBatchRecords = 64;

    public static int Measure(JsonElement? payload) =>
        payload is { } value ? System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(value).Length : 0;
}

/// <summary>CARD-0716 D-1: close-frame descriptions the runner can tell apart without parsing prose.</summary>
public static class PhoneHomeCloseReasons
{
    public const string ServerStopping = "server_stopping";
    public const string Retiring = "retiring";
}

public enum PhoneHomeOperation
{
    Capabilities = 1,
    Health = 2,
    List = 3,
    Get = 4,
    Launch = 5,
    Buffer = 6,
    Snapshot = 7,
    Transcript = 8,
    Input = 9,
    ConditionalInput = 10,
    ClearBuffer = 11,
    Resize = 12,
    KillGeneration = 13,

    // CARD-0604 D-15. The runner mirrors a task branch the desktop has already pushed to origin,
    // and removes that mirror at retirement. The DESKTOP worktree stays canonical: these two
    // operations only ever create and destroy a working copy of a branch that already exists on
    // origin, so nothing the runner holds is the only copy of anything.
    WorkspaceMirror = 14,
    WorkspaceRemove = 15,

    // CARD-0604 D-19 (Cut B). Custody and the verification snapshot for a Mutation bound to a
    // remote runner. The desktop is not a participant in any of these: the receipt, the
    // restoration record and the snapshot itself all live where the producer wrote them, and
    // reading them from the desktop filesystem would be reading nothing at all (G-38).
    // Every one is a typed operation with a fixed body; no shell string crosses the socket.
    ReadCustody = 16,
    VerificationWorkspaceCreate = 17,
    VerificationWorkspaceValidate = 18,
    VerificationWorkspaceInspect = 19,
    VerificationWorkspaceReadRestoration = 20,
    VerificationWorkspaceRemove = 21,

    // CARD-0628 D-7. Ask the runner whether a provider's CLI is signed in inside its own state.
    // Read-only: the runner reports names and booleans, never a credential value.
    ProviderAuth = 22,

    /// <summary>
    /// CARD-0653: kill the process tree when it is still live, drop the in-memory record, and
    /// delete the manifest so a restart does not adopt the session again.
    /// </summary>
    ReleaseSlot = 23,

    /// <summary>CARD-0653 / CARD-0079: generation-conditional compaction stop over phone-home.</summary>
    StopCompactionContinuation = 24,

    /// <summary>CARD-0653 / CARD-0079: fresh compaction tail read over phone-home.</summary>
    ObserveCompaction = 25,

    /// <summary>
    /// CARD-0710. A specific platform requirement. An old runner has no such operation; the server
    /// treats that as an enforcement refusal and does not retry <see cref="Launch"/>.
    /// </summary>
    LaunchPlatformConstrained = 26,

    /// <summary>CARD-0727: stop this runner after an acknowledged idle or forced retire.</summary>
    Retire = 27,

    /// <summary>CARD-0718. Latest host sample and rollups. An old runner answers unsupported.</summary>
    HostStats = 29,

    /// <summary>CARD-0718. One metric's series over a named window.</summary>
    HostStatsSeries = 30,

    /// <summary>CARD-0654. Change the runner's own persisted launch seat limit.</summary>
    SetCapacity = 31,
    WorkspacePublish = 32,
    CodexCliVersion = 33,
    ObserveTerminalSeat = 34,
    ReleaseTerminalSeat = 35,
    WorkspacePark = 36,
    WorkspaceRepositoryIdentity = 37,

    /// <summary>CARD-1153 D-1: prepare absence evidence for a freshly allocated id (store-bound).</summary>
    PrepareAbsenceEvidence = 38,

    /// <summary>CARD-1153 D-2: certify and close a prepared, never-created id. Old runners answer unsupported.</summary>
    CertifyAbsence = 39,

    /// <summary>CARD-1032. Read-only inspection of one bound ordinary mirror. Not composed into production here.</summary>
    CompletedCardWorkspaceInspect = 40,

    /// <summary>CARD-1032. Guarded removal of one bound ordinary mirror. Distinct from <see cref="WorkspaceRemove"/> and has no Force.</summary>
    CompletedCardWorkspaceRemove = 41,

    /// <summary>CARD-0824 S1. Release one leased workspace slot by (slot, generation, task).</summary>
    WorkspaceSlotRelease = 42,

    /// <summary>CARD-0824 S1. Operator or pre-rc cold reset of named slots or all; leased slots only pend.</summary>
    WorkspaceSlotColdReset = 43,

    /// <summary>CARD-0824 S1. Operator exit of one quarantined slot directory.</summary>
    WorkspaceSlotQuarantineRelease = 44,

    /// <summary>CARD-1677 S1. Read-only listing of the runner worktree root and its retiring root.</summary>
    WorkspaceRetentionInventory = 45,

    /// <summary>
    /// CARD-1677 S1. One finished task mirror, rechecked on the runner and removed without force
    /// (Execute) or only reported (DryRun). The server decides "finished"; the runner decides "safe".
    /// </summary>
    WorkspaceRetain = 46,

    /// <summary>
    /// CARD-1677 S2. One bounded sweep of the runner's temp root, limited to its registered name families (DryRun or
    /// Execute). Not a workspace mutation: it never touches the worktree root and runs outside the mutation lock.
    /// </summary>
    TempSweep = 47,

    /// <summary>
    /// CARD-0824 S2. Delete this runner's local <c>refs/heads/&lt;b&gt;</c> and <c>refs/remotes/origin/&lt;b&gt;</c> for one
    /// delegate branch at (or behind) the landed source SHA, under the mutation lock, before the server deletes the
    /// origin branch. A checked-out, unpublished or unknown ref refuses; an absent ref is success.
    /// </summary>
    WorkspaceBranchRefsDelete = 48,
    DecisionPathInspect = 49,
    HostLoadHistory = 50,
    ReadCodexQuota = 51,
    TaskTranscriptRanges = 52,
    TaskTranscriptRange = 53,

    /// <summary>
    /// GitHub #257: start a repo-declared command for a Command schedule (<see cref="PhoneHomeRunRepoCommandRequest"/>: repo, SHA, name).
    /// The runner reads the definition from its own checkout at that SHA and runs it in a scratch worktree; no command text crosses
    /// the socket (CARD-0604 D-19). It answers at once (started, or refused before anything ran); the run outlives the connection.
    /// Only a runner that opted in (<see cref="RunnerCapabilityFeatures.ScheduledCommandsV1"/>) knows it; an old runner answers unsupported.
    /// </summary>
    RunRepoCommand = 54,

    /// <summary>GitHub #257: how a started repo command is doing: running, or how it ended (<see cref="PhoneHomeRepoCommandStatus"/>).</summary>
    RepoCommandStatus = 55,

    /// <summary>
    /// GitHub #264: replace this runner's database setting overrides with <see cref="PhoneHomeApplySettingsRequest.Values"/> (the whole
    /// set, not a change). The runner keeps them on its state volume, so a restart starts with them; it answers which keys applied, which
    /// it refused and which wait for its restart. Only a runner that advertises <see cref="RunnerCapabilityFeatures.SettingOverridesV1"/>
    /// knows it.
    /// </summary>
    ApplySettings = 56,
    WorkspaceSlotReleaseTerminal = 57,
}

/// <summary>
/// GitHub #264: a runner's whole set of setting overrides (configuration key to value) and the server's digest of it, which the runner
/// echoes and keeps.
/// </summary>
public sealed record PhoneHomeApplySettingsRequest(IReadOnlyDictionary<string, string> Values, string Digest, int Version = 1);

/// <summary>GitHub #264: a key a runner would not set, and why.</summary>
public sealed record PhoneHomeRefusedSetting(string Key, string Refusal);

/// <summary>
/// GitHub #264: what a runner did with a settings push. <see cref="Applied"/> are the keys it now carries; <see cref="Refused"/> it
/// dropped; <see cref="PendingRestart"/> are keys whose value differs from the one it started with and that it reads only at start.
/// </summary>
public sealed record PhoneHomeApplySettingsResult(
    string Digest,
    IReadOnlyList<string> Applied,
    IReadOnlyList<PhoneHomeRefusedSetting> Refused,
    IReadOnlyList<string> PendingRestart);

/// <summary>
/// GitHub #257: start the command <paramref name="Name"/> that <paramref name="Repo"/> declares in <c>.antiphon/commands.yaml</c> at
/// <paramref name="Sha"/>. <paramref name="RunId"/> names the run for <see cref="PhoneHomeOperation.RepoCommandStatus"/>; a repeated id
/// answers the run already started.
/// </summary>
public sealed record PhoneHomeRunRepoCommandRequest(Guid RunId, string Repo, string Sha, string Name, int Version = 1);

/// <summary>GitHub #257: the run to report on.</summary>
public sealed record PhoneHomeRepoCommandStatusRequest(Guid RunId);

/// <summary>
/// GitHub #257: a repo command on a runner. <see cref="State"/> is <c>running</c>, <c>done</c> (the fields below say how it ended; a
/// refusal before anything ran is done with <see cref="Error"/>), or <c>unknown</c> (the runner has no such run: it restarted, or the
/// result expired). The server reads the report from <see cref="LastLine"/> itself.
/// </summary>
public sealed record PhoneHomeRepoCommandStatus(
    Guid RunId,
    string State,
    int? ExitCode = null,
    bool TimedOut = false,
    string? Error = null,
    long DurationMs = 0,
    string? LogTail = null,
    string? LastLine = null,
    string? Display = null)
{
    public const string Running = "running";
    public const string Done = "done";
    public const string Unknown = "unknown";
}

/// <summary>
/// GitHub #256: the same repo-command requests on a direct-mode runner, which the server reaches over loopback HTTP instead of a
/// phone-home socket. <c>POST repo-commands</c> takes a <see cref="PhoneHomeRunRepoCommandRequest"/>; <c>GET repo-commands/{runId}</c>
/// reports the run. Both answer a <see cref="PhoneHomeRepoCommandStatus"/> and need the transport secret header
/// (<c>SessionRunner:WorkspaceSlotSecretPath</c> on both sides, as the direct workspace slots do).
/// </summary>
public static class DirectRepoCommandWire
{
    public const string Route = "repo-commands";
}

/// <summary>Exactly one prepare or verify payload; unknown versions fail closed.</summary>
public sealed record WorkspaceParkCommand(
    Guid SessionId, WorkspaceParkRequest? Prepare = null, WorkspaceParkReceipt? Verify = null, int Version = 1)
{
    public static bool Supported(RunnerCapabilitiesDto? capabilities) =>
        capabilities?.Features?.Contains(RunnerCapabilityFeatures.WorkspaceParkV1) == true
        && capabilities.Features.Contains(RunnerCapabilityFeatures.TerminalSeatReleaseV1);
}

public sealed record PhoneHomeTerminalSeatObservationRequest(Guid SessionId, TerminalSeatObservationRequest Observation);
public sealed record PhoneHomeTerminalSeatReleaseRequest(Guid SessionId, TerminalSeatReleaseRequest Release);

public sealed record PhoneHomeSetCapacityRequest(int Capacity, string Reason);
public sealed record PhoneHomeSetCapacityResponse(int Capacity, bool Persisted, string? Path);

public sealed record WorkspaceSlotPoolSummary(int OpenQuarantines, int MaxQuarantinedDirectories)
{
    // Validate wire inputs as a pair. The two-argument constructor and the fresh
    // in-process admission comparison stay independent of heartbeat validation.
    [JsonConstructor]
    internal WorkspaceSlotPoolSummary(int openQuarantines, int maxQuarantinedDirectories,
        long? quarantinedBytes, long? freeBytes, long? floorBytes)
        : this(openQuarantines, maxQuarantinedDirectories)
    {
        QuarantinedBytes = quarantinedBytes is >= 0 ? quarantinedBytes : null;
        if (openQuarantines > 0 && openQuarantines <= maxQuarantinedDirectories
            && freeBytes is >= 0 && floorBytes is > 0)
            (FreeBytes, FloorBytes) = (freeBytes, floorBytes);
    }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? QuarantinedBytes { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? FreeBytes { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? FloorBytes { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginFailure { get; init; }

    // A failed release refresh says nothing about the next task's single-branch fetch.
    [JsonIgnore]
    public string? AdmissionReason => OpenQuarantines > MaxQuarantinedDirectories ? "quarantine_count"
        : OpenQuarantines > 0 && FreeBytes < FloorBytes ? "disk_floor" : null;

    [JsonIgnore]
    public bool BlocksNewLeases => AdmissionReason is not null;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason => AdmissionReason ?? (OriginFailure is { Length: > 0 } ? "origin_refresh" : null);

    public bool Degraded => Reason is not null;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ShortfallBytes => Reason == "disk_floor" && FreeBytes >= 0 ? FloorBytes - FreeBytes : null;
}

public sealed record PhoneHomeCapacityHeartbeat(int Capacity, RunnerCodexCliVersionDto? CodexCli = null,
    PhoneHomeProducerPressure? EventPressure = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    RunnerRepositoryMaintenanceStatus? RepositoryMaintenance = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    RunnerHostStatsDto? HostStats = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<WorkspaceSlotTransition>? WorkspaceSlotTransitions { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RunnerHerdrObservationDto? Herdr { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkspaceSlotPoolSummary? WorkspaceSlotPool { get; init; }
}

public sealed record PhoneHomeProducerPressure(bool WaitingForCredit, int PendingEvents, int PendingBytes);

public sealed record PhoneHomeEventWindowOptions(int Version, int MaxPendingEvents, int MaxPayloadUtf8Bytes)
{
    public const string Capability = "phoneHomeEventWindowV1";
    public void Validate()
    {
        if (Version != 1 || MaxPendingEvents <= 0 || MaxPayloadUtf8Bytes <= 0)
            throw new PhoneHomeTransportException(PhoneHomeProblemTypes.EventWindowInvalid,
                "Unsupported event-window version or nonpositive bounds.");
    }
}

public sealed record PhoneHomeEventWindowUpdate(long ReleasedEvents, long ReleasedPayloadBytes);

public sealed record RunnerRetireRequest(bool Force, string Reason);

public sealed record RunnerRetireResult(Guid ProcessBootId, int KilledSessions, DateTime StoppingAtUtc);

/// <summary>CARD-0718. Body for <see cref="PhoneHomeOperation.HostStatsSeries"/>.</summary>
public sealed record PhoneHomeHostSeriesRequest(string Metric, string Window);

/// <summary>CARD-0604: read (and optionally seal) a tracked execution's custody on the runner.</summary>
public sealed record PhoneHomeReadCustodyRequest(VerificationExecutionBinding Binding, bool Seal,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DeadHostOnly = false);

/// <summary>
/// CARD-0604 D-19. Create the verification snapshot on the runner at the EXACT published sha.
/// The runner refuses unless <paramref name="Sha"/> is reachable from origin/master at that
/// moment -- a Mutation must run on what was actually published, not on a branch tip that has
/// since moved.
/// </summary>
public sealed record PhoneHomeVerificationCreateRequest(string Identifier, string Sha, string Branch);

/// <summary>
/// Schema-2 creation metadata plus the coordinates, mirrored from the desktop WorktreeManager so
/// the same equality checks apply to both. All paths are POSIX and rooted under the runner's
/// repository (G-32).
/// </summary>
public sealed record PhoneHomeVerificationCreateResponse(
    VerificationCreationCoordinates Coordinates, string InitialSha);

/// <summary>Re-run the creation checks against what is on disk now.</summary>
public sealed record PhoneHomeVerificationValidateRequest(VerificationCreationCoordinates Coordinates, string Sha);

public sealed record PhoneHomeVerificationValidateResponse(bool Valid, string? Reason);

/// <summary>Read the snapshot's creation metadata and git state without changing anything.</summary>
public sealed record PhoneHomeVerificationInspectRequest(string WorktreePath);

public sealed record PhoneHomeVerificationInspectResponse(
    Guid? CreationId, string? InitialSha, string? Branch, string? RepositoryPath,
    string? WorktreePath, string? GitDirectory, string? Head, bool Registered, bool Clean, bool Locked);

/// <summary>Read `restoration.json` from the runner's own evidence root.</summary>
public sealed record PhoneHomeVerificationReadRestorationRequest(
    string CommonGitDirectory, Guid SourceOperationId, Guid TaskId);

public sealed record PhoneHomeVerificationReadRestorationResponse(byte[]? Restoration);

/// <summary>
/// Guarded removal, mirroring GuardedVerificationRemoval's rules: no force, no recursion, an
/// unknown file or a dirty tree refuses, and only the exact listed outputs may be present.
/// </summary>
public sealed record PhoneHomeVerificationRemoveRequest(
    VerificationCreationCoordinates Coordinates, string ExpectedSha, IReadOnlyList<string> Outputs);

public sealed record PhoneHomeVerificationRemoveResponse(
    bool Unregistered, bool DirectoryGone, bool BranchDeleted, string? Residue);

/// <summary>CARD-0628 D-7. Request body for <see cref="PhoneHomeOperation.ProviderAuth"/>.</summary>
public sealed record PhoneHomeProviderAuthRequest(string Provider);

/// <summary>
/// CARD-0628 D-7. The runner's answer for one provider. <paramref name="LoggedIn"/> is null when
/// the probe could not tell (timeout, missing binary, unparseable output); <paramref name="Error"/>
/// is then a one-word class. It never carries an email, an organisation or a token.
/// </summary>
public sealed record RunnerProviderAuthDto(
    string Provider,
    bool? LoggedIn,
    string? AuthMethod,
    string? SubscriptionType,
    DateTimeOffset CheckedAtUtc,
    string? Error);

/// <summary>
/// CARD-0604 D-15. Create a mirror worktree of an already-pushed task branch. The runner fetches
/// <paramref name="Branch"/> and refuses unless its tip is exactly <paramref name="Sha"/>: a
/// mirror at a different commit would run the session against source the desktop never produced.
/// </summary>
/// <summary>
/// CARD-1032. Optional creation identity sent with a mirror. Absent on a legacy create.
/// <paramref name="RequestedStateRoot"/> is never the runner's binding ledger location.
/// </summary>
public sealed record PhoneHomeWorkspaceMirrorBinding(
    Guid TaskId,
    int Attempt,
    Guid PreparationId,
    string RunnerId,
    string? RunnerStoreId = null,
    string? SourceFullRef = null,
    string? RequestedStateRoot = null);

/// <summary>
/// CARD-0824 S1: <paramref name="Slot"/> asks a <see cref="RunnerCapabilityFeatures.WorkspaceSlotV1"/>
/// runner for a reusable workspace slot instead of a task-&lt;id&gt; mirror; <paramref name="Cold"/> asks
/// that lease to wipe native build output too. Both are omitted from the wire when null, so a
/// flag-off request is byte-identical to the legacy shape.
/// </summary>
public sealed record PhoneHomeWorkspaceMirrorRequest(
    string Branch,
    string Sha,
    string Name,
    string? Repository = null,
    PhoneHomeWorkspaceMirrorBinding? Binding = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Slot = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Cold = null);

public sealed record PhoneHomeWorkspaceMirrorResponse(
    string Path,
    CompletedCardWorkspaceBinding? Binding = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SlotId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Generation = null);

/// <summary>
/// CARD-1032. Fail-closed wire check for mirror create. A missing or null binding is the legacy
/// path-only create. Duplicate names, unknown names, Force, and a non-object binding are refused.
/// Field emptiness is a semantic refusal, not a wire refusal.
/// </summary>
public static class PhoneHomeWorkspaceMirrorContract
{
    private static readonly HashSet<string> RequestRoot = new(StringComparer.Ordinal)
    {
        "branch", "sha", "name", "repository", "binding", "slot", "cold",
    };

    private static readonly HashSet<string> RequestBinding = new(StringComparer.Ordinal)
    {
        "taskId", "attempt", "preparationId", "runnerId", "runnerStoreId", "sourceFullRef", "requestedStateRoot",
    };

    private static readonly HashSet<string> ResponseRoot = new(StringComparer.Ordinal)
    {
        "path", "binding", "slotId", "generation",
    };

    private static readonly HashSet<string> ResponseBinding = new(StringComparer.Ordinal)
    {
        "taskId", "attempt", "bindingId", "preparationId", "runnerId", "runnerStoreId",
        "repositoryIdentity", "commonDirectory", "gitDirectory", "worktreePath", "sourceFullRef",
        "creationBaselineSha",
    };

    public static CompletedCardWorkspaceValidation ValidateRequest(string? json) =>
        Validate(json, RequestRoot, response: false);

    public static CompletedCardWorkspaceValidation ValidateResponse(string? json) =>
        Validate(json, ResponseRoot, response: true);

    private static CompletedCardWorkspaceValidation Validate(string? json, HashSet<string> rootNames, bool response)
    {
        if (!TryDocument(json, out var document, out var failure) || document is null)
            return CompletedCardWorkspaceValidation.Reject(failure ?? "malformed");
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return CompletedCardWorkspaceValidation.Reject("malformed");
            if (ContainsForce(root))
                return CompletedCardWorkspaceValidation.Reject("unknown.force");
            if (Unknown(root, rootNames) is { } rootName)
                return CompletedCardWorkspaceValidation.Reject("unknown." + rootName);
            if (root.TryGetProperty("binding", out var binding))
            {
                if (binding.ValueKind == JsonValueKind.Null)
                {
                    // Legacy create: no binding object.
                }
                else if (binding.ValueKind != JsonValueKind.Object)
                {
                    return CompletedCardWorkspaceValidation.Reject("malformed");
                }
                else if (Unknown(binding, response ? ResponseBinding : RequestBinding) is { } bindingName)
                {
                    return CompletedCardWorkspaceValidation.Reject("unknown." + bindingName);
                }
            }

            if (response)
            {
                if (!root.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.String)
                    return CompletedCardWorkspaceValidation.Reject("required.Path");
            }
            else
            {
                if (RequireString(root, "branch", "Branch") is { } branch)
                    return CompletedCardWorkspaceValidation.Reject(branch);
                if (RequireString(root, "sha", "Sha") is { } sha)
                    return CompletedCardWorkspaceValidation.Reject(sha);
                if (RequireString(root, "name", "Name") is { } name)
                    return CompletedCardWorkspaceValidation.Reject(name);
                if (root.TryGetProperty("repository", out var repository)
                    && repository.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                    return CompletedCardWorkspaceValidation.Reject("malformed");
            }

            return CompletedCardWorkspaceValidation.Ok;
        }
    }

    private static bool TryDocument(string? json, out JsonDocument? document, out string? failure)
    {
        document = null;
        failure = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            failure = "malformed";
            return false;
        }

        var utf8 = Encoding.UTF8.GetBytes(json);
        try
        {
            if (HasDuplicateProperty(utf8))
            {
                failure = "duplicate";
                return false;
            }

            document = JsonDocument.Parse(utf8, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
            });
            return true;
        }
        catch (JsonException)
        {
            failure = "malformed";
            return false;
        }
    }

    private static bool HasDuplicateProperty(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Disallow,
            AllowTrailingCommas = false,
        });
        var names = new Stack<HashSet<string>>();
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    names.Push(new HashSet<string>(StringComparer.Ordinal));
                    break;
                case JsonTokenType.EndObject:
                    if (names.Count == 0)
                        return false;
                    names.Pop();
                    break;
                case JsonTokenType.PropertyName:
                    if (names.Count == 0 || !names.Peek().Add(reader.GetString() ?? ""))
                        return true;
                    break;
            }
        }

        return false;
    }

    private static bool ContainsForce(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Name.Equals("force", StringComparison.OrdinalIgnoreCase))
                        return true;
                    if (ContainsForce(property.Value))
                        return true;
                }

                return false;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (ContainsForce(item))
                        return true;
                }

                return false;
            default:
                return false;
        }
    }

    private static string? Unknown(JsonElement obj, HashSet<string> allowed)
    {
        foreach (var property in obj.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
                return property.Name;
        }

        return null;
    }

    private static string? RequireString(JsonElement obj, string name, string logical)
    {
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            return "required." + logical;
        return null;
    }
}

/// <summary>Remove a mirror created by <see cref="PhoneHomeOperation.WorkspaceMirror"/>.</summary>
public sealed record PhoneHomeWorkspaceRemoveRequest(string Path, bool Force = false, string? PublishedSha = null);

public sealed record PhoneHomeWorkspacePublishRequest(
    string Path, string Branch, string BaselineSha, string? RemoteSha, bool Publish);

public sealed record PhoneHomeWorkspacePublishResponse(
    string? Tip, string Relation, bool? DescendsFromBaseline, bool Dirty, bool Pushed, string? Refusal,
    string[]? UnpublishedCommits = null);

public sealed record PhoneHomeWorkspaceRemoveResponse(bool Removed, string? Residue);

/// <summary>
/// CARD-0604 G-21. A spilled body that travels inside the Input operation for a remote session.
/// The desktop never writes the file: its Cwd is a Windows path the session cannot see, and a
/// desktop write would leave a file no one reads plus a prompt pointing at nothing.
/// </summary>
public sealed record PhoneHomeInputSpill(string RelativePath, string Body, Guid? MessageId = null);

public enum PhoneHomeFrameKind
{
    Request = 1,
    Result = 2,
    Error = 3,
    Event = 4,
    Heartbeat = 5,
    EventWindow = 6,
    HeartbeatAck = 7,
}

public static class PhoneHomeProblemTypes
{
    public const string Unauthenticated = "phone_home_unauthenticated";
    public const string InvalidTicket = "phone_home_invalid_ticket";
    public const string ProtocolVersion = "phone_home_protocol_version";
    public const string RunnerMismatch = "phone_home_runner_mismatch";
    public const string StoreMismatch = "phone_home_store_mismatch";
    public const string BootConflict = "phone_home_boot_conflict";
    public const string UnsupportedOperation = "phone_home_unsupported_operation";
    public const string UnsupportedTarget = "phone_home_unsupported_target";
    public const string SpillWriteFailedBeforeInput = "spill_write_failed_before_input";
    public const string UnpublishedWork = "phone_home_unpublished_work";
    public const string RepositoryNotAdmitted = "phone_home_repository_not_admitted";
    public const string RepositoryMismatch = "phone_home_repository_mismatch";
    public const string RepositoryPushUnauthorized = "phone_home_repository_push_unauthorized";
    public const string Capacity = "phone_home_capacity";
    public const string Unavailable = "phone_home_unavailable";
    public const string MessageTooLarge = "phone_home_message_too_large";
    public const string RequestLimit = "phone_home_request_limit";
    public const string EventOverflow = "phone_home_event_overflow";
    public const string EventWindowInvalid = "phone_home_event_window_invalid";
    public const string EventWindowTooSmall = "phone_home_event_window_too_small";
    public const string StaleEpoch = "phone_home_stale_epoch";
    public const string RequestTimeout = "phone_home_request_timeout";

    /// <summary>
    /// CARD-0679 D-5: the connection closed before the request was written, so the runner never
    /// saw it. A transport loss, never a caller cancellation, and safe to treat as unreachable.
    /// </summary>
    public const string ConnectionClosedBeforeSend = "phone_home_connection_closed_before_send";

    /// <summary>
    /// CARD-0679 D-5: the connection closed after the request was written and before its reply
    /// arrived. The runner may have acted on it (review 914a96fd D1: an Input it may already have
    /// typed), so this is never "unreachable"; the next connection is the place to find out.
    /// </summary>
    public const string ConnectionClosedInFlight = "phone_home_connection_closed_in_flight";

    /// <summary>CARD-0727 D-7. The runner is connected and still serves its sessions, and takes no new work.</summary>
    public const string RunnerDraining = "phone_home_runner_draining";

    /// <summary>CARD-0727 D-11. A retired id stays unregistrable until its drain is cleared.</summary>
    public const string RunnerRetired = "phone_home_runner_retired";

    /// <summary>CARD-0727 D-9. The drain's redirect is unknown, disabled, the desktop, itself, or draining.</summary>
    public const string RedirectInvalid = "phone_home_redirect_invalid";

    /// <summary>CARD-0727 D-12. A non-forced retire while the runner still owns sessions. R3 sends it.</summary>
    public const string RunnerBusy = "phone_home_runner_busy";

    /// <summary>CARD-0727 D-14. Forced retire of a runner that is not draining. R3 sends it.</summary>
    public const string RunnerNotDraining = "phone_home_runner_not_draining";

    /// <summary>
    /// CARD-0679 D-9: a Launch for a session id the runner already holds live under a different
    /// generation. The same generation is not refused: it is answered with the existing session.
    /// </summary>
    public const string SessionAlreadyRunning = "phone_home_session_already_running";

    /// <summary>
    /// CARD-0679 R5 repair: a Launch whose session id and generation already ran on this runner and
    /// exited. The same generation never starts twice; the error frame's payload is the exited
    /// <see cref="RunnerSessionDto"/> (exit code and reason), so the desktop ends that launch as one
    /// that happened. A different generation for an exited session still relaunches.
    /// </summary>
    public const string SessionAlreadyExited = "phone_home_session_already_exited";

    /// <summary>
    /// CARD-0679 R5 repair 2 (review 18f52a40): a Launch whose generation is equal to or older than
    /// the one this runner already accepted for that session id, when the runner no longer lists the
    /// session (its slot was released, or the runner restarted). The runner's persisted watermark is
    /// the fence; the launch is refused and nothing starts.
    /// </summary>
    public const string SessionGenerationAlreadyAccepted = "phone_home_session_generation_already_accepted";

    /// <summary>CARD-0628 D-7: the provider CLI is not signed in on the runner.</summary>
    public const string ProviderSignInRequired = "provider_sign_in_required";

    /// <summary>
    /// CARD-0631 D-2: a runner fault no typed admission covers. The reply still carries the
    /// request's epoch, id and operation, so the server's waiter completes instead of timing out.
    /// </summary>
    public const string RunnerInternalError = "runner_internal_error";
}

public sealed record PhoneHomeLimits(
    int MaxInFlightRequests = PhoneHomeProtocol.DefaultMaxInFlightRequests,
    int MaxMessageUtf8Bytes = PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes,
    int MaxPendingEvents = PhoneHomeProtocol.DefaultMaxPendingEvents,
    int MaxPendingEventBytes = PhoneHomeProtocol.DefaultMaxPendingEventBytes)
{
    public void Validate(string prefix)
    {
        if (MaxInFlightRequests <= 0)
            throw new InvalidOperationException($"{prefix}:MaxInFlightRequests must be positive.");
        if (MaxMessageUtf8Bytes <= 0)
            throw new InvalidOperationException($"{prefix}:MaxMessageUtf8Bytes must be positive.");
        if (MaxPendingEvents <= 0)
            throw new InvalidOperationException($"{prefix}:MaxPendingEvents must be positive.");
        if (MaxPendingEventBytes <= 0)
            throw new InvalidOperationException($"{prefix}:MaxPendingEventBytes must be positive.");
    }
}

public sealed record PhoneHomeRegistrationRequest(
    int ProtocolVersion,
    string RunnerId,
    Guid ProcessBootId,
    Guid RunnerStoreId,
    string Platform,
    int Capacity,
    RunnerCapabilitiesDto? Capabilities);

/// <summary>
/// CARD-0604 CP-6a. <paramref name="Epoch"/> is the SERVER's connection epoch for the connection
/// this ticket opens, and it is the only epoch either side may stamp on a frame. Both receive
/// loops drop a frame whose epoch does not match their own, so when the runner numbered its own
/// connections the two counters agreed only by coincidence - a server restart or a runner restart
/// desynchronised them and every heartbeat, request and reply was then dropped in silence: the
/// socket stayed open, `available` decayed on the lease and `dispatchEligible` never turned true.
/// Measured live against server2 on 2026-09-23 (runner epoch 1 vs server epoch 9).
/// </summary>
public sealed record PhoneHomeRegistrationResponse(
    string Ticket,
    DateTimeOffset ExpiresAtUtc,
    Guid RunnerStoreId,
    Guid ProcessBootId,
    long Epoch,
    PhoneHomeEventWindowOptions? EventWindow = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? HeartbeatDeadlineSeconds = null)
{
    // The server receives with the limits captured by this ticket. Older servers omit this.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxMessageUtf8Bytes { get; init; }
}

public sealed record PhoneHomeFrame(
    PhoneHomeFrameKind Kind,
    long Epoch,
    Guid RequestId,
    PhoneHomeOperation? Operation = null,
    JsonElement? Payload = null,
    string? ErrorCode = null,
    string? ErrorDetail = null,
    int? StatusCode = null,
    string? EventName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Match = null);

/// <summary>CARD-1763. Phone-home has no 304, so an unchanged pty read is this payload.</summary>
public static class PtyConditionalSignals
{
    public static bool IsNotModified(JsonElement? payload) =>
        payload is { ValueKind: JsonValueKind.Object } element
        && element.TryGetProperty("notModified", out var flag)
        && flag.ValueKind == JsonValueKind.True;
}

public sealed record PhoneHomeSessionCommand(
    Guid SessionId,
    JsonElement? Body = null);

public sealed record PhoneHomeEventEnvelope(
    string RunnerId,
    Guid RunnerStoreId,
    long Epoch,
    string EventName,
    JsonElement Payload);

/// <summary>
/// CARD-0679 D-1: <see cref="DisconnectReason"/> is the recorded reason the last connection ended
/// (or <c>lease_expired</c>), not a constant; the pending counts are the live connection's,
/// <see cref="Reconnects"/> counts accepted connections since the desktop started.
/// </summary>
public sealed record PhoneHomeRunnerStatusDto(
    string RunnerId,
    Guid? RunnerStoreId,
    Guid? ProcessBootId,
    long? Epoch,
    bool Available,
    bool DispatchEligible,
    DateTimeOffset? LastHeartbeatUtc,
    string? Platform,
    string? BuildVersion,
    string? DisconnectReason,
    int? PendingEvents = null,
    int? PendingEventBytes = null,
    DateTimeOffset? LastDisconnectAtUtc = null,
    long Reconnects = 0,
    long? LastCatchUpMs = null,
    bool AcceptingNewWork = false,
    bool Draining = false,
    DateTimeOffset? DrainedAt = null,
    string? DrainReason = null,
    string? RedirectTo = null,
    bool RetireWhenIdle = false,
    DateTimeOffset? IdleObservedAt = null,
    DateTimeOffset? RetiredAt = null,
    string? RetireReason = null,
    int? Sessions = null,
    int? QueuedTasks = null,
    int? RunnerSessions = null,
    string? CodexCliVersion = null,
    DateTimeOffset? CodexCliVersionCheckedAtUtc = null,
    string? CodexCliVersionError = null,
    bool? CodexCliVersionStale = null,
    string? EventMode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    RunnerRepositoryMaintenanceStatus? RepositoryMaintenance = null)
{
    public RunnerLoadShadowDto? Load { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<WorkspaceSlotTransition>? WorkspaceSlotTransitions { get; init; }
}

/// <summary>Opaque custody for one read. Only the runner has the provider identity and home.</summary>
public sealed record CodexQuotaReadRequest(Guid RequestId, Guid RunnerStoreId, Guid BindingId, long Generation)
{
    public const string Feature = "codexQuotaReadV1";
    public const int MaxEnrollments = 24;
    public const int Concurrency = 4;

    [JsonIgnore]
    public bool IsValid => RequestId != Guid.Empty && RunnerStoreId != Guid.Empty
        && BindingId != Guid.Empty && Generation > 0;
}

public enum CodexQuotaReadStatus
{
    Unavailable,
    Observed,
    BindingSuperseded,
    AccountUnverified,
    InvalidReading,
    TimedOut,
}

public sealed record CodexQuotaWindow(
    int DurationMinutes, [property: JsonRequired] int RemainingPercent, DateTimeOffset? ResetsAt)
{
    public const string Bucket = "codex";

    [JsonIgnore]
    public bool IsValid => DurationMinutes is > 0 and <= 7 * 24 * 60 && RemainingPercent is >= 0 and <= 100;

    public DateTime? ConfirmedReset(DateTimeOffset observedAt) =>
        ResetsAt is { } reset && reset > observedAt && reset - observedAt <= TimeSpan.FromMinutes(DurationMinutes)
            ? reset.UtcDateTime : null;
}

public sealed record CodexQuotaReadResult(
    CodexQuotaReadRequest Request, CodexQuotaReadStatus Status,
    CodexQuotaWindow? Primary = null, CodexQuotaWindow? Secondary = null)
{
    [JsonIgnore]
    public bool HasValidReadings => Status == CodexQuotaReadStatus.Observed
        && (Primary is not null || Secondary is not null)
        && Primary is not { IsValid: false } && Secondary is not { IsValid: false }
        && (Primary is null || Secondary is null || Primary.DurationMinutes < Secondary.DurationMinutes);
}

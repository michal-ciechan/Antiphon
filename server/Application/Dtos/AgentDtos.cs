using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Dtos;

public sealed record AgentRegistryDto(
    string DefaultDefinition,
    IReadOnlyList<AgentDefinitionDto> Definitions);

public sealed record AgentDefinitionDto(
    string Name,
    AgentKind Kind,
    bool IsDefault);

public sealed record AgentSummaryDto(
    Guid Id,
    string Name,
    string Slug,
    string WorkingDirectory,
    /// <summary>Standing job (CLAUDE.md). Not a start prompt — see <see cref="CreateAgentRequest.Details"/>.</summary>
    string Details,
    Guid? DefaultWorkflowTemplateId,
    string? DefaultWorkflowTemplateName,
    AgentAssignmentPolicy AssignmentPolicy,
    AgentStatus Status,
    string? PersistentSessionId,
    Guid? CurrentCardId,
    Guid? BoardId,
    string? BoardName,
    int QueueLength,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    // The agent's persistent session when it is currently live (Starting/Running/Stopping),
    // otherwise null. Lets the UI open the running terminal without a separate lookup.
    AgentSessionSummaryDto? LiveSession = null,
    bool AlwaysOn = false,
    bool RemoteControlEnabled = false,
    // Present only for AlwaysOn agents with supervision history (countdowns, suspend badge).
    AgentSupervisionDto? Supervision = null,
    string? SystemPromptAppend = null,
    // Generic model capability level (mapped per agent kind to a family alias at launch). Default High.
    AgentModelLevel ModelLevel = AgentModelLevel.High,
    // Transcript-derived "mid-turn right now" (SessionMessageQueueService.IsWorkingAsync) for the
    // live session. Distinct from Status=Running, which only means the agent was started.
    bool Working = false,
    Guid? TuiProfileId = null,
    string? ModelId = null,
    AgentTuiConfiguredSelectionDto? ConfiguredSelection = null,
    AgentTuiLiveSessionSelectionDto? LiveSessionSelection = null,
    // How the agent writes (CARD-0060). Normal composes to nothing; the list renders a chip for
    // anything else.
    AgentReplyStyle ReplyStyle = AgentReplyStyle.Normal,
    // Which lane hosts the interactive child (CARD-0160). PtyHost is the default; Herdr is opt-in.
    SessionBackend SessionBackend = SessionBackend.PtyHost,
    // The live session was launched with instruction bundles the repo has since moved on from —
    // an edited bundle file, an attachment added or removed, a changed reply style (CARD-0058).
    // Informational ONLY: it restarts with the new ones at its next launch and nothing here forces
    // that. False whenever there is no live session, or no recorded stamp to compare.
    bool BundlesOutOfDate = false,
    // CARD-0082 S2. Null = this agent uses the global ContextCompactionSettings value.
    bool? AutoCompactEnabled = null,
    int? AutoCompactIdleMinutes = null,
    int? AutoCompactContextPercent = null,
    // CARD-0106 S2. The agent's own launch environment. Values may reference a stored API key as
    // {{key:NAME}}; project keys (via the agent's board) override global ones at launch. Never
    // resolved here — this is what the operator typed, and a resolved value must never reach a DTO.
    IReadOnlyDictionary<string, string>? LaunchEnv = null,
    // CARD-0139. WHICH AGENT PROGRAM this row is. Read-only on the wire: with a TuiProfileId
    // attached this equals that profile's Kind (CARD-0138 D1); without one it is the row's own
    // truth. Default-valued so existing construction sites need no change.
    AgentKind Kind = AgentKind.ClaudeCode,
    // CARD-0334 S1. Bundle keys and instruction-file paths that have drifted from the live
    // session's recorded stamps. BundlesOutOfDate is Bundles.Count > 0 for compatibility.
    PolicyDrift? PolicyDrift = null,
    // CARD-0384: optional herdr placement labels. Null = unpinned / project default.
    string? HerdrWorkspaceLabel = null,
    string? HerdrTabLabel = null,
    Guid? StandingSpecialistOwnerId = null,
    string? StandingRecovery = null,
    DateTime? WorkerArchivedAt = null);

public sealed record AgentDetailDto(
    Guid Id,
    string Name,
    string Slug,
    string WorkingDirectory,
    /// <summary>Standing job (CLAUDE.md). Not a start prompt — see <see cref="CreateAgentRequest.Details"/>.</summary>
    string Details,
    Guid? DefaultWorkflowTemplateId,
    string? DefaultWorkflowTemplateName,
    AgentAssignmentPolicy AssignmentPolicy,
    AgentStatus Status,
    string? PersistentSessionId,
    Guid? CurrentCardId,
    Guid? BoardId,
    string? BoardName,
    IReadOnlyList<AgentQueueCardDto> Queue,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    // See AgentSummaryDto.LiveSession.
    AgentSessionSummaryDto? LiveSession = null,
    bool AlwaysOn = false,
    bool RemoteControlEnabled = false,
    AgentSupervisionDto? Supervision = null,
    string? SystemPromptAppend = null,
    AgentModelLevel ModelLevel = AgentModelLevel.High,
    // See AgentSummaryDto.Working.
    bool Working = false,
    Guid? TuiProfileId = null,
    string? ModelId = null,
    AgentTuiConfiguredSelectionDto? ConfiguredSelection = null,
    AgentTuiLiveSessionSelectionDto? LiveSessionSelection = null,
    AgentReplyStyle ReplyStyle = AgentReplyStyle.Normal,
    // Which lane hosts the interactive child (CARD-0160). PtyHost is the default; Herdr is opt-in.
    SessionBackend SessionBackend = SessionBackend.PtyHost,
    // The bundle stamps this agent's NEXT launch will carry — "style-caveman v1a2b3c4d". Read-only
    // and recomputed per request: there is no stored composition anywhere, which is the point.
    IReadOnlyList<string>? ComposedBundles = null,
    // See AgentSummaryDto.BundlesOutOfDate.
    bool BundlesOutOfDate = false,
    // The bundle KEYS attached to this agent, in composition order — what the settings modal's
    // multi-select round-trips. Distinct from ComposedBundles, which is the whole composition
    // (attachments AND the reply-style block) stamped with versions.
    IReadOnlyList<string>? AttachedBundleKeys = null,
    // CARD-0082 S2. Null = this agent uses the global ContextCompactionSettings value.
    bool? AutoCompactEnabled = null,
    int? AutoCompactIdleMinutes = null,
    int? AutoCompactContextPercent = null,
    // CARD-0106 S2. The agent's own launch environment. Values may reference a stored API key as
    // {{key:NAME}}; project keys (via the agent's board) override global ones at launch. Never
    // resolved here — this is what the operator typed, and a resolved value must never reach a DTO.
    IReadOnlyDictionary<string, string>? LaunchEnv = null,
    // CARD-0139. See AgentSummaryDto.Kind.
    AgentKind Kind = AgentKind.ClaudeCode,
    // CARD-0334 S1. See AgentSummaryDto.PolicyDrift.
    PolicyDrift? PolicyDrift = null,
    // CARD-0384: optional herdr placement labels. Null = unpinned / project default.
    string? HerdrWorkspaceLabel = null,
    string? HerdrTabLabel = null,
    Guid? StandingSpecialistOwnerId = null,
    PinClaudeImportMode PinClaudeImportMode = PinClaudeImportMode.Unverified,
    // CARD-2685: set only by the Start that opened a new conversation on a native-missing hold.
    string? StartNotice = null)
{
    /// <summary>CARD-0167 S2. Inherit (default), Endpoint, or Direct; see <c>Agent.ProviderEndpointMode</c>.</summary>
    public ProviderEndpointMode ProviderEndpointMode { get; init; } = ProviderEndpointMode.Inherit;
    /// <summary>CARD-0167 S2. The agent's own endpoint in Endpoint mode, null otherwise. URL and key NAME only.</summary>
    public ProviderEndpointDto? ProviderEndpoint { get; init; }
    /// <summary>Save-time advisories (CARD-0167 D-8): an endpoint key name that resolves nowhere, by name.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
    /// <summary>GitHub #185: who the agent belongs to for schedule permissions; null is the instance's own.</summary>
    public string? OwnerLogin { get; init; }
}

/// <summary>
/// What of a live session's standing instructions the repo has moved past (CARD-0334).
/// Null on either recorded stamp is no evidence for that input and never drift.
/// <see cref="Bundles"/> are bundle keys; <see cref="Files"/> are relative paths.
/// </summary>
public sealed record PolicyDrift(
    IReadOnlyList<string> Bundles,
    IReadOnlyList<string> Files,
    PolicyRefreshMode Mode = PolicyRefreshMode.Auto,
    DateTime? LastRefreshedAt = null)
{
    public static PolicyDrift None { get; } = new([], []);

    public bool HasDrift => Bundles.Count > 0 || Files.Count > 0;

    /// <summary>
    /// Diff the live session's recorded stamps against a composition recomputed now.
    /// A null launched stamp is no evidence (CARD-0213 attached panes, pre-column rows) and
    /// never contributes keys; an empty string is a real "this launch carried nothing".
    /// </summary>
    public static PolicyDrift Of(
        string? launchedBundleStamp,
        string currentBundleStamp,
        string? launchedFileStamp,
        string currentFileStamp,
        PolicyRefreshMode mode = PolicyRefreshMode.Auto,
        DateTime? lastRefreshedAt = null) =>
        new(
            DiffKeys(launchedBundleStamp, currentBundleStamp),
            DiffKeys(launchedFileStamp, currentFileStamp),
            mode,
            lastRefreshedAt);

    internal static IReadOnlyList<string> DiffKeys(string? launchedStamp, string currentStamp)
    {
        if (launchedStamp is null)
            return [];

        var launched = ParseStampLine(launchedStamp);
        var current = ParseStampLine(currentStamp);
        if (launched.Count == 0 && current.Count == 0)
            return [];

        var drifted = new List<string>();
        foreach (var key in current.Keys)
        {
            if (!launched.TryGetValue(key, out var version)
                || !string.Equals(version, current[key], StringComparison.Ordinal))
            {
                drifted.Add(key);
            }
        }

        foreach (var key in launched.Keys)
        {
            if (!current.ContainsKey(key))
                drifted.Add(key);
        }

        return drifted;
    }

    internal static Dictionary<string, string> ParseStampLine(string stampLine)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(stampLine))
            return result;

        foreach (var part in stampLine.Split(", ", StringSplitOptions.RemoveEmptyEntries))
        {
            var split = part.LastIndexOf(" v", StringComparison.Ordinal);
            if (split <= 0 || split + 2 >= part.Length)
                continue;
            result[part[..split]] = part[(split + 2)..];
        }

        return result;
    }
}

/// <summary>
/// One attachable bundle from the catalog (CARD-0058). The catalog is CODE — markdown files in the
/// repo — so this is read-only everywhere; the only thing an operator chooses is which agent carries
/// which key.
/// </summary>
public sealed record InstructionBundleDto(
    string Key,
    // Content hash of the bundle file. Changes when the file changes; there is nothing to bump.
    string Version,
    // "board-api v1a2b3c4d" — the same string that rides the composed output and the drift stamp.
    string Stamp,
    // First line of the file, for the picker. The bundles lead with a title line by convention.
    string Summary,
    int Chars);

public sealed record AgentTuiConfiguredSelectionDto(
    Guid? TuiProfileId,
    string? ModelId,
    string? ProfileDisplayName,
    int? ProfileRevision);

public sealed record AgentTuiLiveSessionSelectionDto(
    Guid? TuiProfileRevisionId,
    string? EffectiveModelId,
    bool PendingRestart);

/// <summary>Supervision snapshot for an always-on agent (see AgentSupervisionState).</summary>
public sealed record AgentSupervisionDto(
    bool Suspended,
    int ConsecutiveFailures,
    DateTime? NextRestartAt,
    int LastEscalationTier,
    int HerdrConsecutiveFailures = 0,
    DateTime? HerdrFailureHeldAt = null,
    HerdrSupervisionFailureKind? LastHerdrFailureKind = null,
    int RestartBackoffFailures = 0,
    DateTime? ContinuityHeldAt = null,
    Guid? ContinuitySessionId = null,
    StandingContinuityReason? ContinuityReason = null,
    string? ContinuityEvidence = null,
    int ContinuityResumeFailures = 0);

public sealed record StandingSessionHistoryDto(IReadOnlyList<StandingSessionHistoryItemDto> Items, Guid? NextBefore);

public sealed record StandingSessionHistoryItemDto(Guid Id, DateTime CreatedAt, DateTime? EndedAt,
    AgentKind Kind, string Cwd, SessionStatus Status, string OwnershipEvidence, bool Eligible, string? RefusalCode);

public sealed record AgentIncidentDto(
    Guid Id,
    Guid AgentId,
    Guid? SessionId,
    AgentIncidentKind Kind,
    AlertSeverity Severity,
    string Message,
    int? ExitCode,
    string? FailureReason,
    DateTime CreatedAt,
    int? ExitSignal = null);

public sealed record AgentQueueCardDto(
    Guid CardId,
    Guid BoardId,
    string BoardName,
    string Identifier,
    string Title,
    CardImportance Importance,
    CardUrgency Urgency,
    int QueuePosition,
    Guid? ActiveWorkflowRunId,
    CardWorkflowRunStatus? WorkflowStatus,
    string? CurrentStageName);

public sealed record CreateAgentRequest(
    string Name,
    string WorkingDirectory,
    /// <summary>
    /// Standing job for this agent (CLAUDE.md "## Your job"). Not delivered as a first prompt on
    /// start. To give a cardless agent work, pass <see cref="StartAgentRequest.Prompt"/> or
    /// <c>POST /api/sessions/{id}/messages</c>. Card work uses the card description, not this field.
    /// </summary>
    string? Details = null,
    Guid? DefaultWorkflowTemplateId = null,
    AgentAssignmentPolicy AssignmentPolicy = AgentAssignmentPolicy.AutoPick,
    bool CreateWorkingDirectory = false,
    // Null = High (the default level - the Opus tier - unless picked otherwise).
    AgentModelLevel? ModelLevel = null,
    // Null/omitted = installation default profile.
    Guid? TuiProfileId = null,
    // Null/omitted = runner default model (no exact --model argument).
    string? ModelId = null,
    // CARD-0060 / CARD-0032. Create carries ReplyStyle, SystemPromptAppend and BundleKeys so a
    // standing orchestrator exists with its contract from the first write, not after a PATCH.
    AgentReplyStyle ReplyStyle = AgentReplyStyle.Normal,
    // CARD-0160. Null = PtyHost (the only lane that existed before this field).
    SessionBackend? SessionBackend = null,
    // CARD-0008 / CARD-0255: omit vs explicit-false must be distinguishable so a preset can
    // supply AlwaysOn/RemoteControlEnabled. Null = unset (preset or hard default false).
    bool? AlwaysOn = null,
    bool? RemoteControlEnabled = null,
    // CARD-0082 S2. Null = use the global ContextCompactionSettings value.
    bool? AutoCompactEnabled = null,
    int? AutoCompactIdleMinutes = null,
    int? AutoCompactContextPercent = null,
    // Null/omitted = inherit the project's only board, or create the first board for a new project.
    Guid? BoardId = null,
    // CARD-0032. Null = none. Applied the same way UpdateAsync applies them.
    IReadOnlyList<string>? BundleKeys = null,
    string? SystemPromptAppend = null,
    // CARD-0255. Null = bare create. Applied only here; never stored, never re-asserted on PATCH.
    string? Preset = null,
    // CARD-0384. Null/blank = default (unpinned). Trimmed; control characters / length > 256 are 422.
    string? HerdrWorkspaceLabel = null,
    string? HerdrTabLabel = null,
    // CARD-0604 D-2. Null = the local runner. Only the configured PhoneHomeRunner:AllowedRunnerId
    // is admitted (422 otherwise); a runner-bound agent's sessions launch in that container.
    string? RunnerId = null,
    // CARD-0167 S2. Null = Inherit. Endpoint mode requires ProviderEndpoint, validated against the
    // agent's final kind (after any TUI profile is applied).
    ProviderEndpointMode? ProviderEndpointMode = null,
    ProviderEndpointDto? ProviderEndpoint = null);

public sealed record DraftAgentRequest(string Description);

public sealed record DraftAgentResponse(
    string Name,
    string WorkingDirectory,
    string Details,
    AgentAssignmentPolicy AssignmentPolicy,
    bool UsedAi);

public sealed record UpdateAgentRequest(
    string Name,
    string WorkingDirectory,
    /// <summary>
    /// Standing job for this agent (CLAUDE.md "## Your job"). Not delivered as a first prompt on
    /// start. See <see cref="CreateAgentRequest.Details"/>.
    /// </summary>
    string? Details,
    Guid? DefaultWorkflowTemplateId,
    AgentAssignmentPolicy AssignmentPolicy,
    // Null = leave unchanged. Every agent keeps a default board — an update can move it to
    // another board, never clear the link.
    Guid? BoardId = null,
    // Null = leave unchanged (keeps older callers working).
    bool? AlwaysOn = null,
    bool? RemoteControlEnabled = null,
    // Null = leave unchanged; empty/whitespace = clear.
    string? SystemPromptAppend = null,
    // Null = leave unchanged.
    AgentModelLevel? ModelLevel = null,
    // Null = leave profile selection unchanged. When set, ModelId is applied too (null clears exact model).
    Guid? TuiProfileId = null,
    string? ModelId = null,
    // Null = leave unchanged (CARD-0060), so an older caller cannot reset a chosen style to Normal.
    AgentReplyStyle? ReplyStyle = null,
    // CARD-0160. Null = leave unchanged, so an older caller cannot silently reset a chosen backend
    // to PtyHost. Applied only after the Kind refusal check (CARD-0186 lifted AlwaysOn / channel-bound).
    SessionBackend? SessionBackend = null,
    // The bundles this agent carries on top of what its role implies (CARD-0058 slice 6). Null =
    // leave unchanged, same reason as ReplyStyle: an older caller must not silently detach
    // everything. An EMPTY list is the explicit "detach all". Order is composition order; unknown or
    // style keys are rejected 422 rather than dropped, because a key an operator typed that names
    // nothing is a mistake worth hearing about.
    IReadOnlyList<string>? BundleKeys = null,
    // CARD-0082 S2. Unlike AlwaysOn (null = leave unchanged), these three ARE applied even when
    // null: null on the entity means "use the global ContextCompactionSettings value", and the
    // settings modal round-trips the empty/use-default state as JSON null. An older caller that
    // omits them therefore resets any override to the installation default — the safe direction,
    // and these columns are new.
    bool? AutoCompactEnabled = null,
    int? AutoCompactIdleMinutes = null,
    int? AutoCompactContextPercent = null,
    // CARD-0106 S2. Null = leave unchanged (same contract as ReplyStyle/BundleKeys: an older caller
    // must not silently wipe an environment somebody configured). An EMPTY dictionary is the
    // explicit "clear it". Values may carry {{key:NAME}}; a placeholder in a NAME is rejected 422.
    IReadOnlyDictionary<string, string>? LaunchEnv = null,
    // CARD-0139. Null = leave unchanged (the convention every optional field on this record follows).
    // ASSERT-OR-SET, not a free setter: with a TuiProfileId attached — the agent's existing one, or
    // one this same request supplies — Kind is DERIVED from that profile (CARD-0138 D1) and this
    // value is only checked against it; a disagreement is refused rather than written. It is applied
    // as a value only for an agent with no profile at all, and never for a pool delegate.
    AgentKind? Kind = null,
    // CARD-0334 S3. Null = leave unchanged (an older caller must not reset a chosen mode to Auto).
    PolicyRefreshMode? PolicyRefreshMode = null,
    // CARD-0384. Null = leave unchanged; empty/whitespace = clear. Same contract as SystemPromptAppend.
    string? HerdrWorkspaceLabel = null,
    string? HerdrTabLabel = null,
    // CARD-0262. Null = leave unchanged. Operator-only; a present task-token header on PATCH is 403.
    PinClaudeImportMode? PinClaudeImportMode = null,
    // CARD-0167 S2. Both null = leave unchanged. A mode other than Endpoint drops the agent's own
    // endpoint (an endpoint sent beside it is 422 provider_endpoint_not_applicable, not dropped);
    // Endpoint mode needs an endpoint in this request or already stored (422
    // provider_endpoint_required), validated against the kind this PATCH leaves the agent with.
    ProviderEndpointMode? ProviderEndpointMode = null,
    ProviderEndpointDto? ProviderEndpoint = null,
    // GitHub #185. Null = leave unchanged; empty/whitespace = clear (the instance's own agent). Who the agent belongs to
    // for schedule permissions: a non-admin person or BYOA key may schedule only into agents they own.
    string? OwnerLogin = null);

/// <summary>CARD-0334 S3. Body of <c>POST /api/agents/{id}/refresh-policy</c>.</summary>
public sealed record RefreshPolicyRequest(bool Force = false);

/// <summary>
/// CARD-0334 S3. Manual refresh result. <see cref="Agent"/> is the post-action detail DTO.
/// A Notify-lane 200 is <c>refreshed: false, notified: true</c>; a no-op (already current,
/// already notified of this drift, or idle/cooldown without force) is both false.
/// </summary>
public sealed record RefreshPolicyResultDto(
    bool Refreshed,
    bool Notified,
    AgentDetailDto Agent);

// Fresh forces a brand-new conversation; by default a cardless (interactive) start resumes the
// agent's previous Claude session so the terminal picks up where it left off.
// RemoteControl: null = use the agent's persisted RemoteControlEnabled setting (the normal case);
// true/false override for this start only.
public sealed record StartAgentRequest(
    bool? RemoteControl = null,
    bool Fresh = false,
    /// <summary>
    /// Bypass the CARD-0136 subscription-quota launch gate. Default false: a fresh low
    /// reading refuses the start with 409 <c>subscription_quota_low</c>. Internal
    /// callers that cannot choose a provider pass true.
    /// </summary>
    bool IgnoreSubscriptionQuota = false,
    /// <summary>
    /// Accepted on the wire so a caller who copies the create flag does not get a 400.
    /// Start never honours it (CARD-0309): a start is a launch, and there is no
    /// spawn-into-a-held-model switch. AlwaysOn Fable stays down.
    /// </summary>
    bool IgnoreModelDisabled = false,
    /// <summary>
    /// Overlay on this launch only (CARD-0106). Not persisted; an AlwaysOn restart or
    /// resume-recovery rebuilds from the agent's stored <c>launchEnv</c>. ANTIPHON_* names
    /// are refused 422. Does not cascade to child tasks — that is what a project default is for.
    /// </summary>
    IReadOnlyDictionary<string, string>? LaunchEnvOverride = null,
    /// <summary>
    /// Optional first work prompt for a <c>cardless</c> start (CARD-0283). Enqueued WhenIdle after
    /// boot (after remote-control setup and any launch note) and typed once the composer is idle.
    /// <see cref="CreateAgentRequest.Details"/> is standing-job metadata and is never used as this
    /// body. Omit to leave the session idle at the composer — the designed empty-shell path
    /// (AlwaysOn, channel-bound, UI Start, "task later via POST /api/sessions/{id}/messages").
    /// 422 when this agent has spawnable card work: the card description is already the prompt.
    /// Ignored when Start is a no-op because a live session already exists; send a session
    /// message instead. Running does not mean a prompt was delivered.
    /// </summary>
    string? Prompt = null,
    /// <summary>
    /// CARD-0334 S2. When set, this start is a policy-refresh resume: the launch note's
    /// resume body is <c>ChannelPreamble.PolicyRefreshResumeBody</c> of this delta, even if
    /// the agent has no channel preamble. Stamps and file names only — never bundle text.
    /// The sweep is the writer; a client that copies it onto a manual start just gets the note.
    /// </summary>
    string? PolicyRefreshDelta = null,
    bool ResetHerdrFailureHold = false,
    /// <summary>
    /// CARD-0412 automatic standing recovery. Must not clear human latches, Herdr holds,
    /// or the suspend flag, and must not set ResetHerdrFailureHold / AllowUnauthenticatedProvider.
    /// </summary>
    bool CapacityRecovery = false,
    Guid? ResumeSessionId = null,
    bool RetryContinuity = false,
    /// <summary>
    /// CARD-2787. Start although the runner of an earlier conversation cannot say whether its process still
    /// lives. The caller accepts that both may work until that runner is back; the old one is then stopped.
    /// Never overrides a process that a runner reports alive. The endpoint requires the operator credential for it.
    /// </summary>
    bool AcceptUnverifiedRunner = false);

/// <summary>CARD-0213: bind a standing Herdr agent to an existing operator pane.</summary>
public sealed record AttachHerdrPaneRequest(string PaneId, bool AcceptUnverifiedRunner = false);

/// <summary>
/// CARD-0214: result of <c>POST /api/agents/{id}/ensure-directory</c>. Creates the agent's
/// already-configured working directory; never takes a path from the caller.
/// </summary>
public sealed record EnsureWorkingDirectoryResultDto(Guid AgentId, string WorkingDirectory);

public sealed record AssignAgentCardRequest(Guid CardId);

public sealed record ReorderAgentQueueRequest(IReadOnlyList<Guid> CardIds);

public sealed record AgentChangedEventDto(Guid AgentId);

public sealed record PreamblePresetDto(string Template);

public sealed record AgentQueueChangedEventDto(
    Guid AgentId,
    Guid? CardId = null,
    IReadOnlyList<Guid>? CardIds = null,
    Guid? BoardId = null);

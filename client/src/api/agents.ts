import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiDelete, apiGet, apiPatch, apiPost } from './client'
import { boardKeys, type AgentKind, type AgentSessionSummaryDto, type CardImportance, type CardUrgency } from './boards'
import type { ProviderEndpointDto } from './projects'
import { useConnectionStore } from '../stores/connectionStore'

/**
 * CARD-0167. Inherit uses the project endpoint for the agent's kind; Endpoint uses the agent's own;
 * Direct exempts this agent from the project endpoint.
 */
export type ProviderEndpointMode = 'Inherit' | 'Endpoint' | 'Direct'

export type { ContextFullnessState } from './boards'

export interface AgentRegistryDto {
  defaultDefinition: string
  definitions: AgentDefinitionDto[]
}

export interface AgentDefinitionDto {
  name: string
  kind: AgentKind
  isDefault: boolean
}

export type AgentAssignmentPolicy = 'AutoPick' | 'ManualConfirm' | 'Paused'

/**
 * How the agent writes (CARD-0060). `Normal` composes to NOTHING at launch — it is the default and
 * the migration backfill, so choosing it changes an agent's launch arguments by exactly zero bytes.
 */
export type AgentReplyStyle = 'Normal' | 'Terse' | 'Caveman' | 'Brief' | 'Phone' | 'Explanatory'

/**
 * Which lane hosts the interactive child (CARD-0160). `PtyHost` is the default — Herdr is opt-in
 * and Claude-only until CARD-0187.
 */
export type SessionBackend = 'PtyHost' | 'Herdr'

export const SESSION_BACKEND_OPTIONS: Array<{
  value: SessionBackend
  label: string
  description: string
}> = [
  {
    value: 'PtyHost',
    label: 'Pty host',
    description: 'Detached pty-host process — the existing default. Survives runner restarts.',
  },
  {
    value: 'Herdr',
    label: 'Herdr',
    description:
      "Session runs in a pane of the operator's herdr instance — visible and natively attachable, but it does not survive a herdr restart; an always-on agent is resumed into a new pane by supervision.",
  },
]

/** Picker options for voice and audience. Normal is the default and is deliberately first. */
export const AGENT_REPLY_STYLE_OPTIONS: Array<{
  value: AgentReplyStyle
  label: string
  description: string
}> = [
  {
    value: 'Normal',
    label: 'Normal',
    description: 'No style instruction at all — the model writes the way it does by default.',
  },
  {
    value: 'Terse',
    label: 'Terse',
    description: 'Answer first, one line where one line will do. No preamble, no sign-off.',
  },
  {
    value: 'Caveman',
    label: 'Caveman',
    description: 'Short word. Drop small word. Paths, flags and code still written exactly.',
  },
  {
    value: 'Brief',
    label: 'Brief',
    description: 'Short bullets, minimum words, only what changes a decision. Paths, flags and code still exact.',
  },
  {
    value: 'Phone',
    label: 'Phone',
    description: 'Minimal Telegram/Slack replies. Short bullets, about 5–7 words; no tables. Delegate reports keep their own contracts.',
  },
  {
    value: 'Explanatory',
    label: 'Explanatory',
    description: 'Answer first, then the reasoning: alternatives, what it depends on, where it was read.',
  },
]
/**
 * Generic model capability LEVEL — each agent kind maps it to its provider's ladder at launch
 * (Claude today: Frontier→Fable, High→Opus, Medium→Sonnet, Low→Haiku; a future GPT kind would
 * map e.g. Sol=Frontier, Terra=High, Luna=Medium). Never a pinned model version.
 */
export type AgentModelLevel = 'Frontier' | 'High' | 'Medium' | 'Low'

/** Picker options in capability order; High (the Opus tier) is the default. */
export const AGENT_MODEL_LEVEL_OPTIONS: Array<{
  value: AgentModelLevel
  label: string
  description: string
}> = [
  {
    value: 'Frontier',
    label: 'Frontier',
    description:
      'The most capable model — the very hardest tasks, highest level of reasoning. Highest cost and token usage. Claude: Fable.',
  },
  {
    value: 'High',
    label: 'High (default)',
    description:
      'Frontier-grade daily driver — hard tasks, deep reasoning. Higher cost and token usage. Claude: Opus.',
  },
  {
    value: 'Medium',
    label: 'Medium',
    description: 'Balanced — strong everyday reasoning at moderate cost and token usage. Claude: Sonnet.',
  },
  {
    value: 'Low',
    label: 'Low',
    description: 'Fast and light — simple tasks and quick replies. Lowest cost and token usage. Claude: Haiku.',
  },
]
export type AgentStatus = 'Idle' | 'Ready' | 'Running' | 'WaitingForHumanReview' | 'Stopped' | 'Disconnected' | 'Failed'
export type CardWorkflowRunStatus = 'Queued' | 'Running' | 'WaitingForHumanReview' | 'Completed' | 'Failed' | 'Canceled'

export interface AgentSummaryDto {
  workerArchivedAt?: string | null
  id: string
  name: string
  slug: string
  workingDirectory: string
  /** Standing job (CLAUDE.md). Not sent as a first prompt on start. */
  details: string
  defaultWorkflowTemplateId: string | null
  defaultWorkflowTemplateName: string | null
  assignmentPolicy: AgentAssignmentPolicy
  status: AgentStatus
  persistentSessionId: string | null
  currentCardId: string | null
  boardId: string | null
  boardName: string | null
  queueLength: number
  createdAt: string
  updatedAt: string
  /** The agent's persistent session when currently live (Starting/Running/Stopping), else null. */
  liveSession: AgentSessionSummaryDto | null
  /** Supervised: auto-started at boot, auto-restarted on crash (never-give-up backoff ladder). */
  alwaysOn: boolean
  /** Remote control is part of the agent's setup: every start path arms /remote-control. */
  remoteControlEnabled: boolean
  /** Present for always-on agents with supervision history. */
  supervision: AgentSupervisionDto | null
  /**
   * Channel preamble template appended to the system prompt on every interactive launch
   * (--append-system-prompt). Null = none; also disables bootstrap/restart/recovery notes.
   */
  systemPromptAppend: string | null
  /** Generic model capability level for the agent's sessions. High (the Opus tier) is the default. */
  modelLevel: AgentModelLevel
  /**
   * Transcript-derived "mid-turn right now" for the live session. Distinct from status=Running,
   * which only means the agent was started — this is what deserves a spinner.
   */
  working: boolean
  tuiProfileId?: string | null
  modelId?: string | null
  configuredSelection?: {
    tuiProfileId: string | null
    modelId: string | null
    profileDisplayName: string | null
    profileRevision: number | null
  } | null
  liveSessionSelection?: {
    tuiProfileRevisionId: string | null
    effectiveModelId: string | null
    pendingRestart: boolean
  } | null
  /** How the agent writes. Absent on an older server response — treat as 'Normal'. */
  replyStyle?: AgentReplyStyle
  /**
   * Which lane hosts the interactive child (CARD-0160). Absent on an older server — treat as
   * 'PtyHost'.
   */
  sessionBackend?: SessionBackend
  /** CARD-0384: optional herdr workspace label. Null = project default. */
  herdrWorkspaceLabel?: string | null
  /** CARD-0384: optional dedicated herdr tab label. Null = last-pane then allocator. */
  herdrTabLabel?: string | null
  standingSpecialistOwnerId?: string | null
  standingRecovery?: string | null
  /**
   * The live session was launched with instruction bundles the repo has since moved on from — an
   * edited bundle file, an attachment added or removed, a changed reply style (CARD-0058).
   * Informational only: the agent picks the new ones up at its next launch and nothing forces that.
   * Derived as `policyDrift.bundles.length > 0` when the fuller drift DTO is present.
   */
  bundlesOutOfDate?: boolean
  /**
   * Bundle keys and instruction-file paths that have drifted from the live session's recorded
   * stamps (CARD-0334). Absent on an older server — fall back to `bundlesOutOfDate`.
   */
  policyDrift?: PolicyDriftDto | null
  /**
   * Per-agent auto-compact overrides (CARD-0082). Null / omitted = use the installation
   * ContextCompactionSettings value.
   */
  autoCompactEnabled?: boolean | null
  autoCompactIdleMinutes?: number | null
  autoCompactContextPercent?: number | null
  /** Per-agent launch environment. Values can refer to stored API keys as {{key:NAME}}. */
  launchEnv?: Record<string, string> | null
  /**
   * WHICH AGENT PROGRAM this row is (CARD-0139). With a tuiProfileId attached this equals that
   * profile's kind; without one it is the row's own truth. Absent on an older server response.
   */
  kind?: AgentKind
}

export type PolicyRefreshMode = 'Auto' | 'Relaunch' | 'Notify' | 'Off'

export const POLICY_REFRESH_MODE_OPTIONS: Array<{
  value: PolicyRefreshMode
  label: string
  description: string
}> = [
  {
    value: 'Auto',
    label: 'Auto (relaunch when idle)',
    description:
      'Always-on Claude agents relaunch with --resume at the next idle window; everything else gets a note.',
  },
  {
    value: 'Relaunch',
    label: 'Relaunch',
    description:
      'Kill and resume with rebuilt launch args at the next idle boundary. Falls back to a note when resume is not possible.',
  },
  {
    value: 'Notify',
    label: 'Notify only',
    description:
      'WhenIdle system note naming what changed. The process keeps its current prompt until the next launch.',
  },
  {
    value: 'Off',
    label: 'Off',
    description: 'Neither lane. Drift is still visible on the badge.',
  },
]

export interface PolicyDriftDto {
  bundles: string[]
  files: string[]
  mode?: PolicyRefreshMode
  lastRefreshedAt?: string | null
}

export interface AgentSupervisionDto {
  restartBackoffFailures?: number
  continuityHeldAt?: string | null
  continuitySessionId?: string | null
  continuityReason?: 'NativeSessionMissing' | 'TargetMissing' | 'TargetIncompatible' | 'OwnershipUnproven' | 'RepeatedResumeFailure' | 'AutomaticFreshRefused' | null
  continuityResumeFailures?: number
  continuityEvidence?: string | null
  herdrConsecutiveFailures?: number
  herdrFailureHeldAt?: string | null
  lastHerdrFailureKind?: 'NonQualifying' | 'PaneClosed' | 'ChildGone' | 'DetectTimeout' | 'ServerUnreachable' | null
  suspended: boolean
  consecutiveFailures: number
  nextRestartAt: string | null
  lastEscalationTier: number
}

export type AgentIncidentKind =
  | 'StandingContinuityHeld'
  | 'StandingFreshSelected'
  | 'StandingResumeSelected'
  | 'ResumeUnsupported'
  | 'HerdrSupervisionHeld'
  | 'HerdrSupervisionRetried'
  | 'Crash'
  | 'StartFailure'
  | 'RestartScheduled'
  | 'Recovered'
  | 'BackoffEscalated'
  | 'SuspendedByUser'
  | 'ResumedByUser'
  | 'RcDegraded'
  | 'RcReArmed'
  | 'RcRestart'
  | 'LivenessProbeFailed'
  | 'DeliveryVerificationFailed'
  | 'ContextCompacted'
  | 'DeliveryUnverified'
  | 'LaunchInterruptedByRestart'
  | 'PolicyRefreshed'
  | 'PolicyRefreshFailed'
  | 'PolicyDriftNotified'
  | 'StandingAutomaticFreshStarted'
  | 'StandingAutomaticFreshRefused'

export type AlertSeverity = 'Info' | 'Warning' | 'Error' | 'Critical'

export interface AgentIncidentDto {
  id: string
  agentId: string
  sessionId: string | null
  kind: AgentIncidentKind
  severity: AlertSeverity
  message: string
  exitCode: number | null
  exitSignal?: number | null
  failureReason: string | null
  createdAt: string
}

export interface AgentQueueCardDto {
  cardId: string
  boardId: string
  boardName: string
  identifier: string
  title: string
  importance: CardImportance
  urgency: CardUrgency
  queuePosition: number
  activeWorkflowRunId: string | null
  workflowStatus: CardWorkflowRunStatus | null
  currentStageName: string | null
}

export interface AgentDetailDto extends AgentSummaryDto {
  queue: AgentQueueCardDto[]
  /**
   * The instruction bundles this agent's NEXT launch will carry, as `"style-caveman v1a2b3c4d"`.
   * Read-only and recomputed server-side per request: nothing composed is stored anywhere, so this
   * list cannot drift from what the repo's bundle files currently say.
   */
  composedBundles?: string[] | null
  /**
   * The bundle KEYS attached to this agent, in composition order — what the settings modal's picker
   * round-trips. Distinct from `composedBundles`, which is the whole composition (attachments AND
   * the reply-style block) stamped with versions.
   */
  attachedBundleKeys?: string[] | null
  /** CARD-0167. Absent on an older server, which means Inherit. */
  providerEndpointMode?: ProviderEndpointMode
  /** CARD-0167. The agent's own endpoint in Endpoint mode, null otherwise. URL and key NAME only. */
  providerEndpoint?: ProviderEndpointDto | null
  /** CARD-0167 D-8: save-time advisories, e.g. an endpoint key name not stored in any scope yet. */
  warnings?: string[]
}

/**
 * One attachable bundle from the catalog (CARD-0058). The catalog is CODE — markdown files under
 * `server/Bundles/`, versioned by content hash — so this is read-only: the only thing an operator
 * chooses is which agent carries which key. Reply-style bundles are deliberately absent; the reply
 * style dropdown already picks one.
 */
export interface InstructionBundleDto {
  key: string
  /** Content hash of the bundle file. Changes when the file changes; there is nothing to bump. */
  version: string
  /** `"board-api v1a2b3c4d"` — the same string that rides the composed output and the drift stamp. */
  stamp: string
  /** The bundle's opening sentence, for the picker. */
  summary: string
  chars: number
}

export interface CreateAgentRequest {
  name: string
  workingDirectory: string
  /**
   * Standing job for this agent, written into CLAUDE.md. Not delivered as a first prompt on
   * start — pass `StartAgentRequest.prompt` or POST /api/sessions/{id}/messages.
   */
  details?: string | null
  defaultWorkflowTemplateId?: string | null
  assignmentPolicy?: AgentAssignmentPolicy
  createWorkingDirectory?: boolean
  /** Omit/null = High (the default level — the Opus tier — unless picked otherwise). */
  modelLevel?: AgentModelLevel | null
  tuiProfileId?: string | null
  modelId?: string | null
  /** Omit = Normal. */
  replyStyle?: AgentReplyStyle
  /** Omit = PtyHost (CARD-0160). */
  sessionBackend?: SessionBackend
  /** Supervised from birth: auto-started at boot, auto-restarted on crash. Omit = preset or false. */
  alwaysOn?: boolean | null
  remoteControlEnabled?: boolean | null
  /** CARD-0255. Omit/null = bare create. Applied at create only; never stored. */
  preset?: string | null
  /** Null / omit = use the installation ContextCompactionSettings value. */
  autoCompactEnabled?: boolean | null
  autoCompactIdleMinutes?: number | null
  autoCompactContextPercent?: number | null
  /** Omit/null = inherit the project's only board, or create the first board for a new project. */
  boardId?: string | null
  /** Omit/null = no attached instruction bundles. */
  bundleKeys?: string[] | null
  /** Omit/null = no agent-specific appended system prompt. */
  systemPromptAppend?: string | null
  /** CARD-0384. Omit/null/blank = unpinned. */
  herdrWorkspaceLabel?: string | null
  herdrTabLabel?: string | null
  /** CARD-0167. Omit/null = Inherit. Endpoint mode needs providerEndpoint. */
  providerEndpointMode?: ProviderEndpointMode | null
  providerEndpoint?: ProviderEndpointDto | null
}

export interface UpdateAgentRequest {
  name: string
  workingDirectory: string
  details?: string | null
  defaultWorkflowTemplateId?: string | null
  assignmentPolicy: AgentAssignmentPolicy
  /** Omit/null = leave unchanged. Every agent keeps a default board — it can be moved, not cleared. */
  boardId?: string | null
  /** Omit/null = leave unchanged. */
  alwaysOn?: boolean | null
  remoteControlEnabled?: boolean | null
  /** Omit/null = leave unchanged; empty string = clear. */
  systemPromptAppend?: string | null
  /** Omit/null = leave unchanged. */
  modelLevel?: AgentModelLevel | null
  /** When set, also applies modelId (null clears exact model). */
  tuiProfileId?: string | null
  modelId?: string | null
  /** Omit/null = leave unchanged, so an older client cannot reset a chosen style to Normal. */
  replyStyle?: AgentReplyStyle | null
  /** Omit/null = leave unchanged (CARD-0160), so an older client cannot reset a chosen backend. */
  sessionBackend?: SessionBackend | null
  /**
   * The bundles this agent carries on top of what its role implies (CARD-0058). Omit/null = leave
   * unchanged, same reason as replyStyle — an older client must not silently detach everything. An
   * EMPTY array is the explicit "detach all". Order is composition order.
   */
  bundleKeys?: string[] | null
  /**
   * Per-agent auto-compact overrides (CARD-0082). Always sent from the settings modal, including
   * JSON null for "use the installation default".
   */
  autoCompactEnabled?: boolean | null
  autoCompactIdleMinutes?: number | null
  autoCompactContextPercent?: number | null
  /** Null/omitted leaves existing values unchanged; an empty object clears all launch environment. */
  launchEnv?: Record<string, string> | null
  /**
   * CARD-0139. Omit/null = leave unchanged. Assert-or-set: with a tuiProfileId attached this is
   * checked against the profile's kind (agreement is a no-op, disagreement is 409), not written.
   * Written only for a non-pool agent with no profile. Pool delegates always 409.
   */
  kind?: AgentKind | null
  /**
   * CARD-0334 S3. Omit/null = leave unchanged, so an older client cannot reset a chosen mode
   * to Auto. `Auto` is the stored default (AlwaysOn Claude relaunches; others are notified).
   */
  policyRefreshMode?: PolicyRefreshMode | null
  /**
   * CARD-0384. Omit/null = leave unchanged; empty string = clear. Same contract as
   * systemPromptAppend.
   */
  herdrWorkspaceLabel?: string | null
  herdrTabLabel?: string | null
  /**
   * CARD-0167. Both omitted = leave unchanged. A mode other than Endpoint drops the agent's own
   * endpoint and must be sent with providerEndpoint null (an endpoint beside it is 422).
   */
  providerEndpointMode?: ProviderEndpointMode | null
  providerEndpoint?: ProviderEndpointDto | null
}

export interface DraftAgentRequest {
  description: string
}

export interface DraftAgentResponse {
  name: string
  workingDirectory: string
  details: string
  assignmentPolicy: AgentAssignmentPolicy
  usedAi: boolean
}

export interface AssignAgentCardRequest {
  cardId: string
}

export interface StartAgentRequest {
  resumeSessionId?: string
  retryContinuity?: boolean
  resetHerdrFailureHold?: boolean
  /** Omit = use the agent's persisted remoteControlEnabled setting. */
  remoteControl?: boolean | null
  /** Force a brand-new conversation. By default an interactive start resumes the agent's previous Claude session. */
  fresh?: boolean
  /**
   * Bypass the subscription-quota launch gate. A 409 `subscription_quota_low` is the
   * refusal; re-send with this true to launch anyway. No UI wires it in CARD-0136.
   */
  ignoreSubscriptionQuota?: boolean
  /**
   * Accepted on the wire so a copied create flag is not a 400. Start never honours
   * it — a start is a launch (CARD-0309).
   */
  ignoreModelDisabled?: boolean
  /**
   * Optional first work prompt for a cardless start. Typed after boot once the composer is idle.
   * `details` is standing-job metadata (CLAUDE.md) and is never sent as this prompt. Omit to
   * leave the session idle — send POST /api/sessions/{id}/messages to give work later.
   * 422 when the agent has spawnable card work (the card description is already the prompt).
   */
  prompt?: string | null
}

export const agentKeys = {
  definitions: ['agents', 'definitions'] as const,
  bundles: ['agents', 'bundles'] as const,
  all: ['agents', 'list'] as const,
  /** CARD-2932: the list with the stopped task workers, under `all` so every list invalidation refetches it too. */
  allWithStoppedWorkers: ['agents', 'list', 'with-stopped-workers'] as const,
  detail: (id: string) => ['agents', 'detail', id] as const,
  queue: (id: string) => ['agents', 'queue', id] as const,
  incidents: (id: string) => ['agents', 'incidents', id] as const,
}

export function useAgentIncidents(id: string | null, enabled = true) {
  return useQuery({
    queryKey: id ? agentKeys.incidents(id) : ['agents', 'incidents', 'missing'],
    queryFn: () => {
      if (!id) {
        throw new Error('Agent id is required')
      }
      return apiGet<AgentIncidentDto[]>(`/agents/${id}/incidents?take=50`)
    },
    enabled: enabled && !!id,
  })
}

export interface PreamblePresetDto {
  template: string
}

/** The channel-preamble preset template for a provider (default: telegram). */
export function fetchPreamblePreset(provider = 'telegram') {
  return apiGet<PreamblePresetDto>(`/agents/preamble-preset?provider=${encodeURIComponent(provider)}`)
}

export function useAgentDefinitions() {
  return useQuery({
    queryKey: agentKeys.definitions,
    queryFn: () => apiGet<AgentRegistryDto>('/agents/definitions'),
  })
}

/**
 * The bundles an operator may attach to an agent. The catalog only changes when the server does, so
 * this is fetched once and never polled — unlike the agent list, nothing here moves on its own.
 */
export function useInstructionBundles(enabled = true) {
  return useQuery({
    queryKey: agentKeys.bundles,
    queryFn: () => apiGet<InstructionBundleDto[]>('/agents/bundles'),
    staleTime: Infinity,
    enabled,
  })
}

/**
 * The agent list. CARD-2932: stopped task workers (the per-task "task-…" pool delegates, thousands of them) stay behind a
 * click: by default the list leaves them out, and `includeStoppedWorkers` loads every agent.
 */
/**
 * CARD-2933: the agent lists' polls. The light list (no stopped workers) polls every 10 s whatever the connection: some
 * paths that change an agent send no event. The full list, opened on request, keeps the slower safety net by SignalR state.
 */
export const AGENT_LIST_POLL_MS = { light: 10_000, connected: 60_000, disconnected: 30_000 } as const

/** CARD-2933 review: a list read still running after this is aborted, so a hung request never holds the queued refresh. */
export const AGENT_LIST_TIMEOUT_MS = 20_000

export function useAgentList(options: { includeStoppedWorkers?: boolean } = {}) {
  const includeStoppedWorkers = options.includeStoppedWorkers ?? false
  const connected = useConnectionStore((s) => s.status === 'connected')
  return useQuery({
    queryKey: includeStoppedWorkers ? agentKeys.allWithStoppedWorkers : agentKeys.all,
    queryFn: async ({ signal }) => {
      const controller = new AbortController()
      const abort = () => controller.abort(signal.reason)
      signal.addEventListener('abort', abort, { once: true })
      const timeout = setTimeout(() => {
        controller.abort(new DOMException('Agent list request timed out', 'TimeoutError'))
      }, AGENT_LIST_TIMEOUT_MS)
      try {
        return await apiGet<AgentSummaryDto[]>(includeStoppedWorkers ? '/agents?includeArchived=true' : '/agents?hideStoppedWorkers=true', controller.signal)
      } finally {
        clearTimeout(timeout)
        signal.removeEventListener('abort', abort)
      }
    },
    // CARD-2933: SessionWorkingChanged (turn start and end), SessionFinished, AgentChanged and a return to connected
    // refresh these lists (useSignalRInvalidation, one running read plus one follow-up); the polls cover the rest.
    refetchInterval: !includeStoppedWorkers
      ? AGENT_LIST_POLL_MS.light
      : connected ? AGENT_LIST_POLL_MS.connected : AGENT_LIST_POLL_MS.disconnected,
    // A timed-out read is not retried: the queued refresh or the next poll reads again.
    retry: false,
    // A second observer mounting (Home mounts the cockpit once the list is in) reuses the answer instead of fetching again
    // at once; a little under the poll so the poll itself still fetches.
    staleTime: 4_000,
  })
}

export function useAgent(id: string | null) {
  return useQuery({
    queryKey: id ? agentKeys.detail(id) : ['agents', 'detail', 'missing'],
    queryFn: () => {
      if (!id) {
        throw new Error('Agent id is required')
      }
      return apiGet<AgentDetailDto>(`/agents/${id}`)
    },
    enabled: !!id,
    // Same reasoning as useAgentList — the detail header renders the Working spinner too.
    refetchInterval: 5000,
  })
}

export function useCreateAgent() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (request: CreateAgentRequest) => apiPost<AgentDetailDto>('/agents', request),
    onSuccess: (agent) => {
      queryClient.invalidateQueries({ queryKey: agentKeys.all })
      queryClient.setQueryData(agentKeys.detail(agent.id), agent)
      // Creating an agent can create a board and project, so refresh boards.
      queryClient.invalidateQueries({ queryKey: boardKeys.all })
      queryClient.invalidateQueries({ queryKey: boardKeys.allDetails })
    },
  })
}

export function useUpdateAgent(id: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (request: UpdateAgentRequest) => apiPatch<AgentDetailDto>(`/agents/${id}`, request),
    onSuccess: (agent) => {
      queryClient.setQueryData(agentKeys.detail(id), agent)
      queryClient.invalidateQueries({ queryKey: agentKeys.all })
    },
  })
}

export function useDeleteAgent() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (id: string) => apiDelete(`/agents/${id}`),
    onSuccess: (_data, id) => {
      queryClient.removeQueries({ queryKey: agentKeys.detail(id) })
      queryClient.invalidateQueries({ queryKey: agentKeys.all })
      // A deleted agent releases its cards, so refresh boards too.
      queryClient.invalidateQueries({ queryKey: boardKeys.all })
      queryClient.invalidateQueries({ queryKey: boardKeys.allDetails })
    },
  })
}

export function useStartAgent(agentId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (request: StartAgentRequest = {}) => apiPost<AgentDetailDto>(`/agents/${agentId}/start`, request),
    onSuccess: (agent) => {
      queryClient.setQueryData(agentKeys.detail(agentId), agent)
      queryClient.invalidateQueries({ queryKey: agentKeys.all })
      queryClient.invalidateQueries({ queryKey: ['agents', 'sessions', agentId] })
      queryClient.invalidateQueries({ queryKey: ['attention'] })
      // Starting boots a session and may move a card into an active column.
      queryClient.invalidateQueries({ queryKey: boardKeys.allDetails })
    },
  })
}

export function useAttachHerdrPane(agentId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (request: { paneId: string }) =>
      apiPost<AgentDetailDto>(`/agents/${agentId}/attach-herdr`, request),
    onSuccess: (agent) => {
      queryClient.setQueryData(agentKeys.detail(agentId), agent)
      queryClient.invalidateQueries({ queryKey: agentKeys.all })
      queryClient.invalidateQueries({ queryKey: boardKeys.allDetails })
    },
  })
}

export interface EnsureWorkingDirectoryResultDto {
  agentId: string
  workingDirectory: string
}

/** CARD-0214. Creates the agent's configured working directory (readiness create-directory fix). */
export function useEnsureAgentWorkingDirectory() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (agentId: string) =>
      apiPost<EnsureWorkingDirectoryResultDto>(`/agents/${agentId}/ensure-directory`, {}),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: agentKeys.all })
      // Readiness keys are `['projects', …, 'readiness']` — prefix-invalidating the list
      // is what makes the readiness panel re-evaluate after mkdir.
      queryClient.invalidateQueries({ queryKey: ['projects'] })
    },
  })
}

export interface RefreshPolicyRequest {
  force?: boolean
}

export interface RefreshPolicyResultDto {
  refreshed: boolean
  notified: boolean
  agent: AgentDetailDto
}

export function useRefreshAgentPolicy(agentId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (request: RefreshPolicyRequest = {}) =>
      apiPost<RefreshPolicyResultDto>(`/agents/${agentId}/refresh-policy`, request),
    onSuccess: (result) => {
      queryClient.setQueryData(agentKeys.detail(agentId), result.agent)
      queryClient.invalidateQueries({ queryKey: agentKeys.all })
      queryClient.invalidateQueries({ queryKey: agentKeys.incidents(agentId) })
    },
  })
}

export function useStopAgent(agentId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: () => apiPost<AgentDetailDto>(`/agents/${agentId}/stop`, {}),
    onSuccess: (agent) => {
      queryClient.setQueryData(agentKeys.detail(agentId), agent)
      queryClient.invalidateQueries({ queryKey: agentKeys.all })
      queryClient.invalidateQueries({ queryKey: boardKeys.allDetails })
    },
  })
}

export function useDraftAgent() {
  return useMutation({
    mutationFn: (request: DraftAgentRequest) => apiPost<DraftAgentResponse>('/agents/draft', request),
  })
}

export function useAssignAgentCard(agentId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (request: AssignAgentCardRequest) => apiPost<AgentDetailDto>(`/agents/${agentId}/queue`, request),
    onSuccess: (agent) => {
      queryClient.setQueryData(agentKeys.detail(agentId), agent)
      queryClient.invalidateQueries({ queryKey: agentKeys.all })
      queryClient.invalidateQueries({ queryKey: agentKeys.queue(agentId) })
      queryClient.invalidateQueries({ queryKey: boardKeys.all })
      queryClient.invalidateQueries({ queryKey: boardKeys.allDetails })
      for (const boardId of new Set(agent.queue.map((card) => card.boardId))) {
        queryClient.invalidateQueries({ queryKey: boardKeys.detail(boardId) })
      }
    },
  })
}

export interface StandingSessionHistoryItem {
  id: string
  createdAt: string
  endedAt: string | null
  kind: string
  cwd: string
  status: string
  ownershipEvidence: string
  eligible: boolean
  refusalCode: string | null
}

export function useStandingSessionHistory(agentId: string, enabled: boolean, before?: string) {
  return useQuery({
    queryKey: ['agents', 'sessions', agentId, before],
    queryFn: () => apiGet<{ items: StandingSessionHistoryItem[]; nextBefore: string | null }>(
      `/agents/${agentId}/sessions?take=25${before ? `&before=${before}` : ''}`),
    enabled,
  })
}

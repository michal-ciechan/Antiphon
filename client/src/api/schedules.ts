import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiDelete, apiGet, apiPatch, apiPost } from './client'
import type { CardStatus } from './boards'

/**
 * Delegate (GitHub #98): each fire creates an agent task. ReviewRun (GitHub #69): each fire starts a review run.
 * Command (GitHub #257): each fire runs a command the repo declares in .antiphon/commands.yaml.
 */
export type ScheduleKind = 'Prompt' | 'Card' | 'Delegate' | 'ReviewRun' | 'Command'
/** Event (GitHub #185): an event arms the schedule instead of a clock. */
export type ScheduleRepeat = 'Once' | 'Interval' | 'Daily' | 'Event'
/** GitHub #185: what an event schedule waits for. */
export type ScheduleTriggerEvent =
  | 'CardStatusChanged'
  | 'TaskFinished'
  | 'TaskFailed'
  | 'ReviewRunFinished'
  | 'ReviewGateOpened'
  | 'AskAnswered'
  | 'AskExpired'
  | 'PrPushed'
export type ScheduleCreatorKind = 'Unknown' | 'Person' | 'Task' | 'ByoaKey'
export type ScheduleCreatorEndPolicy = 'Disable' | 'HandOver'
export type ScheduleStart = 'None' | 'Release' | 'Spawn'
export type ScheduleWhenTargetDown = 'Queue' | 'Skip'
export type ScheduleFireOutcome =
  | 'Claimed'
  | 'Delivered'
  | 'Enqueued'
  | 'QueuedForRelaunch'
  | 'SkippedNoSession'
  | 'SkippedLate'
  | 'SkippedTargetGone'
  | 'Moved'
  | 'Released'
  | 'Spawned'
  | 'Refused'
  | 'Failed'
  | 'Delegated'
  | 'SkippedPreviousOpen'
  | 'ReviewStarted'
  | 'SkippedActive'
  | 'CommandRunning'
  | 'CommandOk'
  | 'CommandChanged'
  | 'CommandFailed'

/** GitHub #257: a Command schedule's request: a declared command's name, never command text. */
export interface ScheduledCommandRequest {
  repo: string
  command: string
  /** "server", "any", or a runner id */
  runner?: string
  host?: 'GitHub' | 'Local'
  allowOverlap?: boolean
}

/** GitHub #257: how a Command fire's run ended. */
export interface ScheduleCommandRunDto {
  where: string
  verdict: 'ok' | 'changed' | 'failed'
  exitCode: number | null
  timedOut: boolean
  error: string | null
  durationMs: number
  display: string | null
  logTail: string
  lastLine: string | null
  status: string | null
  summary: string | null
  links: string[]
}

export interface ScheduleFireDto {
  id: string
  fireNumber: number
  dueAt: string
  claimedAt: string
  completedAt: string | null
  outcome: ScheduleFireOutcome
  detail: string | null
  queuedMessageId: string | null
  spawnedSessionId: string | null
  manual: boolean
  /** Delegate kind: the agent task this fire created */
  createdTaskId?: string | null
  /** ReviewRun kind: the review run this fire started */
  createdReviewRunId?: string | null
  /** GitHub #185: the event that armed an event fire (kind, subject and fields) */
  event?: Record<string, string | null> | null
  /** GitHub #257: Command kind: the default branch head the command was read and run at */
  commandSha?: string | null
  commandRun?: ScheduleCommandRunDto | null
  seenAt?: string | null
  seenBy?: string | null
}

export interface ScheduleDto {
  id: string
  name: string
  kind: ScheduleKind
  repeat: ScheduleRepeat
  repeatDescription: string
  timeZoneId: string
  nextFireAt: string | null
  nextFireAtLocal: string | null
  enabled: boolean
  missedGraceMinutes: number | null
  fireCount: number
  lastFiredAt: string | null
  lastOutcome: ScheduleFireOutcome | null
  lastOutcomeDetail: string | null
  createdBy: string | null
  createdAt: string
  updatedAt: string
  concurrencyToken: string
  agentId: string | null
  agentName: string | null
  agentSlug: string | null
  promptText: string | null
  whenTargetDown: ScheduleWhenTargetDown
  cardId: string | null
  cardIdentifier: string | null
  targetStatus: CardStatus | null
  start: ScheduleStart
  spendAcceptedAt: string | null
  spendAcceptedBy: string | null
  fireAt: string | null
  everyMinutes: number | null
  anchorAt: string | null
  atLocal: string | null
  daysOfWeek: number
  fires?: ScheduleFireDto[] | null
  /** Delegate kind: the task request each fire sends (the POST /api/agent-tasks shape) */
  delegate?: Record<string, unknown> | null
  /** ReviewRun kind: the review run each fire starts */
  reviewRun?: Record<string, unknown> | null
  /** Command kind (GitHub #257): the declared command each fire runs */
  command?: ScheduledCommandRequest | null
  skipIfPreviousOpen?: boolean
  // GitHub #185
  waitForIdle?: boolean
  skipIfActive?: boolean
  triggerEvent?: ScheduleTriggerEvent | null
  triggerSubject?: string | null
  triggerFilter?: string | null
  triggerOnce?: boolean
  creatorKind?: ScheduleCreatorKind
  creatorLogin?: string | null
  creatorTaskId?: string | null
  creatorSessionId?: string | null
  creatorAgentId?: string | null
  creatorByoaKeyId?: string | null
  onCreatorEnd?: ScheduleCreatorEndPolicy
  creatorEndedAt?: string | null
  /** "disabled: ..." or "handed over to ...": what happened when the creating task or key ended */
  creatorEndNote?: string | null
  agentOwnerLogin?: string | null
  boardId?: string | null
}

export interface ScheduleListDto {
  schedules: ScheduleDto[]
}

/** GitHub #185: one entry of GET /api/schedules/triggers. */
export interface ScheduleTriggerInfo {
  event: ScheduleTriggerEvent
  description: string
  subject: string
  filter: string | null
  fields: string[]
  live: boolean
}

export interface SchedulePreviewDto {
  nextOccurrences: { utc: string; local: string }[]
  target: Record<string, unknown>
  effect: string
  spend: string
  warnings: string[]
  willStartSession?: boolean
  willMove?: string | null
}

export interface ScheduleFilters {
  agentId?: string
  cardId?: string
  boardId?: string
  owner?: string
  kind?: ScheduleKind
  enabled?: boolean
}

/** GitHub #185: the fields PATCH /api/schedules/{id} takes (only the given ones change). */
export interface PatchScheduleRequest {
  concurrencyToken: string
  name?: string
  enabled?: boolean
  promptText?: string
  repeat?: ScheduleRepeat
  fireAt?: string
  inMinutes?: number
  everyMinutes?: number
  atLocal?: string
  daysOfWeek?: number
  whenTargetDown?: ScheduleWhenTargetDown
  delegate?: Record<string, unknown>
  reviewRun?: Record<string, unknown>
  command?: ScheduledCommandRequest
  skipIfPreviousOpen?: boolean
  waitForIdle?: boolean
  skipIfActive?: boolean
  triggerEvent?: ScheduleTriggerEvent
  triggerSubject?: string
  triggerFilter?: string
  triggerOnce?: boolean
  onCreatorEnd?: ScheduleCreatorEndPolicy
  acceptSpend?: boolean
}

export interface CreateScheduleRequest {
  name: string
  kind?: ScheduleKind
  repeat?: ScheduleRepeat
  timeZoneId?: string
  agent?: string
  promptText?: string
  whenTargetDown?: ScheduleWhenTargetDown
  fireAt?: string
  everyMinutes?: number
  atLocal?: string
  daysOfWeek?: number
  createdBy?: string
  cardId?: string
  targetStatus?: CardStatus
  start?: ScheduleStart
  acceptSpend?: boolean
  delegate?: Record<string, unknown>
  reviewRun?: Record<string, unknown>
  command?: ScheduledCommandRequest
  skipIfPreviousOpen?: boolean
  // GitHub #185
  inMinutes?: number
  waitForIdle?: boolean
  skipIfActive?: boolean
  triggerEvent?: ScheduleTriggerEvent
  triggerSubject?: string
  triggerFilter?: string
  triggerOnce?: boolean
  onCreatorEnd?: ScheduleCreatorEndPolicy
}

export const scheduleKeys = {
  all: ['schedules'] as const,
  agent: (agentId: string) => ['schedules', 'agent', agentId] as const,
  card: (cardId: string) => ['schedules', 'card', cardId] as const,
  detail: (id: string) => ['schedules', 'detail', id] as const,
  filtered: (filters: ScheduleFilters) => ['schedules', 'list', filters] as const,
  triggers: ['schedules', 'triggers'] as const,
}

/** GitHub #185: the query string for GET /api/schedules. */
export function scheduleListPath(filters: ScheduleFilters): string {
  const query = new URLSearchParams()
  if (filters.agentId) query.set('agentId', filters.agentId)
  if (filters.cardId) query.set('cardId', filters.cardId)
  if (filters.boardId) query.set('boardId', filters.boardId)
  if (filters.owner) query.set('owner', filters.owner)
  if (filters.kind) query.set('kind', filters.kind)
  if (filters.enabled !== undefined) query.set('enabled', String(filters.enabled))
  const text = query.toString()
  return text ? `/schedules?${text}` : '/schedules'
}

/** GitHub #185: every schedule the caller may see, filtered (the Schedules page). */
export function useSchedules(filters: ScheduleFilters) {
  return useQuery({
    queryKey: scheduleKeys.filtered(filters),
    queryFn: () => apiGet<ScheduleListDto>(scheduleListPath(filters)),
  })
}

/** GitHub #185: one schedule with its last fires (history, misfires and refusals). */
export function useScheduleDetail(id: string | undefined) {
  return useQuery({
    queryKey: id ? scheduleKeys.detail(id) : scheduleKeys.all,
    queryFn: () => apiGet<ScheduleDto>(`/schedules/${id}`),
    enabled: Boolean(id),
  })
}

/** GitHub #185: the events a schedule can wait for. */
export function useScheduleTriggers() {
  return useQuery({
    queryKey: scheduleKeys.triggers,
    queryFn: () => apiGet<{ triggers: ScheduleTriggerInfo[] }>('/schedules/triggers'),
    staleTime: 60 * 60 * 1000,
  })
}

/** GitHub #185: preview a schedule before creating it (next fires, target, effect, spend). */
export function usePreviewSchedule() {
  return useMutation({
    mutationFn: (body: CreateScheduleRequest) => apiPost<SchedulePreviewDto>('/schedules/preview', body),
  })
}

/** GitHub #185: edit any field of a schedule. */
export function useEditSchedule() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ id, body }: { id: string; body: PatchScheduleRequest }) => apiPatch<ScheduleDto>(`/schedules/${id}`, body),
    onSuccess: () => void queryClient.invalidateQueries({ queryKey: scheduleKeys.all }),
  })
}

export function useAgentSchedules(agentId: string | undefined, enabled = true) {
  return useQuery({
    queryKey: agentId ? scheduleKeys.agent(agentId) : scheduleKeys.all,
    queryFn: () => apiGet<ScheduleListDto>(`/schedules?agentId=${agentId}`),
    enabled: Boolean(agentId) && enabled,
  })
}

export function useCardSchedules(cardId: string | undefined, enabled = true) {
  return useQuery({
    queryKey: cardId ? scheduleKeys.card(cardId) : scheduleKeys.all,
    queryFn: () => apiGet<ScheduleListDto>(`/schedules?cardId=${cardId}`),
    enabled: Boolean(cardId) && enabled,
  })
}

export function useCreateSchedule(agentId?: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (body: CreateScheduleRequest) => apiPost<ScheduleDto>('/schedules', body),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: scheduleKeys.all })
      if (agentId) void queryClient.invalidateQueries({ queryKey: scheduleKeys.agent(agentId) })
    },
  })
}

export function usePatchSchedule(agentId?: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ id, body }: { id: string; body: { concurrencyToken: string; enabled?: boolean } }) =>
      apiPatch<ScheduleDto>(`/schedules/${id}`, body),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: scheduleKeys.all })
      if (agentId) void queryClient.invalidateQueries({ queryKey: scheduleKeys.agent(agentId) })
    },
  })
}

export function useDeleteSchedule(agentId?: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (id: string) => apiDelete(`/schedules/${id}`),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: scheduleKeys.all })
      if (agentId) void queryClient.invalidateQueries({ queryKey: scheduleKeys.agent(agentId) })
    },
  })
}

export function useFireScheduleNow(agentId?: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (id: string) => apiPost<void>(`/schedules/${id}/fire-now`, {}),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: scheduleKeys.all })
      if (agentId) void queryClient.invalidateQueries({ queryKey: scheduleKeys.agent(agentId) })
    },
  })
}

/** GitHub #257: "Got it" on a changed or failed Command run: its Needs me item clears. */
export function useMarkFireSeen() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ id, fireNumber }: { id: string; fireNumber: number }) => apiPost<void>(`/schedules/${id}/fires/${fireNumber}/seen`, {}),
    onSuccess: (_, { id }) => {
      void queryClient.invalidateQueries({ queryKey: scheduleKeys.detail(id) })
      void queryClient.invalidateQueries({ queryKey: ['team-home'] })
    },
  })
}

export function spendModeInWords(schedule: ScheduleDto): string {
  const when = formatNextLocal(schedule)
  if (schedule.kind !== 'Card') {
    return when ? `next fire ${when}` : 'no next fire'
  }
  if (schedule.start === 'None') {
    return when
      ? `bookkeeping move on ${when} — will not start a session`
      : 'bookkeeping move — will not start a session'
  }
  if (schedule.start === 'Release') {
    return when
      ? `will start a session on ${when} (orchestrator, under cap)`
      : 'will start a session (orchestrator, under cap)'
  }
  return when
    ? `will start a session on ${when} (immediate, bypassing caps)`
    : 'will start a session (immediate, bypassing caps)'
}

export function formatNextLocal(schedule: ScheduleDto): string | null {
  if (!schedule.nextFireAtLocal && !schedule.nextFireAt) return null
  const raw = schedule.nextFireAtLocal ?? schedule.nextFireAt
  if (!raw) return null
  const date = new Date(raw)
  if (Number.isNaN(date.getTime())) return raw
  return date.toLocaleString(undefined, {
    weekday: 'short',
    hour: '2-digit',
    minute: '2-digit',
    timeZoneName: 'short',
  })
}

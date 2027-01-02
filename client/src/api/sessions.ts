import type { OpenTelemetryDocument } from '@evilmartians/agent-prism-types'
import { keepPreviousData, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { boardKeys } from './boards'
import { apiDelete, apiGet, apiPost } from './client'

export interface AgentSessionBufferDto {
  sessionId: string
  buffer: string
  lastSequence: number
}

export type TranscriptKind =
  | 'UserPrompt'
  | 'QueuedUserPrompt'
  | 'QueueEnqueue'
  | 'QueueDequeue'
  | 'QueueRemove'
  | 'AssistantText'
  | 'Thinking'
  | 'ToolCall'
  | 'ToolResult'
  | 'TurnTitle'
  | 'TurnEnd'
  | 'CompactBoundary'

export interface TranscriptEntryDto {
  sequence: number
  kind: TranscriptKind | string
  uuid: string | null
  parentUuid: string | null
  timestamp: string | null
  role: string | null
  text: string | null
  toolName: string | null
  toolInput: string | null
  toolUseId: string | null
  toolIsError: boolean | null
  stopReason: string | null
  /**
   * API-call attribution (assistant entries only): entries of one API call share apiCallId and
   * repeat IDENTICAL usage numbers — group by apiCallId and count usage once per call.
   */
  apiCallId?: string | null
  inputTokens?: number | null
  outputTokens?: number | null
  cacheReadTokens?: number | null
  cacheCreationTokens?: number | null
}

export interface SessionTranscriptDto {
  sessionId: string
  entries: TranscriptEntryDto[]
  lastSequence: number
  /** Only in the answer to getNewestTranscript: there are lines before the first of these. */
  hasEarlier?: boolean
}

/** Live SignalR `SessionTranscript` payload — a transcript entry plus its session id. */
export interface SessionTranscriptPayload extends TranscriptEntryDto {
  sessionId: string
}

export async function getSessionTranscript(sessionId: string, since = 0) {
  return apiGet<SessionTranscriptDto>(`/sessions/${sessionId}/transcript?since=${since}`)
}

/** The newest `last` lines (at most 5,000), or the newest of those before the line `before`. */
export async function getNewestTranscript(sessionId: string, last: number, before?: number) {
  return apiGet<SessionTranscriptDto>(`/sessions/${sessionId}/transcript?last=${last}${before === undefined ? '' : `&before=${before}`}`)
}

/**
 * The whole transcript, asking only for what came after `known`. When the server's numbers are lower than ours, its retention
 * removed the conversation and the session began to count again, so everything is read anew. Gives `known` itself when nothing is new.
 */
export async function getSessionTranscriptFrom(sessionId: string, known?: SessionTranscriptDto): Promise<SessionTranscriptDto> {
  if (!known) return getSessionTranscript(sessionId)
  const newer = await getSessionTranscript(sessionId, known.lastSequence)
  if (newer.lastSequence < known.lastSequence) return getSessionTranscript(sessionId)
  return newer.entries.length ? { ...newer, entries: [...known.entries, ...newer.entries] } : known
}

export type MessageSendMode = 'Now' | 'WhenIdle'

export interface QueuedMessageDto {
  id: string
  sequence: number
  body: string
  status: string
  /** Sent with a charged attempt and no delivery verdict. Only an operator may abandon it. */
  deliveryUnconfirmed?: boolean
  lastDeliveryStartedAt?: string | null
  createdAt: string
  /** The attempts charged to it (CARD-0055). Not how often it was typed: parking may fill the count up. */
  deliveryAttempts: number
  /** Who enqueued it: `Ui`, `Channel`, `Check`, `Delegation`… */
  origin: string
  /**
   * Pending AND out of delivery attempts. Parking is not a status — a parked message looks exactly
   * like a pending one on `status` — so this flag is the ONLY thing that tells a human nothing
   * automatic will ever type it again. The server computes it against the same setting the
   * attention projection reads, so the queue and that view cannot disagree.
   */
  parked: boolean
  /**
   * Why it is parked and what a person can do now, as one or two sentences for the reader (CARD-2837). Null unless `parked`,
   * and absent from an older server.
   */
  parkedText?: string | null
  /** Present on scheduled rows — the queue badge text (CARD-0057). */
  noteHeader?: string | null
  /** CARD-0514: this row is held because a remote-control menu is open. */
  modalBlocked?: boolean
  /** Current withhold text when automated delivery is held. */
  withholdReason?: string | null
}

/** CARD-0180 S3: how a Mode:Now delivery was confirmed. */
export interface DeliveryReceiptDto {
  verdict: string
  confirmedBy: 'transcript' | 'screen' | 'none' | string
  degraded: boolean
  reason: string | null
  at: string
}

/** Pending messages for a session, plus whether the agent is currently working. */
export interface SessionQueueDto {
  sessionId: string
  messages: QueuedMessageDto[]
  working: boolean
  /** Populated only on the Mode:Now response. */
  lastDelivery?: DeliveryReceiptDto | null
  /** CARD-0514: an open remote-control menu is withholding automated delivery. */
  modalBlocked?: boolean
  modalBlockedReason?: string | null
  since?: number
  nextSince?: number
  truncated?: boolean
}

/** Global SignalR `SessionFinished` payload — broadcast when an agent finishes with an empty queue. */
export interface SessionFinishedPayload {
  sessionId: string
  cardId: string | null
  boardId: string | null
  agentId: string | null
  label: string
}

export async function getSessionQueue(sessionId: string, since = 0) {
  const page = since > 0 ? `?since=${since}` : ''
  return apiGet<SessionQueueDto>(`/sessions/${sessionId}/messages${page}`)
}

export interface PendingNoteDto {
  id: string
  sequence: number
  body: string
  createdAt: string
  deliveryAttempts: number
  origin: string
  noteHeader?: string | null
  withholdReason?: string | null
  withholdCount?: number
  firstWithheldAt?: string | null
  lastWithheldAt?: string | null
  lastWithholdReason?: string | null
}

/** Read-only page of pending notes. `since` is an exclusive sequence cursor. */
export interface PendingNotePageDto {
  sessionId: string
  since: number
  nextSince: number
  modalBlocked: boolean
  withholdReason?: string | null
  notes: PendingNoteDto[]
}

export async function getPendingNotes(sessionId: string, since = 0, limit = 50) {
  return apiGet<PendingNotePageDto>(
    `/sessions/${sessionId}/pending-notes?since=${since}&limit=${limit}`)
}

/** A slash-command/skill suggestion for the composer's `/` autocomplete. */
export interface SlashCommandDto {
  name: string
  description: string
  source: string
  scope: string
}

export async function getSessionCommands(sessionId: string) {
  return apiGet<SlashCommandDto[]>(`/sessions/${sessionId}/commands`)
}

/**
 * Available slash-commands + skills for a session's `/` autocomplete. `staleTime` matches the
 * server's catalog cache (~10s) so typing doesn't re-fetch; only enabled once the user types `/`.
 */
export function useSessionCommands(sessionId: string, enabled: boolean) {
  return useQuery({
    queryKey: ['session', sessionId, 'commands'],
    queryFn: () => getSessionCommands(sessionId),
    enabled,
    staleTime: 10_000,
    gcTime: 60_000,
  })
}

/**
 * GitHub #147: one session's stored transcript rows as an OTLP trace (`GET /api/sessions/{id}/transcript/trace`, trace
 * id = session id). `content=true` adds the redacted, capped text. OTLP cannot show open spans, so the live tail stays
 * on SignalR; this is a snapshot, refetched on demand.
 */
export async function getSessionTranscriptTrace(sessionId: string, content: boolean) {
  const params = new URLSearchParams({ format: 'otlp' })
  if (content) params.set('content', 'true')
  return apiGet<OpenTelemetryDocument>(`/sessions/${encodeURIComponent(sessionId)}/transcript/trace?${params.toString()}`)
}

export const sessionTraceKeys = {
  trace: (sessionId: string, content: boolean) => ['session', sessionId, 'transcriptTrace', content] as const,
}

export function useSessionTranscriptTrace(sessionId: string, content: boolean, enabled: boolean) {
  return useQuery({
    queryKey: sessionTraceKeys.trace(sessionId, content),
    queryFn: () => getSessionTranscriptTrace(sessionId, content),
    enabled: enabled && !!sessionId,
    placeholderData: keepPreviousData,
  })
}

export async function enqueueSessionMessage(sessionId: string, body: string, mode: MessageSendMode) {
  return apiPost<SessionQueueDto>(`/sessions/${sessionId}/messages`, { body, mode })
}

export async function cancelQueuedMessage(sessionId: string, messageId: string) {
  return apiDelete<SessionQueueDto>(`/sessions/${sessionId}/messages/${messageId}`)
}

export interface AbandonQueuedMessageResult {
  sessionId: string
  messageId: string
  status: 'Canceled'
  canceledAt: string
  warning: string
}

export async function abandonQueuedMessage(sessionId: string, messageId: string, reason: string, operatorToken: string) {
  return apiPost<AbandonQueuedMessageResult>(`/sessions/${sessionId}/messages/${messageId}/abandon`,
    { reason }, { 'X-Antiphon-Operator-Token': operatorToken })
}

export async function sendQueuedMessageNow(sessionId: string, messageId: string) {
  return apiPost<SessionQueueDto>(`/sessions/${sessionId}/messages/${messageId}/send-now`, {})
}

export interface AgentSessionResumeResult {
  sessionId: string
  cardId: string
}

export type AgentSessionResumeMode = 'Resume' | 'Continue' | 'New'

export async function getSessionBuffer(sessionId: string) {
  return apiGet<AgentSessionBufferDto>(`/sessions/${sessionId}/buffer`)
}

export async function sendSessionInput(sessionId: string, input: string) {
  return apiPost<void>(`/sessions/${sessionId}/input`, { input })
}

export async function resizeSession(sessionId: string, cols: number, rows: number) {
  return apiPost<void>(`/sessions/${sessionId}/resize`, { cols, rows })
}

export async function resumeSession(sessionId: string, mode: AgentSessionResumeMode = 'Resume') {
  return apiPost<AgentSessionResumeResult>(`/sessions/${sessionId}/resume`, { mode })
}

export async function stopSession(sessionId: string) {
  return apiPost<void>(`/sessions/${sessionId}/kill`, {})
}

export function useResumeSession(boardId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ sessionId, mode = 'Resume' }: { sessionId: string; mode?: AgentSessionResumeMode }) =>
      resumeSession(sessionId, mode),
    onSettled: () => {
      queryClient.invalidateQueries({ queryKey: boardKeys.detail(boardId) })
      queryClient.invalidateQueries({ queryKey: boardKeys.allDetails })
    },
  })
}

export function useStopSession(boardId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: stopSession,
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: boardKeys.detail(boardId) })
      queryClient.invalidateQueries({ queryKey: boardKeys.allDetails })
    },
  })
}

import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiDelete, apiGet, apiPost, apiPut } from './client'

// GitHub #183: asks, the actionable updates out of Antiphon (docs/features/015-actionable-asks/design.md).

export type AskState = 'Open' | 'Answered' | 'Expired' | 'Cancelled'

export interface AskActionDto {
  id: string
  label: string
  command: string
  style: string
  needsReason: boolean
  confirm: boolean
  answers: boolean
  uiOnly: boolean
  description: string | null
}

export interface AskThreadEntryDto {
  seq: number
  at: string
  author: string
  channel: string
  kind: 'action' | 'refusal' | 'prompt' | 'reply' | 'note' | string
  text: string
  actionId: string | null
  pending: boolean
}

export interface AskDto {
  id: string
  version: number
  kind: string
  subject: { kind: string; id: string; link: string | null }
  title: string
  body: string
  actions: AskActionDto[]
  allowsPrompt: boolean
  recipients: { login: string; reason: string }[]
  state: AskState
  answeredBy: string | null
  answeredAt: string | null
  answerActionId: string | null
  answerText: string | null
  expiresAt: string | null
  escalation: string
  deferredUntil: string | null
  closedReason: string | null
  createdAt: string
  updatedAt: string
  canAct: boolean
  thread: AskThreadEntryDto[]
}

export interface AskActResultDto {
  applied: boolean
  reply: string
  ask: AskDto
}

export interface InboxItemDto {
  id: string
  kind: string
  title: string
  body: string | null
  link: string | null
  cardId: string | null
  sourceId: string | null
  createdAt: string
  readAt: string | null
}

export type AskListState = 'open' | 'history'

const keys = {
  all: ['asks'] as const,
  list: (state: AskListState) => ['asks', 'list', state] as const,
  one: (id: string) => ['asks', 'one', id] as const,
}

export function useAsks(state: AskListState) {
  return useQuery({ queryKey: keys.list(state), queryFn: () => apiGet<AskDto[]>(`/asks?state=${state}`), staleTime: 5_000, refetchInterval: 30_000 })
}

export function useAsk(id: string | null) {
  return useQuery({ queryKey: keys.one(id ?? ''), queryFn: () => apiGet<AskDto>(`/asks/${id}`), enabled: id !== null, staleTime: 2_000 })
}

/** GitHub #183 phase 2: a chat account (Slack, Telegram) linked to the viewer; `enabled` is whether asks are delivered to it. */
export interface ChatLinkDto {
  id: string
  provider: string
  workspace: string
  providerUserId: string
  displayName: string | null
  conversationId: string
  enabled: boolean
  createdAt: string
  revokedAt: string | null
  revokedBy: string | null
}

export interface ChatLinkCodeDto {
  code: string
  expiresAt: string
  instructions: string
}

const linkKeys = ['asks', 'links'] as const

export function useChatLinks() {
  return useQuery({ queryKey: linkKeys, queryFn: () => apiGet<ChatLinkDto[]>('/asks/links'), staleTime: 10_000 })
}

/** A one-time code to send as `/link <code>` from the chat account; shown once. */
export function useCreateChatLinkCode() {
  return useMutation({ mutationFn: () => apiPost<ChatLinkCodeDto>('/asks/links/code', {}) })
}

export function useSetChatLinkEnabled() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ id, enabled }: { id: string; enabled: boolean }) => apiPut<ChatLinkDto>(`/asks/links/${id}`, { enabled }),
    onSettled: () => void queryClient.invalidateQueries({ queryKey: linkKeys }),
  })
}

export function useRevokeChatLink() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (id: string) => apiDelete(`/asks/links/${id}`),
    onSettled: () => void queryClient.invalidateQueries({ queryKey: linkKeys }),
  })
}

/** GitHub #183 phase 3: the viewer's ask preferences; `findingAsks` is whether findings on their pull requests reach them as asks. */
export interface AskPreferencesDto {
  findingAsks: boolean
  findingMinSeverity: string
  findingMaxPerRound: number
  /** GitHub #183 phase 4: quiet hours (`22:00-07:00`) in `timeZone`; low-urgency asks wait and come with a digest. */
  quietHours?: string | null
  timeZone?: string | null
  digestMinutes?: number
  lastDigestAt?: string | null
  immediateKinds?: string[]
  /** GitHub #183 grill Q5: `each` (one message per finding) or `digest` (listed in a digest only). */
  findingDelivery?: FindingDelivery
  /** The person's own minimum severity and per-round cap; null means the defaults apply. */
  ownFindingMinSeverity?: string | null
  ownFindingMaxPerRound?: number | null
  defaultFindingMinSeverity?: string
  defaultFindingMaxPerRound?: number
  /** GitHub #284: the personal review chaser (a scheduled list of the PRs the person must act on); false opted out. */
  chasers?: boolean
  /** GitHub #298: the personal review stats digest: true opted in, false opted out, null follows the instance (opt-in by default). */
  statsDigests?: boolean | null
}

export type FindingDelivery = 'each' | 'digest'

export interface AskPreferencesUpdate {
  findingAsks?: boolean
  quietHours?: string
  timeZone?: string
  digestMinutes?: number
  findingDelivery?: FindingDelivery
  /** 1 to 50; 0 goes back to the default. */
  findingMaxPerRound?: number
  /** Nit, Minor, Major or Blocker; empty goes back to the default. */
  findingMinSeverity?: string
  /** GitHub #284: get (true) or opt out of (false) the personal review chaser. */
  chasers?: boolean
  /** GitHub #298: opt in to (true) or out of (false) the personal review stats digest. */
  statsDigests?: boolean
}

const preferenceKeys = ['asks', 'preferences'] as const

export function useAskPreferences() {
  return useQuery({ queryKey: preferenceKeys, queryFn: () => apiGet<AskPreferencesDto>('/asks/preferences'), staleTime: 10_000 })
}

export function useSetAskPreferences() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (body: AskPreferencesUpdate) =>
      apiPut<AskPreferencesDto>('/asks/preferences', body),
    onSuccess: (result) => queryClient.setQueryData(preferenceKeys, result),
    onSettled: () => void queryClient.invalidateQueries({ queryKey: preferenceKeys }),
  })
}

export function useInbox() {
  return useQuery({ queryKey: ['inbox'], queryFn: () => apiGet<InboxItemDto[]>('/inbox?limit=50'), staleTime: 10_000 })
}

/** A command as typed (`/accept`, `/reject too risky`, free text for a prompt), or a button's action id with its reason. */
export function useActOnAsk() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ id, text, actionId, reason, version }: { id: string; text?: string; actionId?: string; reason?: string; version?: number }) =>
      apiPost<AskActResultDto>(`/asks/${id}/act`, { text, actionId, reason, version, channel: 'inbox' }),
    onSuccess: (result) => {
      queryClient.setQueryData(keys.one(result.ask.id), result.ask)
      void queryClient.invalidateQueries({ queryKey: keys.all })
    },
    onError: () => void queryClient.invalidateQueries({ queryKey: keys.all }),
  })
}

/** The asks query keys, for a story to seed (GitHub #240's Inbox page story and scenario steps). */
export const askKeys = { ...keys, links: linkKeys, preferences: preferenceKeys, inbox: ['inbox'] as const }

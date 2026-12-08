import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiGet, apiPost } from './client'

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

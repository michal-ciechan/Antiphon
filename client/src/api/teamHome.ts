import { focusManager, type QueryClient, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import type { AttentionItemDto } from './attention'
import { apiGet, apiPost, apiPut } from './client'

/** GitHub #235: the team home's API (docs/features/017-team-home/design.md). */

export type NeedsMeKind = 'Architecture' | 'UI' | 'Code' | 'Decision' | 'Question' | 'Promote' | 'Rollback' | 'Shipped' | 'Failure' | 'JobReport' | 'JobFailed'
export type NeedsMeLens = 'me' | 'team' | 'everyone'
export type NeedsMeAudience = 'me' | 'team' | 'unowned' | 'everyone'

export interface NeedsMeChoiceDto {
  id: string
  label: string
  needsText: boolean
}

/** An inline action: `method` + `url` is an existing endpoint; null method is a link. */
export interface NeedsMeActionDto {
  kind: string
  label: string
  method: string | null
  url: string
  needsText: boolean
  body: Record<string, unknown> | null
  textField: string | null
  choiceField: string | null
  choices: NeedsMeChoiceDto[] | null
}

export interface NeedsMeItemDto {
  id: string
  source: 'ReviewGate' | 'Ask' | 'CardDecision' | 'AgentQuestion' | string
  kind: NeedsMeKind
  title: string
  detail: string | null
  link: string
  since: string
  slaState: string | null
  repo: string | null
  team: string | null
  owner: string | null
  audience: NeedsMeAudience
  primaryAction: NeedsMeActionDto
  actions: NeedsMeActionDto[]
  /** What was asked, in full, when it is more than the one line in `detail`. */
  question?: string | null
}

export interface NeedsMeDto {
  login: string
  displayName: string | null
  isOperator: boolean
  teams: string[]
  lens: NeedsMeLens
  items: NeedsMeItemDto[]
  /** Attention's items; present only for operators. */
  fleet: AttentionItemDto[] | null
  count: number
  generatedAt: string
}

export interface NeedsMeHeadlineDto {
  id: string
  title: string
  link: string
  since: string
}

export interface NeedsMeCountDto {
  count: number
  ids: string[]
  newest: NeedsMeHeadlineDto[]
}

export interface MeDto {
  login: string
  displayName: string | null
  isOperator: boolean
  teams: string[]
  isBootstrapAdmin: boolean
}

export interface PushConfigDto {
  enabled: boolean
  publicKey: string | null
}

export interface TeamMemberDto {
  login: string
  role: string
  synced: boolean
  override: 'Include' | 'Exclude' | null
  overrideBy: string | null
  overrideReason: string | null
  effective: boolean
}

export interface TeamDto {
  key: string
  name: string
  organization: string | null
  parentKey: string | null
  source: string
  active: boolean
  syncedAt: string | null
  members: TeamMemberDto[]
}

export interface TeamsDto {
  teams: TeamDto[]
  organization: string | null
  lastSyncAt: string | null
  lastError: string | null
  nextSyncAt: string | null
}

const keys = {
  me: ['team-home', 'me'] as const,
  needs: (lens: NeedsMeLens) => ['team-home', 'needs-me', lens] as const,
  needsAll: ['team-home', 'needs-me'] as const,
  count: ['team-home', 'needs-me-count'] as const,
  teams: ['team-home', 'teams'] as const,
  push: ['team-home', 'push-config'] as const,
}

export const teamHomeKeys = keys

export function useMe() {
  return useQuery({ queryKey: keys.me, queryFn: () => apiGet<MeDto>('/me'), staleTime: 60_000 })
}

export function useNeedsMe(lens: NeedsMeLens) {
  return useQuery({
    queryKey: keys.needs(lens),
    queryFn: () => apiGet<NeedsMeDto>(`/needs-me?lens=${lens}`),
    refetchInterval: 30_000,
  })
}

/** CARD-2940: how often the count is read, in a visible tab and in a hidden one with notices switched on. */
export const NEEDS_ME_COUNT_POLL_MS = { visible: 30_000, hidden: 60_000 } as const

/** Notices are on when the browser lets this page show them (the push toggle asks for it). */
export function noticesOn(): boolean {
  return typeof Notification !== 'undefined' && Notification.permission === 'granted'
}

/**
 * CARD-2940: the count the page's own Me list already gives. The phone home and attention read `/api/needs-me?lens=me`
 * every 30 s; the server builds the count from the same Me items (NeedsMeService.CountAsync), so a second request for it
 * is the same work twice. Null, and the count is asked for, unless that list is fresh (younger than one visible poll),
 * not being read again or invalidated (an action refreshes both, and the count must not come from the list before it),
 * and for the same login as the viewer.
 */
export function countFromFreshList(queryClient: QueryClient, viewer: string | undefined, nowMs: number): NeedsMeCountDto | null {
  const list = queryClient.getQueryState<NeedsMeDto>(keys.needs('me'))
  if (!list?.data || list.status !== 'success' || list.isInvalidated || list.fetchStatus !== 'idle') return null
  if (nowMs - list.dataUpdatedAt >= NEEDS_ME_COUNT_POLL_MS.visible) return null
  const login = viewer === undefined ? undefined : viewer.slice(viewer.indexOf(':') + 1)
  if (login !== list.data.login) return null
  const items = list.data.items
  return {
    count: list.data.count,
    ids: items.map((item) => item.id),
    newest: [...items]
      .sort((a, b) => Date.parse(b.since) - Date.parse(a.since))
      .slice(0, 5)
      .map(({ id, title, link, since }) => ({ id, title, link, since })),
  }
}

/** The header badge and the in-tab push check; polled on every page. */
/**
 * CARD-2933: the count is kept per viewer (`viewer` from viewerKeyOf), so a count read for the previous viewer never lands on
 * the next one; it waits until the viewer is known.
 * CARD-2940: with notices on, a hidden tab keeps reading it (every 60 s), so the in-tab notice can fire at all: no hub event
 * refreshes the count, and the query client's polls otherwise stop in a hidden tab. Plain HTTP, so it recovers by itself after
 * a server restart. Without notices a hidden tab reads nothing.
 */
export function useNeedsMeCount(viewer: string | undefined) {
  const queryClient = useQueryClient()
  return useQuery({
    queryKey: [...keys.count, viewer ?? null],
    queryFn: () => {
      const fromList = countFromFreshList(queryClient, viewer, Date.now())
      return fromList ?? apiGet<NeedsMeCountDto>('/needs-me/count')
    },
    refetchInterval: () => (focusManager.isFocused() ? NEEDS_ME_COUNT_POLL_MS.visible : NEEDS_ME_COUNT_POLL_MS.hidden),
    refetchIntervalInBackground: noticesOn(),
    enabled: viewer !== undefined,
  })
}

/** The path for apiPost/apiPut from a server URL ("/api/..." becomes "/..."). */
export function apiPathOf(url: string): string {
  return url.startsWith('/api/') ? url.slice(4) : url
}

/** The request body for an action: its fixed body plus the person's choice and text. */
export function actionBody(action: NeedsMeActionDto, input: { text?: string; choice?: string }): Record<string, unknown> {
  const body: Record<string, unknown> = { ...(action.body ?? {}) }
  if (input.choice && action.choiceField) body[action.choiceField] = input.choice
  if (input.text && input.text.trim().length > 0 && action.textField) body[action.textField] = input.text.trim()
  return body
}

/** Run an item's inline action against its endpoint, then refresh Needs me everywhere. */
export function useRunNeedsMeAction() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ action, text, choice }: { action: NeedsMeActionDto; text?: string; choice?: string }) => {
      const body = actionBody(action, { text, choice })
      return action.method === 'PUT' ? apiPut<unknown>(apiPathOf(action.url), body) : apiPost<unknown>(apiPathOf(action.url), body)
    },
    onSettled: () => {
      void queryClient.invalidateQueries({ queryKey: keys.needsAll })
      void queryClient.invalidateQueries({ queryKey: keys.count })
    },
  })
}

export function usePushConfig() {
  return useQuery({ queryKey: keys.push, queryFn: () => apiGet<PushConfigDto>('/push/config'), staleTime: 5 * 60_000 })
}

export function subscribePush(subscription: PushSubscriptionJSON): Promise<unknown> {
  return apiPost('/push/subscriptions', {
    endpoint: subscription.endpoint,
    p256dh: subscription.keys?.p256dh ?? '',
    auth: subscription.keys?.auth ?? '',
  })
}

export function unsubscribePush(endpoint: string): Promise<unknown> {
  return apiPost('/push/subscriptions/remove', { endpoint })
}

export function useTeams() {
  return useQuery({ queryKey: keys.teams, queryFn: () => apiGet<TeamsDto>('/teams') })
}

export function useSetTeamOverride() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ team, login, override, reason }: { team: string; login: string; override: 'Include' | 'Exclude' | null; reason?: string }) =>
      apiPut<TeamMemberDto>(`/teams/${encodeURIComponent(team)}/members/${encodeURIComponent(login)}`, { override, reason }),
    onSettled: () => void queryClient.invalidateQueries({ queryKey: ['team-home'] }),
  })
}

export function useSyncTeams() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: () => apiPost<unknown>('/teams/sync', {}),
    onSettled: () => void queryClient.invalidateQueries({ queryKey: ['team-home'] }),
  })
}

export function useSetCardOwner() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ cardId, ownerLogin }: { cardId: string; ownerLogin: string | null }) =>
      apiPut<unknown>(`/cards/${cardId}/owner`, { ownerLogin }),
    onSettled: () => {
      void queryClient.invalidateQueries({ queryKey: ['cards'] })
      void queryClient.invalidateQueries({ queryKey: ['boards'] })
    },
  })
}

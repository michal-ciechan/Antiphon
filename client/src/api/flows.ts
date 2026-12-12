import { keepPreviousData, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiGet, apiPost, apiPut } from './client'
import { changeKeys } from './changes'
import { teamHomeKeys, type NeedsMeLens } from './teamHome'

/**
 * GitHub #237 (team home phase 3): named flows. A change's strip (the same object on the team home, the change page, the review
 * run and the card), how its flow was picked, architecture and UI decisions, the Team flow pane and plan iteration.
 */

export type FlowStageState = 'done' | 'current' | 'waiting' | 'failed' | 'skipped' | 'not-reached'
export type FlowReviewKind = 'architecture' | 'ui' | 'code'
export type FlowSource = 'label' | 'command' | 'card' | 'inherited' | 'agent' | 'rules' | 'default'

export interface FlowStageDto {
  id: string
  label: string
  review: FlowReviewKind | null
  state: FlowStageState
  advisory: boolean
  detail: string | null
  waitingOn: string | null
}

export interface FlowStripDto {
  flow: string
  revision: string
  layer: string
  source: FlowSource | string
  reason: string
  unsure: boolean
  stages: FlowStageDto[]
  current: string | null
  waitingOnPerson: boolean
  problems: string[]
}

export interface ChangeFlowDto {
  id: string
  repo: string
  prNumber: number | null
  cardId: string | null
  flow: string
  layer: string
  location: string
  revision: string
  source: FlowSource | string
  reason: string
  unsure: boolean
  flows: string[]
  problems: string[]
  classifiedAt: string
}

export interface ArchitectureReviewDto {
  id: string
  stageId: string
  reviewer: 'person' | 'agent' | 'rules' | string
  actor: string
  decision: 'approved' | 'changes-requested' | string
  requirePerson: boolean
  reason: string
  summary: string | null
  planPath: string | null
  planRevision: string | null
  createdAt: string
}

export interface ArchitectureGateDto {
  stageId: string
  requirePerson: boolean
  why: string
  approverTeams: string[]
  approverUsers: string[]
  viewerCanApprove: boolean
  state: FlowStageState
}

export interface ChangeViewDto {
  title: string
  repo: string | null
  prNumber: number | null
  url: string | null
  cardId: string | null
  cardIdentifier: string | null
  runId: string | null
  taskId: string | null
  ownerLogin: string | null
  strip: FlowStripDto | null
  flow: ChangeFlowDto | null
  architecture: ArchitectureReviewDto[]
  architectureGate: ArchitectureGateDto | null
  planPath: string | null
}

export interface ChangeRef {
  repo?: string | null
  pr?: number | null
  card?: string | null
  run?: string | null
}

export interface ArchitectureDecisionRequest {
  repo?: string | null
  prNumber?: number | null
  cardId?: string | null
  decision: 'approved' | 'changes-requested'
  note?: string | null
  planPath?: string | null
  planRevision?: string | null
  planRoot?: string | null
  stageId?: string | null
}

export interface TeamFlowStageDto {
  id: string
  label: string
  review: FlowReviewKind | null
  count: number
  waitingOnPerson: number
  failed: number
}

export interface TeamFlowFlowDto {
  flow: string
  changes: number
  stages: TeamFlowStageDto[]
}

export interface TeamFlowDto {
  lens: NeedsMeLens
  team: string | null
  repo: string | null
  flows: TeamFlowFlowDto[]
  changes: number
  waitingOnPerson: number
  repos: string[]
  teams: string[]
  generatedAt: string
}

export interface PlanCommentDto {
  id: string
  file: string
  section: string
  revision: string | null
  body: string
  author: string
  state: 'open' | 'sent' | 'resolved' | string
  taskId: string | null
  createdAt: string
}

export interface PlanRevisionDto {
  sha: string
  author: string
  at: string
  subject: string
}

export interface PlanDiffDto {
  file: string
  from: string
  to: string
  diff: string
}

/** The query string naming a change: a run, a PR, or a card. */
export function changeQuery(ref: ChangeRef): string {
  const params = new URLSearchParams()
  if (ref.run) params.set('run', ref.run)
  if (ref.repo && ref.pr) {
    params.set('repo', ref.repo)
    params.set('pr', String(ref.pr))
  }
  if (ref.card) params.set('card', ref.card)
  return params.toString()
}

/** The change page's link for a change. */
export function changePageLink(ref: ChangeRef): string {
  return `/changes?${changeQuery(ref)}`
}

export const flowKeys = {
  all: ['flows'] as const,
  view: (query: string) => ['flows', 'view', query] as const,
  teamFlow: (lens: NeedsMeLens, team: string | null, repo: string | null) => ['flows', 'team-flow', lens, team ?? '', repo ?? ''] as const,
  comments: (path: string | null, file: string) => ['flows', 'plan-comments', path ?? '', file] as const,
  revisions: (path: string | null, file: string) => ['flows', 'plan-revisions', path ?? '', file] as const,
  diff: (path: string | null, file: string, from: string, to: string) => ['flows', 'plan-diff', path ?? '', file, from, to] as const,
}

/** The change page's data (also the card's flow section). */
export function useChangeView(ref: ChangeRef, enabled = true) {
  const query = changeQuery(ref)
  return useQuery({
    queryKey: flowKeys.view(query),
    queryFn: () => apiGet<ChangeViewDto>(`/changes/view?${query}`),
    enabled: enabled && query.length > 0,
    refetchInterval: 30_000,
  })
}

function useInvalidateFlows() {
  const queryClient = useQueryClient()
  return () => {
    void queryClient.invalidateQueries({ queryKey: flowKeys.all })
    void queryClient.invalidateQueries({ queryKey: changeKeys.mine })
    void queryClient.invalidateQueries({ queryKey: ['changes', 'run'] })
    void queryClient.invalidateQueries({ queryKey: teamHomeKeys.needsAll })
    void queryClient.invalidateQueries({ queryKey: teamHomeKeys.count })
  }
}

/** The card's flow field (or a PR's override); a null flow lets the classifier pick again. */
export function useSetChangeFlow() {
  const invalidate = useInvalidateFlows()
  return useMutation({
    mutationFn: (request: { cardId?: string | null; repo?: string | null; prNumber?: number | null; flow: string | null }) =>
      apiPut<ChangeFlowDto>('/changes/flow', request),
    onSettled: invalidate,
  })
}

/** A person's architecture (or advisory UI) decision. */
export function useArchitectureDecision() {
  const invalidate = useInvalidateFlows()
  return useMutation({
    mutationFn: (request: ArchitectureDecisionRequest) => apiPost<ArchitectureReviewDto>('/changes/architecture', request),
    onSettled: invalidate,
  })
}

export function useTeamFlow(lens: NeedsMeLens, team: string | null, repo: string | null) {
  const params = new URLSearchParams({ lens })
  if (team) params.set('team', team)
  if (repo) params.set('repo', repo)
  return useQuery({
    queryKey: flowKeys.teamFlow(lens, team, repo),
    queryFn: () => apiGet<TeamFlowDto>(`/team-flow?${params.toString()}`),
    refetchInterval: 60_000,
    placeholderData: keepPreviousData,
  })
}

function planQuery(path: string | null, file: string): string {
  const params = new URLSearchParams({ file })
  if (path) params.set('path', path)
  return params.toString()
}

export function usePlanComments(path: string | null, file: string) {
  return useQuery({
    queryKey: flowKeys.comments(path, file),
    queryFn: () => apiGet<PlanCommentDto[]>(`/plan-reviews/comments?${planQuery(path, file)}`),
  })
}

export function useAddPlanComment(path: string | null, file: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (request: { section: string; body: string; revision?: string | null }) =>
      apiPost<PlanCommentDto>('/plan-reviews/comments', { path, file, ...request }),
    onSettled: () => void queryClient.invalidateQueries({ queryKey: flowKeys.comments(path, file) }),
  })
}

export function useSendPlanComments(path: string | null, file: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (note: string | null) =>
      apiPost<{ taskId: string; comments: number; mode: string }>('/plan-reviews/send', { path, file, note }),
    onSettled: () => void queryClient.invalidateQueries({ queryKey: flowKeys.comments(path, file) }),
  })
}

export function usePlanRevisions(path: string | null, file: string) {
  return useQuery({
    queryKey: flowKeys.revisions(path, file),
    queryFn: () => apiGet<PlanRevisionDto[]>(`/plans/revisions?${planQuery(path, file)}`),
    refetchInterval: 60_000,
  })
}

export function usePlanDiff(path: string | null, file: string, from: string | null, to: string | null) {
  return useQuery({
    queryKey: flowKeys.diff(path, file, from ?? '', to ?? ''),
    queryFn: () =>
      apiGet<PlanDiffDto>(`/plans/diff?${planQuery(path, file)}&from=${encodeURIComponent(from!)}&to=${encodeURIComponent(to!)}`),
    enabled: !!from && !!to && from !== to,
  })
}

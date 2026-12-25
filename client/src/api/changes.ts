import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiGet, apiPost } from './client'
import type { AgentTaskStatus } from './agentTasks'
import type { FlowStripDto } from './flows'
import type { ReviewRunStatus, ReviewStage } from './reviewEngine'
import { teamHomeKeys } from './teamHome'

/** GitHub #236 (team home phase 2): changes in flight, PR-to-agent links and "Send agent to fix". */

export type ChangeWaitingOn = 'me' | 'reviewer' | 'review' | 'agent' | 'ci' | 'merge' | 'nobody'

export interface ChangeBuiltByDto {
  taskId: string | null
  taskTitle: string | null
  taskStatus: AgentTaskStatus | null
  cardId: string | null
  cardIdentifier: string | null
  cardTitle: string | null
  boardId: string | null
  ownerLogin: string | null
  source: 'opened' | 'detected' | string
}

export interface ChangeFixDto {
  id: string
  runId: string
  round: number
  headSha: string
  findingIds: string[]
  failedChecks: string[]
  startedBy: string
  automatic: boolean
  reason: string
  agentTaskId: string | null
  agentTaskTitle: string | null
  agentTaskStatus: AgentTaskStatus | null
  mode: 'resumed' | 'fresh' | string
  createdAt: string
}

export interface RunChangeDto {
  runId: string
  repo: string
  prNumber: number | null
  headRef: string
  builtBy: ChangeBuiltByDto | null
  fixes: ChangeFixDto[]
  openFindings: number
  canFix: boolean
  cannotFixReason: string | null
  /** GitHub #237: the change's flow strip (absent until the PR is classified). */
  strip?: FlowStripDto | null
}

export interface MyChangeDto {
  repo: string
  prNumber: number | null
  title: string
  url: string | null
  runId: string | null
  stage: ReviewStage | null
  status: ReviewRunStatus | null
  waitingOn: ChangeWaitingOn
  waitingOnDetail: string | null
  openFindings: number
  openBlockers: number
  failedChecks: string[]
  pendingChecks: number
  authored: boolean
  builtBy: ChangeBuiltByDto | null
  latestFix: ChangeFixDto | null
  canFix: boolean
  updatedAt: string
  /** GitHub #237: the change's flow strip (absent until the PR is classified). */
  strip?: FlowStripDto | null
}

export interface MyChangesDto {
  login: string
  items: MyChangeDto[]
  generatedAt: string
}

export interface ChangeLinkDto {
  repo: string
  prNumber: number
  url: string | null
  headRef: string
  runId: string | null
  stage: ReviewStage | null
  status: ReviewRunStatus | null
  taskId: string | null
  cardId: string | null
  ownerLogin: string | null
  source: string
}

export interface SendToFixRequest {
  findingIds?: string[]
  includeChecks?: boolean
  note?: string
}

export interface SendToFixResultDto {
  fix: ChangeFixDto
  alreadyRunning: boolean
  message?: string
}

export const changeKeys = {
  mine: ['changes', 'mine'] as const,
  run: (runId: string) => ['changes', 'run', runId] as const,
  links: (taskId?: string | null, cardId?: string | null) => ['changes', 'links', taskId ?? '', cardId ?? ''] as const,
}

/** The signed-in person's changes, polled like Needs me. */
export function useMyChanges(enabled = true) {
  return useQuery({
    queryKey: changeKeys.mine,
    queryFn: () => apiGet<MyChangesDto>('/my-changes'),
    refetchInterval: 30_000,
    enabled,
  })
}

/** A review run's change: who built it, the fixes sent, and whether a fix can start. */
export function useRunChange(runId: string | undefined) {
  return useQuery({
    queryKey: changeKeys.run(runId ?? ''),
    queryFn: () => apiGet<RunChangeDto>(`/review-runs/${runId}/change`),
    enabled: !!runId,
    refetchInterval: 30_000,
  })
}

/** PRs linked to an agent task or a card. */
export function useChangeLinks({ taskId, cardId }: { taskId?: string | null; cardId?: string | null }) {
  const query = taskId ? `taskId=${encodeURIComponent(taskId)}` : cardId ? `cardId=${encodeURIComponent(cardId)}` : ''
  return useQuery({
    queryKey: changeKeys.links(taskId, cardId),
    queryFn: () => apiGet<ChangeLinkDto[]>(`/changes/links?${query}`),
    enabled: query.length > 0,
    staleTime: 30_000,
  })
}

/** Start "Send agent to fix" on a run's change, then refresh the change, My changes and Needs me. */
export function useSendToFix() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ runId, request }: { runId: string; request?: SendToFixRequest }) =>
      apiPost<SendToFixResultDto>(`/review-runs/${runId}/fix`, request ?? {}),
    onSettled: (_data, _error, { runId }) => {
      void queryClient.invalidateQueries({ queryKey: changeKeys.run(runId) })
      void queryClient.invalidateQueries({ queryKey: changeKeys.mine })
      void queryClient.invalidateQueries({ queryKey: teamHomeKeys.needsAll })
      void queryClient.invalidateQueries({ queryKey: teamHomeKeys.count })
    },
  })
}

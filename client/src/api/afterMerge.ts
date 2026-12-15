import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiGet, apiPost } from './client'
import type { FlowStripDto } from './flows'
import { flowKeys } from './flows'
import { teamHomeKeys } from './teamHome'

/**
 * GitHub #239 (team home phase 5): after merge. A repo's environments come from its flows' environment stages: `kind: deploy` (a target
 * CI or Antiphon deploys) or `kind: lane` (a test profile on a pinned SHA). Deployments and test runs are recorded from GitHub, the API
 * and Antiphon's own lanes; a release that passed opens the promotion into the next gated environment; a health regression proposes a
 * rollback a person confirms.
 */

export type DeploymentStatus = 'queued' | 'running' | 'succeeded' | 'failed' | 'inactive' | 'requested'
export type TestRunStatus = 'running' | 'passed' | 'failed'

export interface DeploymentDto {
  id: string
  environmentId: string
  environment: string
  repo: string
  sha: string
  release: string | null
  status: DeploymentStatus
  deployer: string
  source: string
  startedBy: string | null
  url: string | null
  logUrl: string | null
  note: string | null
  isRollback: boolean
  rollbackOfId: string | null
  createdAt: string
  startedAt: string | null
  finishedAt: string | null
  log: string | null
}

export interface TestRunDto {
  id: string
  environmentId: string | null
  repo: string
  name: string
  sha: string
  release: string | null
  status: TestRunStatus
  passed: number
  failed: number
  skipped: number
  url: string | null
  source: string
  summary: string | null
  startedAt: string | null
  finishedAt: string | null
  createdAt: string
}

export interface PromotionCheckDto {
  name: string
  state: 'passed' | 'failed' | 'running' | 'missing' | string
  testRunId: string | null
  url: string | null
}

export interface PromotionDto {
  id: string
  environmentId: string
  environment: string
  fromEnvironmentId: string
  fromEnvironment: string
  repo: string
  sha: string
  release: string | null
  state: 'waiting' | 'approved' | 'rejected' | 'deploying' | 'done' | 'failed' | 'superseded'
  checks: PromotionCheckDto[]
  soakUntil: string | null
  soaked: boolean
  ready: boolean
  notReadyReason: string | null
  approvers: string[]
  decidedBy: string | null
  note: string | null
  createdAt: string
  decidedAt: string | null
  deploymentId: string | null
}

export interface HealthEvidenceDto {
  at: string
  status: number | null
  error: string | null
}

export interface HealthWatchDto {
  id: string
  deploymentId: string
  url: string
  expectStatus: number
  expectText: string | null
  until: string
  state: 'watching' | 'healthy' | 'regressed' | 'stopped'
  probes: number
  failures: number
  failuresInRow: number
  lastAt: string | null
  lastStatus: number | null
  lastError: string | null
  evidence: HealthEvidenceDto[]
  previousDeploymentId: string | null
  previousSha: string | null
  previousRelease: string | null
  rollbackState: 'proposed' | 'running' | 'done' | 'failed' | 'dismissed' | null
  rollbackBy: string | null
  rollbackDeploymentId: string | null
  regressedAt: string | null
}

export interface EnvironmentDto {
  id: string
  repo: string
  key: string
  label: string
  kind: 'deploy' | 'lane'
  deployer: 'ci' | 'antiphon' | null
  source: 'github' | 'api' | null
  url: string | null
  profile: string | null
  checks: string[]
  soakMinutes: number
  production: boolean
  declared: boolean
  gated: boolean
  approvers: string[]
  promoteChecks: string[]
  proposesRollback: boolean
  healthUrl: string | null
  order: number
  current: DeploymentDto | null
  latest: DeploymentDto | null
  latestTest: TestRunDto | null
  health: HealthWatchDto | null
  pending: PromotionDto | null
}

export interface EnvironmentsViewDto {
  repo: string | null
  repos: string[]
  environments: EnvironmentDto[]
}

export interface EnvironmentHistoryDto {
  environment: EnvironmentDto
  deployments: DeploymentDto[]
  testRuns: TestRunDto[]
  promotions: PromotionDto[]
}

export interface ReleaseChangeDto {
  repo: string
  prNumber: number
  title: string
  author: string | null
  mergeSha: string
  mergedAt: string | null
  state: string
  link: string
  strip: FlowStripDto | null
  /** GitHub #286: the pull request on the code host */
  url?: string | null
}

export interface ReleaseDto {
  deployment: DeploymentDto
  environment: EnvironmentDto
  previous: DeploymentDto | null
  changes: ReleaseChangeDto[]
  testRuns: TestRunDto[]
  health: HealthWatchDto | null
  promotion: PromotionDto | null
  deckRunId: string | null
  deckFromRef: string | null
  deckToRef: string
}

export interface RollbackResultDto {
  watchId: string
  rollbackState: string
  deployment: DeploymentDto
  message: string
}

export const afterMergeKeys = {
  all: ['after-merge'] as const,
  environments: (repo: string | null) => ['after-merge', 'environments', repo ?? ''] as const,
  environment: (id: string) => ['after-merge', 'environment', id] as const,
  release: (id: string) => ['after-merge', 'release', id] as const,
}

/** The short form of a release: its name, else the first 7 characters of the SHA. */
export function releaseName(sha: string, release: string | null | undefined): string {
  return release && release !== sha ? release : sha.slice(0, 7)
}

export function useEnvironments(repo: string | null) {
  return useQuery({
    queryKey: afterMergeKeys.environments(repo),
    queryFn: () => apiGet<EnvironmentsViewDto>(`/environments${repo ? `?repo=${encodeURIComponent(repo)}` : ''}`),
    refetchInterval: 30_000,
  })
}

export function useEnvironmentHistory(id: string | null) {
  return useQuery({
    queryKey: afterMergeKeys.environment(id ?? ''),
    queryFn: () => apiGet<EnvironmentHistoryDto>(`/environments/${encodeURIComponent(id!)}`),
    enabled: !!id,
  })
}

export function useRelease(id: string | null) {
  return useQuery({
    queryKey: afterMergeKeys.release(id ?? ''),
    queryFn: () => apiGet<ReleaseDto>(`/releases/${encodeURIComponent(id!)}`),
    enabled: !!id,
    refetchInterval: (query) => {
      const d = query.state.data
      const moving = d && (d.deployment.status === 'queued' || d.deployment.status === 'running' || d.health?.state === 'watching')
      return moving ? 10_000 : 60_000
    },
  })
}

function useInvalidateAfterMerge() {
  const queryClient = useQueryClient()
  return () => {
    void queryClient.invalidateQueries({ queryKey: afterMergeKeys.all })
    void queryClient.invalidateQueries({ queryKey: flowKeys.all })
    void queryClient.invalidateQueries({ queryKey: teamHomeKeys.needsAll })
    void queryClient.invalidateQueries({ queryKey: teamHomeKeys.count })
  }
}

export function useDecidePromotion() {
  const invalidate = useInvalidateAfterMerge()
  return useMutation({
    mutationFn: (request: { id: string; decision: 'approve' | 'reject'; note?: string | null }) =>
      apiPost<PromotionDto>(`/promotions/${encodeURIComponent(request.id)}/decide`, { decision: request.decision, note: request.note ?? null }),
    onSettled: invalidate,
  })
}

export function useConfirmRollback() {
  const invalidate = useInvalidateAfterMerge()
  return useMutation({
    mutationFn: (request: { watchId: string; note?: string | null }) =>
      apiPost<RollbackResultDto>(`/rollbacks/${encodeURIComponent(request.watchId)}/confirm`, { note: request.note ?? null }),
    onSettled: invalidate,
  })
}

export function useDismissRollback() {
  const invalidate = useInvalidateAfterMerge()
  return useMutation({
    mutationFn: (request: { watchId: string; note?: string | null }) =>
      apiPost<HealthWatchDto>(`/rollbacks/${encodeURIComponent(request.watchId)}/dismiss`, { note: request.note ?? null }),
    onSettled: invalidate,
  })
}

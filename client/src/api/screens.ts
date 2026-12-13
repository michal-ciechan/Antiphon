import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiGet, apiPost } from './client'
import { flowKeys } from './flows'
import { teamHomeKeys } from './teamHome'

/**
 * GitHub #238 (team home phase 4): screens. For a PR whose repo has `.antiphon/screens.yaml`, Antiphon builds Storybook at the base
 * and the head, screenshots each story the change affects at each viewport (desktop and a phone width), diffs them, and checks the
 * head for overlapping or clipped controls. Region comments pinned to a screenshot go to the building agent or the author.
 * Advisory: nothing waits on screens.
 */

export type ScreensRunStatus = 'queued' | 'running' | 'done' | 'failed' | 'skipped'

export interface ScreenRectDto {
  x: number
  y: number
  width: number
  height: number
}

export interface ScreenFindingDto {
  /** GitHub #240 adds squeezed (one word per line), covered (under a sticky bar), overflow (wider than the screen) and score-drop. */
  kind: 'overlap' | 'clipped' | 'squeezed' | 'covered' | 'overflow' | 'score-drop' | 'render-error' | string
  element: string
  other: string | null
  introduced: boolean
  rect: ScreenRectDto | null
}

export interface ScreenShotDto {
  id: string
  storyId: string
  title: string
  name: string
  file: string | null
  why: string | null
  viewport: string
  width: number
  height: number
  beforeUrl: string | null
  afterUrl: string | null
  diffUrl: string | null
  diffRatio: number
  changed: boolean
  findings: ScreenFindingDto[]
  storyUrl: string | null
  /** GitHub #240: a scenario step's scores (on a PR, the base's too). */
  score?: ScreenScoreDto | null
}

/** GitHub #240: 1 to 5 for simple and obvious, the one-line reason, and who scored (`agent` or `rules`). */
export interface ScreenScoreDto {
  simple: number | null
  obvious: number | null
  why: string | null
  by: 'agent' | 'rules' | string | null
  baseSimple: number | null
  baseObvious: number | null
}

export interface ScreensRunDto {
  id: string
  repo: string
  prNumber: number
  headSha: string
  baseSha: string
  status: ScreensRunStatus
  reason: string | null
  note: string | null
  noteBy: 'agent' | 'rules' | string | null
  stories: number
  changed: number
  flagged: number
  storybookUrl: string | null
  createdAt: string
  startedAt: string | null
  finishedAt: string | null
  log: string | null
}

export type ScreenSide = 'after' | 'before' | 'diff'

export interface ScreenCommentDto {
  id: string
  runId: string
  storyId: string
  viewport: string
  side: ScreenSide
  rect: ScreenRectDto
  body: string
  author: string
  state: 'open' | 'sent'
  sentTo: 'agent' | 'author' | null
  fixId: string | null
  createdAt: string
}

export interface ScreensViewDto {
  repo: string
  prNumber: number
  run: ScreensRunDto | null
  shots: ScreenShotDto[]
  comments: ScreenCommentDto[]
  canSendToAgent: boolean
  cannotSendReason: string | null
}

export interface AddScreenCommentRequest {
  repo: string
  prNumber: number
  runId: string
  storyId: string
  viewport: string
  side: ScreenSide
  rect: ScreenRectDto
  body: string
}

export interface SendScreenCommentsResult {
  to: 'agent' | 'author'
  comments: number
  fixId: string | null
  taskId: string | null
  commentUrl: string | null
  message: string
}

/** The layout check's finding in words (the server's ScreensService.Describe says the same). */
export function describeScreenFinding(f: ScreenFindingDto): string {
  if (f.kind === 'overlap') return `${f.element} overlaps ${f.other ?? 'another control'}`
  if (f.kind === 'clipped') return `${f.element} is clipped${f.other ? ` by ${f.other}` : ''}`
  if (f.kind === 'render-error') return `the story failed to render${f.other ? `: ${f.other}` : ''}`
  if (f.kind === 'squeezed') return `${f.element} is squeezed to one word per line`
  if (f.kind === 'covered') return `${f.element} is covered by ${f.other ?? 'another element'}`
  if (f.kind === 'overflow') return `the page is wider than the screen${f.other ? ` (${f.other})` : ''}`
  if (f.kind === 'score-drop') return `the scenario step scores lower (${f.other ?? ''})`
  return `${f.element}: ${f.kind}`
}

export const screensKeys = {
  all: ['screens'] as const,
  view: (repo: string, pr: number) => ['screens', repo, pr] as const,
}

/** The PR's newest screens run with its screenshots and comments; polls while a run is queued or running. */
export function useScreens(repo: string | null, pr: number | null) {
  return useQuery({
    queryKey: screensKeys.view(repo ?? '', pr ?? 0),
    queryFn: () => apiGet<ScreensViewDto>(`/screens?repo=${encodeURIComponent(repo!)}&pr=${pr}`),
    enabled: !!repo && !!pr,
    refetchInterval: (query) => {
      const status = query.state.data?.run?.status
      return status === 'queued' || status === 'running' ? 10_000 : 60_000
    },
  })
}

function useInvalidateScreens() {
  const queryClient = useQueryClient()
  return () => {
    void queryClient.invalidateQueries({ queryKey: screensKeys.all })
    void queryClient.invalidateQueries({ queryKey: flowKeys.all })
    void queryClient.invalidateQueries({ queryKey: teamHomeKeys.needsAll })
    void queryClient.invalidateQueries({ queryKey: teamHomeKeys.count })
  }
}

export function useStartScreensRun() {
  const invalidate = useInvalidateScreens()
  return useMutation({
    mutationFn: (request: { repo: string; prNumber: number }) => apiPost<ScreensRunDto>('/screens/run', request),
    onSettled: invalidate,
  })
}

export function useAddScreenComment() {
  const invalidate = useInvalidateScreens()
  return useMutation({
    mutationFn: (request: AddScreenCommentRequest) => apiPost<ScreenCommentDto>('/screens/comments', request),
    onSettled: invalidate,
  })
}

export function useSendScreenComments() {
  const invalidate = useInvalidateScreens()
  return useMutation({
    mutationFn: (request: { repo: string; prNumber: number; to: 'agent' | 'author'; note?: string | null }) =>
      apiPost<SendScreenCommentsResult>('/screens/send', request),
    onSettled: invalidate,
  })
}

// ------------------------------------------------------------------ scenario book (GitHub #240)

/** A story's `parameters.scenario`: the job (J1 to J9), the step, who it is for and what they want. */
export interface ScenarioStepDto {
  job: string
  jobTitle: string | null
  step: number
  stepTitle: string | null
  person: string | null
  goal: string | null
}

/** A person's own score for a step at one viewport, kept across regenerated books. */
export interface ScenarioOverrideDto {
  simple: number | null
  obvious: number | null
  note: string | null
  by: string
  updatedAt: string
}

export interface ScenarioShotDto {
  id: string
  viewport: string
  width: number
  height: number
  url: string | null
  score: ScreenScoreDto
  override: ScenarioOverrideDto | null
  findings: ScreenFindingDto[]
  storyUrl: string | null
}

export interface ScenarioStepViewDto {
  storyId: string
  title: string
  name: string
  scenario: ScenarioStepDto
  shots: ScenarioShotDto[]
}

export interface ScenarioJobDto {
  job: string
  title: string
  steps: ScenarioStepViewDto[]
}

export interface ScenarioBookDto {
  repo: string | null
  repos: string[]
  run: ScreensRunDto | null
  jobs: ScenarioJobDto[]
  pending: ScreensRunDto | null
}

export interface ScenarioOverrideRequest {
  repo: string
  storyId: string
  viewport: string
  simple: number | null
  obvious: number | null
  note?: string | null
}

export const scenarioKeys = {
  all: ['scenarios'] as const,
  book: (repo: string | null) => ['scenarios', repo ?? ''] as const,
}

/** The repo's newest scenario book (every job's steps, screenshots, scores and overrides); polls while a newer one is being made. */
export function useScenarioBook(repo: string | null) {
  return useQuery({
    queryKey: scenarioKeys.book(repo),
    queryFn: () => apiGet<ScenarioBookDto>(`/scenarios${repo ? `?repo=${encodeURIComponent(repo)}` : ''}`),
    refetchInterval: (query) => {
      const status = query.state.data?.pending?.status
      return status === 'queued' || status === 'running' ? 15_000 : false
    },
  })
}

export function useSaveScenarioOverride() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (request: ScenarioOverrideRequest) => apiPost<ScenarioOverrideDto>('/scenarios/overrides', request),
    onSettled: () => void queryClient.invalidateQueries({ queryKey: scenarioKeys.all }),
  })
}

export function useStartScenarioBook() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (request: { repo: string }) => apiPost<ScreensRunDto>('/scenarios/run', request),
    onSettled: () => void queryClient.invalidateQueries({ queryKey: scenarioKeys.all }),
  })
}

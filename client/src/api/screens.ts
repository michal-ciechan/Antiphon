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
  kind: 'overlap' | 'clipped' | string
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

import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiGet, apiPut } from './client'

/** GitHub #241: one configuration guide on the Guides page (`GET /api/guides`). */
export interface GuideSummaryDto {
  id: string
  title: string
  /** what it sets up */
  summary: string
  /** when you need it */
  when: string
  /** its copy prompt takes a repo, and carries what Antiphon knows about it */
  repoScoped: boolean
  markdownUrl: string
  pagePath: string
}

export type GuideFlowState = 'declared' | 'builtin' | 'unknown'

/** A repo Antiphon follows, with what it has set up. */
export interface GuideRepoDto {
  repo: string
  flows: GuideFlowState
  flowProblem: string | null
  environments: number
  screens: boolean
}

/** GitHub #243: a repo the person may push to (GitHub reported write access when they signed in), and whether Antiphon follows it. */
export interface GuideOwnRepoDto {
  repo: string
  /** changes, environments or screens runs there in the last month, or Antiphon reviews its pull requests */
  followed: boolean
  /** GitHub #244: its flow state, as on a followed repo */
  flows: GuideFlowState
}

export interface GuidesDto {
  guides: GuideSummaryDto[]
  repos: GuideRepoDto[]
  /** false for a sign-in that reaches only reviews: its repos are not listed */
  canSeeRepos: boolean
  /** GitHub #243: the repos you may push to, from your GitHub sign-in; listed even when canSeeRepos is false */
  yourRepos: GuideOwnRepoDto[]
}

/** `GET /api/guides/{id}/prompt`: the text to paste into a coding agent, and the facts it carries. */
export interface GuidePromptDto {
  id: string
  repo: string | null
  prompt: string
  known: string[]
}

export type GuideSetupItemId = 'repo' | 'flows' | 'notifications' | 'byoa'

/** GitHub #244: one item of the home page's first-day Set up checklist, ticked from what Antiphon already knows. */
export interface GuideSetupItemDto {
  id: GuideSetupItemId
  title: string
  done: boolean
  /** what Antiphon found, or what is missing */
  detail: string
  /** the guide to follow (a page path, maybe with ?repo=) */
  guidePath: string
}

/** `GET /api/guides/setup`: the checklist, and whether the person hid it (kept per person). */
export interface GuideSetupDto {
  items: GuideSetupItemDto[]
  dismissed: boolean
}

export const guideKeys = {
  all: ['guides'] as const,
  setup: ['guides', 'setup'] as const,
}

export function useGuides() {
  return useQuery({
    queryKey: guideKeys.all,
    queryFn: () => apiGet<GuidesDto>('/guides'),
    staleTime: 60_000,
  })
}

export function fetchGuidePrompt(id: string, repo: string | null): Promise<GuidePromptDto> {
  const query = repo ? `?repo=${encodeURIComponent(repo)}` : ''
  return apiGet<GuidePromptDto>(`/guides/${encodeURIComponent(id)}/prompt${query}`)
}

export function useGuideSetup() {
  return useQuery({
    queryKey: guideKeys.setup,
    queryFn: () => apiGet<GuideSetupDto>('/guides/setup'),
    staleTime: 60_000,
  })
}

/** Hides (true) or shows again (false) the Set up checklist, for the signed-in person. */
export function useSetGuideSetupDismissed() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (dismissed: boolean) => apiPut<GuideSetupDto>('/guides/setup', { dismissed }),
    onSuccess: (data) => client.setQueryData(guideKeys.setup, data),
  })
}

/** Writes a guide's prompt (for the repo, when the guide takes one); the caller copies it. */
export function useGuidePrompt() {
  return useMutation({ mutationFn: ({ id, repo }: { id: string; repo: string | null }) => fetchGuidePrompt(id, repo) })
}

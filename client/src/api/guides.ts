import { useMutation, useQuery } from '@tanstack/react-query'
import { apiGet } from './client'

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

export interface GuidesDto {
  guides: GuideSummaryDto[]
  repos: GuideRepoDto[]
  /** false for a sign-in that reaches only reviews: its repos are not listed */
  canSeeRepos: boolean
}

/** `GET /api/guides/{id}/prompt`: the text to paste into a coding agent, and the facts it carries. */
export interface GuidePromptDto {
  id: string
  repo: string | null
  prompt: string
  known: string[]
}

export const guideKeys = {
  all: ['guides'] as const,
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

/** Writes a guide's prompt (for the repo, when the guide takes one); the caller copies it. */
export function useGuidePrompt() {
  return useMutation({ mutationFn: ({ id, repo }: { id: string; repo: string | null }) => fetchGuidePrompt(id, repo) })
}

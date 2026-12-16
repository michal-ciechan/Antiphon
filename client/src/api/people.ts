import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiGet, apiPut } from './client'

/** `GET /api/people`: everyone with a `Users` row. GitHub #289: with the avatar's alias (chosen, or initials) and chosen icon. */
export interface PersonDto {
  login: string
  displayName: string | null
  isOperator: boolean
  identitySource: string | null
  lastSeenAt: string | null
  shortAlias?: string | null
  avatarIcon?: string | null
}

/** GitHub #289: a person's identity on one system. `kind` is `code-host` or `chat`. */
export interface PersonIdentityDto {
  kind: string
  provider: string
  handle: string
  url: string | null
}

/** GitHub #289: an open gate on a profile: one the person reviews, or one on their pull request. */
export interface PersonGateDto {
  runId: string
  gateId: string
  kind: string
  repo: string
  prNumber: number | null
  title: string
  url: string | null
  assigneeLogin: string | null
  teamKey: string | null
  ageWorkingMinutes: number
  slaWorkingMinutes: number
  slaState: string
}

/** GitHub #289: `GET /api/people/{login}`, for the avatar's hover card and the profile page. */
export interface PersonProfileDto {
  login: string
  displayName: string | null
  shortAlias: string
  chosenAlias: string | null
  avatarIcon: string | null
  /** false for a login seen only in review data (no profile stored yet) */
  known: boolean
  isOperator: boolean
  email: string | null
  teams: string[]
  identitySource: string | null
  lastSeenAt: string | null
  timeZone: string | null
  identities: PersonIdentityDto[]
  /** open gates assigned to the person, and open gates on the person's PRs (those the viewer may see) */
  reviewing: PersonGateDto[]
  prsWaiting: PersonGateDto[]
  canEdit: boolean
}

/** GitHub #289: each field replaces the stored one; null clears it (a cleared display name refills from the next sign-in). */
export interface PersonProfileUpdate {
  displayName: string | null
  shortAlias: string | null
  avatarIcon: string | null
}

export const peopleKeys = {
  all: ['people'] as const,
  list: ['people', 'list'] as const,
  profile: (login: string) => ['people', 'profile', login.toLowerCase()] as const,
}

const enc = encodeURIComponent

export const peopleApi = {
  list: () => apiGet<PersonDto[]>('/people'),
  profile: (login: string) => apiGet<PersonProfileDto>(`/people/${enc(login)}`),
  save: (login: string, update: PersonProfileUpdate) => apiPut<PersonProfileDto>(`/people/${enc(login)}/profile`, update),
}

/** Everyone known, cached for avatars; a viewer who may not list people gets avatars from initials. */
export function usePeople() {
  return useQuery({ queryKey: peopleKeys.list, queryFn: peopleApi.list, staleTime: 5 * 60_000, retry: false })
}

export function usePersonProfile(login: string, enabled = true) {
  return useQuery({ queryKey: peopleKeys.profile(login), queryFn: () => peopleApi.profile(login), enabled, staleTime: 60_000, retry: false })
}

export function useSavePersonProfile(login: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (update: PersonProfileUpdate) => peopleApi.save(login, update),
    onSuccess: (profile) => queryClient.setQueryData(peopleKeys.profile(login), profile),
    onSettled: () => void queryClient.invalidateQueries({ queryKey: peopleKeys.all }),
  })
}

import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiGet, apiPut } from './client'

/** GitHub #289 (CARD-2517): people as avatars. `GET /api/people`, `GET /api/people/{login}`, `PUT /api/people/{login}/profile`. */

export interface PersonDto {
  login: string
  displayName: string | null
  isOperator: boolean
  identitySource: string | null
  lastSeenAt: string | null
  /** Up to 3 characters; null means initials from the display name or login. */
  shortAlias: string | null
  isService: boolean
}

export interface PersonProfileDto {
  login: string
  displayName: string | null
  shortAlias: string | null
  /** Null for a person with no known address. */
  email: string | null
  isOperator: boolean
  isAdmin: boolean
  isService: boolean
  identitySource: string | null
  createdAt: string
  lastSeenAt: string | null
  teams: string[]
  /** The viewer may change the alias and display name (themselves, or an operator for a service account). */
  canEdit: boolean
}

export const peopleKeys = {
  all: ['people'] as const,
  list: ['people', 'list'] as const,
  profile: (login: string) => ['people', 'profile', login.toLowerCase()] as const,
}

/**
 * Every known person, for the avatars' aliases and colours. Fleet data: a repository-scoped sign-in cannot read it, and an
 * avatar then falls back to initials from the login, so a failure is quiet and not retried.
 */
export function usePeople() {
  return useQuery({
    queryKey: peopleKeys.list,
    queryFn: () => apiGet<PersonDto[]>('/people'),
    staleTime: 5 * 60_000,
    retry: false,
  })
}

export function usePersonProfile(login: string | null | undefined, enabled = true) {
  return useQuery({
    queryKey: peopleKeys.profile(login ?? ''),
    queryFn: () => apiGet<PersonProfileDto>(`/people/${encodeURIComponent(login ?? '')}`),
    enabled: enabled && !!login,
    staleTime: 60_000,
    retry: false,
  })
}

export function useUpdatePersonProfile(login: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (body: { displayName: string | null; shortAlias: string | null }) =>
      apiPut<PersonProfileDto>(`/people/${encodeURIComponent(login)}/profile`, body),
    onSuccess: (profile) => queryClient.setQueryData(peopleKeys.profile(login), profile),
    onSettled: () => {
      void queryClient.invalidateQueries({ queryKey: peopleKeys.all })
      void queryClient.invalidateQueries({ queryKey: ['team-home', 'me'] })
    },
  })
}

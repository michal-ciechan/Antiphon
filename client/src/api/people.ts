import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiDelete, apiGet, apiPost, apiPut, apiPutBody } from './client'

/** `GET /api/people`: everyone with a `Users` row. GitHub #289: with the avatar's alias (chosen, or initials) and chosen icon. */
export interface PersonDto {
  login: string
  displayName: string | null
  isOperator: boolean
  identitySource: string | null
  lastSeenAt: string | null
  shortAlias?: string | null
  avatarIcon?: string | null
  /** GitHub #290: what the avatar shows */
  avatar?: PersonAvatarDto | null
}

/**
 * GitHub #290: what a person's avatar shows: `icon` (`icon` is the key: stored, or the hash fallback), `alias` (the person chose their
 * alias) or `upload` (`url` is their approved picture). `source` is how it was set: auto, chosen, admin, alias, upload (null: never).
 */
export interface PersonAvatarDto {
  kind: 'icon' | 'alias' | 'upload'
  icon: string | null
  url: string | null
  source: string | null
}

/** GitHub #290: one icon of the shipped set (Fluent Emoji, MIT): its key (the SVG's file name), a name and search tags. */
export interface AvatarIconDto {
  key: string
  name: string
  tags: string[]
}

export interface AvatarReservationDto {
  key: string
  note: string | null
  reservedBy: string
  reservedAt: string
}

/** GitHub #290: `GET /api/avatars`: the icon set, the reserved icons and the instance's avatar settings. */
export interface AvatarConfigDto {
  /** `Icon`: the icon alone; `IconWithAlias`: the icon with a small alias badge */
  style: 'Icon' | 'IconWithAlias'
  /** GitHub #329: the instance's people display (`People:Avatars:Display`) for viewers who have not chosen */
  display?: 'avatar' | 'letters' | 'full' | 'auto'
  uploadsNeedApproval: boolean
  maxUploadBytes: number
  maxUploadPixels: number
  serviceAccountIcon: string
  icons: AvatarIconDto[]
  reserved: AvatarReservationDto[]
}

/** GitHub #290: an uploaded picture in the operators' list. */
export interface AvatarUploadDto {
  login: string
  status: 'Pending' | 'Approved'
  size: number
  uploadedBy: string
  uploadedAt: string
  url: string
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
  /** GitHub #290: what the avatar shows, and an uploaded picture waiting for an operator (the person and operators only) */
  avatar?: PersonAvatarDto | null
  pendingUploadUrl?: string | null
}

/** GitHub #289: each field replaces the stored one; null clears it (a cleared display name refills from the next sign-in). */
export interface PersonProfileUpdate {
  displayName: string | null
  shortAlias: string | null
  avatarIcon: string | null
  /** GitHub #290: `icon`, `alias` or `upload` (keep showing the approved picture); omitted: `icon` when an icon is given, else `alias` */
  avatarKind?: 'icon' | 'alias' | 'upload'
}

export const peopleKeys = {
  all: ['people'] as const,
  list: ['people', 'list'] as const,
  profile: (login: string) => ['people', 'profile', login.toLowerCase()] as const,
  avatars: ['people', 'avatars'] as const,
  uploads: ['people', 'avatar-uploads'] as const,
}

const enc = encodeURIComponent

export const peopleApi = {
  list: () => apiGet<PersonDto[]>('/people'),
  profile: (login: string) => apiGet<PersonProfileDto>(`/people/${enc(login)}`),
  save: (login: string, update: PersonProfileUpdate) => apiPut<PersonProfileDto>(`/people/${enc(login)}/profile`, update),
  avatars: () => apiGet<AvatarConfigDto>('/avatars'),
  uploads: (status: 'Pending' | 'Approved' = 'Pending') => apiGet<AvatarUploadDto[]>(`/avatars/uploads?status=${status}`),
  reserve: (key: string, note: string | null) => apiPut<AvatarReservationDto>(`/avatars/icons/${enc(key)}/reservation`, { note }),
  unreserve: (key: string) => apiDelete(`/avatars/icons/${enc(key)}/reservation`),
  /** GitHub #290: the picture goes up as the raw PNG body (the page already cropped and scaled it). */
  upload: (login: string, png: Blob) => apiPutBody<PersonProfileDto>(`/people/${enc(login)}/avatar`, png, 'image/png'),
  approve: (login: string) => apiPost<PersonProfileDto>(`/people/${enc(login)}/avatar/approve`, {}),
  reject: (login: string) => apiPost<PersonProfileDto>(`/people/${enc(login)}/avatar/reject`, {}),
  reset: (login: string) => apiPost<PersonProfileDto>(`/people/${enc(login)}/avatar/reset`, {}),
}


/** Everyone known, cached for avatars; a viewer who may not list people gets avatars from initials. */
export function usePeople() {
  return useQuery({ queryKey: peopleKeys.list, queryFn: peopleApi.list, staleTime: 5 * 60_000, retry: false })
}

export function usePersonProfile(login: string, enabled = true) {
  return useQuery({ queryKey: peopleKeys.profile(login), queryFn: () => peopleApi.profile(login), enabled, staleTime: 60_000, retry: false })
}

export function useSavePersonProfile(login: string) {
  return useProfileMutation(login, (update: PersonProfileUpdate) => peopleApi.save(login, update))
}

/** GitHub #290: the icon set and avatar settings; they change rarely (an operator's reservation, a setting). */
export function useAvatarConfig() {
  return useQuery({ queryKey: peopleKeys.avatars, queryFn: peopleApi.avatars, staleTime: 10 * 60_000, retry: false })
}

/** GitHub #290 (operators): uploads waiting for approval. */
export function useAvatarUploads(enabled = true) {
  return useQuery({ queryKey: peopleKeys.uploads, queryFn: () => peopleApi.uploads('Pending'), enabled, retry: false })
}

export function useUploadAvatar(login: string) {
  return useProfileMutation(login, (png: Blob) => peopleApi.upload(login, png))
}

/** GitHub #290 (operators): approve or reject the person's waiting picture, or reset their avatar. */
export function useAvatarDecision() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ login, action }: { login: string; action: 'approve' | 'reject' | 'reset' }) => peopleApi[action](login),
    onSuccess: (profile) => queryClient.setQueryData(peopleKeys.profile(profile.login), profile),
    onSettled: () => void queryClient.invalidateQueries({ queryKey: peopleKeys.all }),
  })
}

/** GitHub #290 (operators): reserve an icon (with a note), or release it. */
export function useIconReservation() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ key, note, reserve }: { key: string; note?: string | null; reserve: boolean }) =>
      reserve ? peopleApi.reserve(key, note ?? null).then(() => undefined) : peopleApi.unreserve(key),
    onSettled: () => void queryClient.invalidateQueries({ queryKey: peopleKeys.avatars }),
  })
}

function useProfileMutation<T>(login: string, mutationFn: (input: T) => Promise<PersonProfileDto>) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn,
    onSuccess: (profile) => queryClient.setQueryData(peopleKeys.profile(login), profile),
    onSettled: () => void queryClient.invalidateQueries({ queryKey: peopleKeys.all }),
  })
}

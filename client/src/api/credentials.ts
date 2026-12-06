import { apiDelete, apiGet, apiPatch, apiPost } from './client'

/**
 * GitHub #159: user-managed LLM credentials (`/api/credentials`). A value goes in and never comes back: every answer carries
 * the fingerprint only (last 4 characters, SHA-256 prefix). `profile` (`cred:<id>`) is the credential profile a run, eval suite,
 * repo policy or trigger selects it by.
 */

export type StoredCredentialStatus = 'active' | 'expired' | 'revoked'

export interface StoredCredentialDto {
  id: string
  /** the credential profile name (`cred:<id>`) to select it by */
  profile: string
  name: string
  ownerKind: 'user' | 'team'
  owner: string
  provider: string
  baseUrl: string | null
  allowedRepos: string[]
  allowedProviders: string[]
  allowedBaseUrls: string[]
  expiresAt: string | null
  spendCapUsd: number | null
  spendCapDays: number | null
  ownerRunsOnly: boolean
  /** `...abcd sha256:0123abcd`; never the value */
  fingerprint: string
  last4: string
  sha256Prefix: string
  keyWrapper: string
  status: StoredCredentialStatus
  createdAt: string
  createdBy: string
  lastRotatedAt: string | null
  lastUsedAt: string | null
  lastTestedAt: string | null
  revokedAt: string | null
  revokedBy: string | null
  spentUsd: number
  windowSpentUsd: number | null
  executions: number
  canManage: boolean
  canRevoke: boolean
}

export interface CreateStoredCredentialRequest {
  name: string
  /** write-only */
  value: string
  provider?: string | null
  ownerTeam?: string | null
  baseUrl?: string | null
  allowedRepos?: string[]
  allowedProviders?: string[]
  allowedBaseUrls?: string[]
  expiresAt?: string | null
  spendCapUsd?: number | null
  spendCapDays?: number | null
  ownerRunsOnly?: boolean
}

export interface UpdateStoredCredentialRequest {
  name?: string
  /** a new value rotates the credential (write-only) */
  value?: string
  baseUrl?: string
  allowedRepos?: string[]
  allowedProviders?: string[]
  allowedBaseUrls?: string[]
  expiresAt?: string
  clearExpiresAt?: boolean
  spendCapUsd?: number
  spendCapDays?: number
  clearSpendCap?: boolean
  ownerRunsOnly?: boolean
}

export interface StoredCredentialTestDto {
  ok: boolean
  provider: string
  model: string | null
  latencyMs: number
  failureKind: string | null
  statusCode: number | null
  message: string
  remainingThisHour: number
}

export interface StoredCredentialEventDto {
  id: string
  action: 'created' | 'rotated' | 'updated' | 'used' | 'tested' | 'revoked' | 'rewrapped' | (string & {})
  actor: string
  runId: string | null
  detail: string | null
  createdAt: string
}

export const credentialKeys = {
  all: ['credentials'] as const,
  events: (id: string) => ['credentials', id, 'events'] as const,
}

export function listCredentials(): Promise<StoredCredentialDto[]> {
  return apiGet<StoredCredentialDto[]>('/credentials')
}

export function createCredential(request: CreateStoredCredentialRequest): Promise<StoredCredentialDto> {
  return apiPost<StoredCredentialDto>('/credentials', request)
}

export function updateCredential(id: string, request: UpdateStoredCredentialRequest): Promise<StoredCredentialDto> {
  return apiPatch<StoredCredentialDto>(`/credentials/${encodeURIComponent(id)}`, request)
}

export function revokeCredential(id: string): Promise<StoredCredentialDto> {
  return apiDelete<StoredCredentialDto>(`/credentials/${encodeURIComponent(id)}`)
}

export function testCredential(id: string, provider?: string | null): Promise<StoredCredentialTestDto> {
  return apiPost<StoredCredentialTestDto>(`/credentials/${encodeURIComponent(id)}/test`, { provider: provider ?? null })
}

export function listCredentialEvents(id: string, limit = 50): Promise<StoredCredentialEventDto[]> {
  return apiGet<StoredCredentialEventDto[]>(`/credentials/${encodeURIComponent(id)}/events?limit=${limit}`)
}

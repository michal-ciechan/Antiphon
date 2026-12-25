import { apiGet, apiPost } from './client'
import { HEADER_IDENTITY_GATEWAY, rememberGatewayMode } from './gatewaySession'

/**
 * GitHub #113: BYOA (bring your own agent). Personal keys, the scope catalogue, the auth mode, a run's BYOA activity
 * and the per-area guides (docs/features/014-byoa/reference.md).
 */

/** The request header an agent sends its key in. */
export const BYOA_KEY_HEADER = 'X-Antiphon-Api-Key'
/** The environment variable the copied prompt tells an agent to read the key from. */
export const BYOA_KEY_ENV = 'ANTIPHON_API_KEY'
/** The environment variable an agent keeps a gateway bearer token in (device flow). */
export const BYOA_TOKEN_ENV = 'ANTIPHON_TOKEN'
/** GitHub #133: the optional header an agent names itself in (a label recorded with each key request; grants nothing). */
export const BYOA_AGENT_HEADER = 'X-Antiphon-Agent'

export type ByoaKeyStatus = 'active' | 'expired' | 'revoked'

export interface ByoaKeyDto {
  id: string
  name: string
  /** the first random characters, shown so keys can be told apart; never the key */
  prefix: string
  scopes: string[]
  ownerLogin: string
  ownerDisplayName: string | null
  rateLimitPerMinute: number
  oneOff: boolean
  createdAt: string
  expiresAt: string | null
  revokedAt: string | null
  lastUsedAt: string | null
  requestCount: number
  status: ByoaKeyStatus
}

/** `POST /api/byoa/keys` answer: the key itself, shown this once. */
export interface ByoaKeyCreatedDto {
  key: ByoaKeyDto
  secret: string
  environmentVariable: string
  header: string
}

export interface CreateByoaKeyRequest {
  name?: string
  scopes: string[]
  /** null: the instance default (Byoa:Keys:DefaultLifetime) */
  expiresInMinutes?: number | null
  neverExpires?: boolean
  rateLimitPerMinute?: number | null
  /** a short-lived key for one copied prompt */
  oneOff?: boolean
}

export interface ByoaKeyRequestDto {
  id: string
  keyId: string
  keyName: string
  keyPrefix: string
  ownerLogin: string
  method: string
  path: string
  statusCode: number
  scope: string | null
  outcome: 'allowed' | 'scope_denied' | 'rate_limited' | (string & {})
  reviewRunId: string | null
  at: string
  durationMs: number
  /** GitHub #133: the agent's own name from X-Antiphon-Agent, when it sent an acceptable one */
  agent?: string | null
}

export interface ByoaScopeDto {
  name: string
  area: string
  description: string
  routes: string[]
}

export type ByoaAuthMode = 'direct' | 'sign-in' | 'header-identity'

/** `GET /api/byoa/auth`: how an agent authenticates to this instance. */
export interface ByoaAuthModeDto {
  mode: ByoaAuthMode
  keyHeader: string
  keyEnvironmentVariable: string
  /** false behind a header-identity gateway that does not pass the key header through */
  keysReachApp: boolean
  /** shown instead of a key when keys do not reach the app */
  deviceFlowCommand: string | null
  tokenHeader: string
  tokenEnvironmentVariable: string
  /** `Review:PublicBaseUrl`, when set */
  baseUrl: string | null
  viewerLogin: string | null
  keyAuthenticated: boolean
  /**
   * GitHub #133: the scheme (`Bearer`, `Negotiate`, `Basic`) of a non-key `Authorization` header this page's own request
   * carried, such as a company proxy's; null without one. Never the credential.
   */
  proxyAuthorizationScheme?: string | null
  /** GitHub #208: the browser's request carried a gateway-forwarded access token (header-identity mode only) */
  forwardedAccessToken?: boolean
  /** GitHub #208: behind a header-identity gateway, A (key pass-through), B (device flow) or C (server-issued token); null otherwise */
  gatewaySetup?: ByoaGatewaySetup | null
  /** GitHub #208: where the opt-in short-lived credential comes from; null when the drawer cannot offer one */
  credentialSource?: ByoaCredentialSource | null
  /** GitHub #208: the forwarded token's expiry (its JWT exp), when there is one */
  forwardedTokenExpiresAt?: string | null
  /** GitHub #208: the Envoy Gateway route for set-up A (header-identity mode only) */
  envoySnippet?: string | null
}

export type ByoaGatewaySetup = 'A' | 'B' | 'C'
export type ByoaCredentialSource = 'one-off-key' | 'token-command' | 'token-exchange' | 'forwarded-token'

/** GitHub #208: `POST /api/byoa/gateway-token`. */
export interface ByoaGatewayCredentialDto {
  source: Exclude<ByoaCredentialSource, 'one-off-key'>
  /** the credential, shown this once; never logged by the server */
  token: string
  header: string
  scheme: string
  environmentVariable: string
  expiresAt: string | null
  scope: string | null
  access: 'read' | 'change'
  issuedAt: string
}

export interface ByoaGuideSummaryDto {
  area: string
  title: string
  summary: string
  scopes: string[]
  markdownUrl: string
  pageUrl: string
}

export const byoaKeys = {
  keys: ['byoa', 'keys'] as const,
  keyRequests: (id: string) => ['byoa', 'keys', id, 'requests'] as const,
  scopes: ['byoa', 'scopes'] as const,
  auth: ['byoa', 'auth'] as const,
  runActivity: (runId: string) => ['byoa', 'activity', runId] as const,
  guide: (area: string) => ['byoa', 'guide', area] as const,
}

export function listByoaKeys(): Promise<ByoaKeyDto[]> {
  return apiGet<ByoaKeyDto[]>('/byoa/keys')
}

export function createByoaKey(request: CreateByoaKeyRequest): Promise<ByoaKeyCreatedDto> {
  return apiPost<ByoaKeyCreatedDto>('/byoa/keys', request)
}

export function revokeByoaKey(id: string): Promise<ByoaKeyDto> {
  return apiPost<ByoaKeyDto>(`/byoa/keys/${encodeURIComponent(id)}/revoke`, {})
}

export function listByoaKeyRequests(id: string, limit = 50): Promise<ByoaKeyRequestDto[]> {
  return apiGet<ByoaKeyRequestDto[]>(`/byoa/keys/${encodeURIComponent(id)}/requests?limit=${limit}`)
}

export function listByoaScopes(): Promise<ByoaScopeDto[]> {
  return apiGet<ByoaScopeDto[]>('/byoa/scopes')
}

export async function getByoaAuthMode(): Promise<ByoaAuthModeDto> {
  const auth = await apiGet<ByoaAuthModeDto>('/byoa/auth')
  // GitHub #208: header-identity, or a forwarded access token (set-ups A–C), means the browser is behind the gateway.
  if (auth.mode === HEADER_IDENTITY_GATEWAY || auth.forwardedAccessToken) rememberGatewayMode(HEADER_IDENTITY_GATEWAY)
  return auth
}

export function createByoaGatewayCredential(access: 'read' | 'change'): Promise<ByoaGatewayCredentialDto> {
  return apiPost<ByoaGatewayCredentialDto>('/byoa/gateway-token', { access })
}

export function listByoaRunActivity(runId: string, limit = 50): Promise<ByoaKeyRequestDto[]> {
  return apiGet<ByoaKeyRequestDto[]>(`/byoa/activity?reviewRunId=${encodeURIComponent(runId)}&limit=${limit}`)
}

/** A guide as Markdown, with `{{BASE_URL}}` filled with this page's origin. */
export async function getByoaGuide(area: string, baseUrl: string): Promise<string> {
  const response = await fetch(`/api/byoa/guides/${encodeURIComponent(area)}?baseUrl=${encodeURIComponent(baseUrl)}`)
  if (!response.ok) throw new Error(`The ${area} guide could not be loaded (${response.status}).`)
  return response.text()
}

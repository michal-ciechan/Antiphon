import { apiGet } from './client'
import { rememberGatewayMode } from './gatewaySession'

/** `Review:Auth:Mode`: no sign-in (one default viewer), sign-in with GitHub, or sign-in with an OIDC provider (CARD-2188). */
export type ReviewAuthMode = 'None' | 'GitHub' | 'Oidc'

/**
 * `GET /api/review-auth/status`: whether sign-in is on, who is acting, and the resolved
 * `Byoa:Gateway:Mode` (`direct`, `sign-in` or `header-identity`). GitHub #223.
 */
export interface ReviewAuthStatusDto {
  mode: ReviewAuthMode
  signedIn: boolean
  login: string | null
  displayName: string | null
  gatewayMode: string
}

export const reviewAuthKeys = { status: ['reviewAuthStatus'] as const }

export async function getReviewAuthStatus(): Promise<ReviewAuthStatusDto> {
  const status = await apiGet<ReviewAuthStatusDto>('/review-auth/status')
  // Authoritative: a mode other than header-identity means this host is not behind that gateway.
  rememberGatewayMode(status.gatewayMode, { authoritative: true })
  return status
}

/** Ends the session. A form post (not fetch): the server answers with a "signed out" page. */
export function signOut(): void {
  const form = document.createElement('form')
  form.method = 'post'
  form.action = '/api/review-auth/logout'
  document.body.appendChild(form)
  form.submit()
}

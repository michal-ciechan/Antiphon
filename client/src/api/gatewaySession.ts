/**
 * GitHub #223: an authenticating gateway in front of Antiphon (resolved `Byoa:Gateway:Mode`
 * `header-identity`, including #208 forwarded access tokens and set-ups A–C) answers an expired
 * browser session with a non-JSON 401. The UI reloads the current page once so that gateway can
 * run its own login redirect, then shows a sign-in notice instead of reloading in a loop.
 */

/** Resolved gateway mode that means a trusted proxy sits in front of the UI (GitHub #96 / #208). */
export const HEADER_IDENTITY_GATEWAY = 'header-identity'

/** Shown when a reload did not restore the gateway session. */
export const GATEWAY_SESSION_EXPIRED_MESSAGE = 'Your session expired, sign in again'

/** At most one automatic reload inside this window. A later 401 shows the notice. */
export const GATEWAY_RELOAD_WINDOW_MS = 30_000

const MODE_KEY = 'antiphon.gatewayMode'
const RELOAD_KEY = 'antiphon.gatewayReloadAt'

let expired = false
let claimedThisDocument = false
const listeners = new Set<() => void>()

export function currentPageUrl(): string {
  return `${window.location.pathname}${window.location.search}${window.location.hash}`
}

/**
 * Send the browser to `url`. The same path, query and hash must reload: `assign` of the current URL
 * does not issue a request, so an authenticating gateway never gets to run its login redirect.
 */
export function followBrowserUrl(
  url: string,
  browse: { assign(url: string): void; reload(): void } = window.location,
): void {
  if (url === currentPageUrl()) browse.reload()
  else browse.assign(url)
}

/**
 * Remember the gateway mode learned from a successful `/api` read.
 * `authoritative` (the shell's status call) clears a mode that is no longer header-identity.
 * A missing mode leaves the stored value alone, so an older server does not forget a gateway.
 */
export function rememberGatewayMode(mode: string | null | undefined, options?: { authoritative?: boolean }): void {
  if (mode === HEADER_IDENTITY_GATEWAY) {
    sessionStorage.setItem(MODE_KEY, HEADER_IDENTITY_GATEWAY)
    return
  }
  if (options?.authoritative && mode) sessionStorage.removeItem(MODE_KEY)
}

export function behindAuthenticatingGateway(): boolean {
  try {
    return sessionStorage.getItem(MODE_KEY) === HEADER_IDENTITY_GATEWAY
  } catch {
    return false
  }
}

export function gatewaySessionExpired(): boolean {
  return expired
}

export function subscribeGatewaySession(listener: () => void): () => void {
  listeners.add(listener)
  return () => listeners.delete(listener)
}

function publish(next: boolean): void {
  if (expired === next) return
  expired = next
  for (const listener of listeners) listener()
}

/** A later successful `/api` call means the gateway session is usable again. */
export function noteGatewaySessionStillValid(): void {
  publish(false)
}

function reloadStamp(): number {
  try {
    const at = Number(sessionStorage.getItem(RELOAD_KEY) || 0)
    return Number.isFinite(at) ? at : 0
  } catch {
    return 0
  }
}

function stampReload(now: number): void {
  try {
    sessionStorage.setItem(RELOAD_KEY, String(now))
  } catch {
    // A private-mode store that throws still allows this document's one reload via claimedThisDocument.
  }
}

/**
 * Handle a 401 that is not Antiphon's `{ error: 'sign_in_required' }`.
 * Returns false when this tab has not learned it is behind a header-identity gateway (today's behaviour).
 */
export function recoverExpiredGatewaySession(navigate: (url: string) => void): boolean {
  if (!behindAuthenticatingGateway()) return false
  if (claimedThisDocument) return true
  const now = Date.now()
  const at = reloadStamp()
  if (at && now - at < GATEWAY_RELOAD_WINDOW_MS) {
    publish(true)
    return true
  }
  claimedThisDocument = true
  stampReload(now)
  navigate(currentPageUrl())
  return true
}

/** The notice button: a document reload, which the gateway can turn into its login redirect. */
export function retryGatewaySignIn(navigate: (url: string) => void = followBrowserUrl): void {
  stampReload(Date.now())
  navigate(currentPageUrl())
}

/** Test seam: a reloaded document keeps sessionStorage but drops this document's in-memory claim. */
export function resetGatewaySessionDocumentForTests(): void {
  expired = false
  claimedThisDocument = false
}

export function resetGatewaySessionForTests(): void {
  resetGatewaySessionDocumentForTests()
  listeners.clear()
  sessionStorage.removeItem(MODE_KEY)
  sessionStorage.removeItem(RELOAD_KEY)
}

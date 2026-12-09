import { beforeEach, describe, expect, it, vi } from 'vitest'
import { getByoaAuthMode } from './byoa'
import { ApiError, getApiErrorMessage, getApiFieldErrors, redirectToSignInIfRequired, resetApiClientForTests } from './client'
import {
  GATEWAY_SESSION_EXPIRED_MESSAGE,
  behindAuthenticatingGateway,
  followBrowserUrl,
  gatewaySessionExpired,
  rememberGatewayMode,
  resetGatewaySessionDocumentForTests,
  retryGatewaySignIn,
} from './gatewaySession'
import { getReviewAuthStatus } from './reviewAuth'

/**
 * Validation on this API is **422 with a PascalCase-keyed `errors` dict**, not 400 with a flat
 * message — `ValidationException` has mapped that way across the codebase all along. These pin the
 * shape the card edit/create dialogs hang their inline errors on.
 */
describe('getApiFieldErrors', () => {
  it('flattens a 422 errors dict to one message per field, keys untouched', () => {
    const error = new ApiError(422, 'Unprocessable Content', {
      title: 'One or more validation errors occurred.',
      status: 422,
      errors: {
        Description: ['Description must be at most 20,000 characters; got 20,001.'],
        Reason: ['Reason is required.', 'and a second message nobody shows'],
      },
    })

    expect(getApiFieldErrors(error)).toEqual({
      // The keys are C# member names, because that is what `nameof(request.Description)` produces.
      Description: 'Description must be at most 20,000 characters; got 20,001.',
      Reason: 'Reason is required.',
    })
  })

  it('is empty for a 409 — a concurrency conflict belongs in a notification, not on an input', () => {
    const error = new ApiError(409, 'Conflict', {
      title: 'Conflict',
      detail: 'Cannot archive a card with a live owner session.',
      status: 409,
    })

    expect(getApiFieldErrors(error)).toEqual({})
    // …and the notification path still has something to say.
    expect(getApiErrorMessage(error, 'fallback'))
      .toBe('Cannot archive a card with a live owner session.')
  })

  it('is empty for anything that is not an ApiError at all', () => {
    expect(getApiFieldErrors(new Error('offline'))).toEqual({})
    expect(getApiFieldErrors(undefined)).toEqual({})
    expect(getApiFieldErrors(new ApiError(500, 'Server Error', 'plain text body'))).toEqual({})
  })

  it('skips fields whose message array is empty or blank rather than mapping an empty string', () => {
    const error = new ApiError(422, 'Unprocessable Content', {
      errors: { Title: [], Importance: ['  '], Reason: ['Reason is required.'] },
    })

    expect(getApiFieldErrors(error)).toEqual({ Reason: 'Reason is required.' })
  })
})

describe('redirectToSignInIfRequired', () => {
  beforeEach(() => {
    resetApiClientForTests()
    window.history.pushState({}, '', '/')
  })

  it('sends the browser to sign in, and back to this page, only on a 401 sign_in_required', async () => {
    const navigate = vi.fn()
    expect(await redirectToSignInIfRequired(new Response(JSON.stringify({ title: 'Forbidden' }), { status: 403 }), navigate)).toBe(false)
    expect(await redirectToSignInIfRequired(new Response('not json', { status: 401 }), navigate)).toBe(false)
    expect(navigate).not.toHaveBeenCalled()

    // GitHub #199: a pasted transcript deep link comes back whole after sign-in, attempt and content included.
    const here = '/reviews/run-1/executions/exec-1/transcript?attempt=2&content=true'
    window.history.pushState({}, '', here)
    const required = new Response(JSON.stringify({ error: 'sign_in_required' }), { status: 401 })
    expect(await redirectToSignInIfRequired(required, navigate)).toBe(true)

    expect(navigate).toHaveBeenCalledExactlyOnceWith(`/api/review-auth/login?returnUrl=${encodeURIComponent(here)}`)
    // The caller can still read the body.
    expect(await required.json()).toEqual({ error: 'sign_in_required' })
  })

  it('reloads the same path, query and hash once on a gateway 401 when the mode is header-identity', async () => {
    rememberGatewayMode('header-identity')
    const here = '/reviews/run-1/executions/exec-1/transcript?attempt=2&content=true#findings'
    window.history.pushState({}, '', here)
    const navigate = vi.fn()
    // A fake gateway: 401, plain text, WWW-Authenticate, and a login Location the document navigation must not follow.
    const expired = new Response('OAuth flow failed.\n', {
      status: 401,
      headers: {
        'Content-Type': 'text/plain',
        'WWW-Authenticate': 'Bearer realm="gateway"',
        Location: 'https://gateway.example/oauth/authorize',
      },
    })
    expect(await redirectToSignInIfRequired(expired, navigate)).toBe(true)
    expect(navigate).toHaveBeenCalledExactlyOnceWith(here)
    expect(gatewaySessionExpired()).toBe(false)

    // Other panels failing in the same document do not navigate again.
    const again = new Response('OAuth flow failed.\n', { status: 401, headers: { 'WWW-Authenticate': 'Bearer' } })
    expect(await redirectToSignInIfRequired(again, navigate)).toBe(true)
    expect(navigate).toHaveBeenCalledOnce()
  })

  it('shows the sign-in notice instead of reloading again inside the short window', async () => {
    rememberGatewayMode('header-identity')
    const here = '/reviews?scope=All#queue'
    window.history.pushState({}, '', here)
    const navigate = vi.fn()
    expect(await redirectToSignInIfRequired(new Response('OAuth flow failed.', { status: 401 }), navigate)).toBe(true)
    expect(navigate).toHaveBeenCalledOnce()

    // The reload starts a new document: the in-memory claim is gone, the sessionStorage stamp remains.
    resetGatewaySessionDocumentForTests()
    const navigateAgain = vi.fn()
    const still = new Response(JSON.stringify({ error: 'unauthorized' }), {
      status: 401,
      headers: { 'Content-Type': 'application/json', 'WWW-Authenticate': 'Bearer' },
    })
    expect(await redirectToSignInIfRequired(still, navigateAgain)).toBe(true)
    expect(navigateAgain).not.toHaveBeenCalled()
    expect(gatewaySessionExpired()).toBe(true)
    expect(getApiErrorMessage(new ApiError(401, 'Unauthorized', 'OAuth flow failed.'), 'fallback')).toBe(
      GATEWAY_SESSION_EXPIRED_MESSAGE,
    )
  })

  it('keeps a non-JSON 401 as an error when this host is not behind a header-identity gateway', async () => {
    rememberGatewayMode('header-identity')
    rememberGatewayMode('direct', { authoritative: true })
    const navigate = vi.fn()
    const expired = new Response('OAuth flow failed.', {
      status: 401,
      headers: { 'WWW-Authenticate': 'Bearer realm="gateway"' },
    })
    expect(await redirectToSignInIfRequired(expired, navigate)).toBe(false)
    expect(navigate).not.toHaveBeenCalled()
    expect(gatewaySessionExpired()).toBe(false)
  })

  it('still uses Antiphon sign-in when the 401 is sign_in_required, even behind a gateway', async () => {
    rememberGatewayMode('header-identity')
    const here = '/reviews/run-1'
    window.history.pushState({}, '', here)
    const navigate = vi.fn()
    const required = new Response(JSON.stringify({ error: 'sign_in_required' }), { status: 401 })
    expect(await redirectToSignInIfRequired(required, navigate)).toBe(true)
    expect(navigate).toHaveBeenCalledExactlyOnceWith(`/api/review-auth/login?returnUrl=${encodeURIComponent(here)}`)
  })

  it('the sign-in button sends the browser to the same page so the gateway can redirect', () => {
    const here = '/reviews/run-1?tab=findings#note'
    window.history.pushState({}, '', here)
    const navigate = vi.fn()
    retryGatewaySignIn(navigate)
    expect(navigate).toHaveBeenCalledExactlyOnceWith(here)
  })

  it('reloads the document when the gateway target is the page already open', () => {
    window.history.pushState({}, '', '/reviews?scope=All#queue')
    const browse = { assign: vi.fn(), reload: vi.fn() }
    followBrowserUrl('/reviews?scope=All#queue', browse)
    expect(browse.reload).toHaveBeenCalledOnce()
    expect(browse.assign).not.toHaveBeenCalled()
    followBrowserUrl('/api/review-auth/login?returnUrl=%2Freviews', browse)
    expect(browse.assign).toHaveBeenCalledExactlyOnceWith('/api/review-auth/login?returnUrl=%2Freviews')
  })

  it('learns header-identity from review-auth status, and from a forwarded gateway token', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input)
        const body = url.endsWith('/review-auth/status')
          ? { mode: 'None', signedIn: false, login: null, displayName: null, gatewayMode: 'header-identity' }
          : { mode: 'direct', forwardedAccessToken: true }
        return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }),
    )
    try {
      await getReviewAuthStatus()
      expect(behindAuthenticatingGateway()).toBe(true)

      sessionStorage.removeItem('antiphon.gatewayMode')
      expect(behindAuthenticatingGateway()).toBe(false)
      await getByoaAuthMode()
      expect(behindAuthenticatingGateway()).toBe(true)
    } finally {
      vi.unstubAllGlobals()
    }
  })

  it('forgets the gateway when status reports another mode', async () => {
    rememberGatewayMode('header-identity')
    vi.stubGlobal(
      'fetch',
      vi.fn(
        async () =>
          new Response(
            JSON.stringify({ mode: 'None', signedIn: false, login: null, displayName: null, gatewayMode: 'direct' }),
            { status: 200, headers: { 'Content-Type': 'application/json' } },
          ),
      ),
    )
    try {
      await getReviewAuthStatus()
      expect(behindAuthenticatingGateway()).toBe(false)
    } finally {
      vi.unstubAllGlobals()
    }
  })
})

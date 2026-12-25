/**
 * Answers `/api` calls inside a story, for the pages that call the API directly rather than through a query a story can seed.
 *
 * `stubApi(routes)` replaces `window.fetch` until the story unmounts. Use it as a story's (or meta's) `beforeEach`, whose returned
 * function Storybook runs as the cleanup:
 *
 *   beforeEach: () => stubApi({ 'GET /api/review-costs': COSTS, 'POST /api/review-costs/export': () => ({ ok: true }) })
 *
 * A key is `METHOD /path`. A path segment starting with `:` matches anything, and the first matching key wins. A value is the JSON
 * body, or a function that gets the match and returns one. Use `status(code, body)` for an error and `NEVER` for a call that never
 * answers (the loading state). An `/api` call no key matches gets a 404 and a console warning naming the missing key, so a story
 * can never reach a real server. Anything outside `/api` goes through untouched.
 */

export interface StubCall {
  url: URL
  /** The `:name` segments of the key, by name. */
  params: Record<string, string>
  /** The parsed JSON request body, when there is one. */
  body: unknown
}

// Written out rather than `unknown`, which would swallow the function and leave its argument untyped.
// eslint-disable-next-line @typescript-eslint/no-empty-object-type
type StubReply = {} | null | undefined | ((call: StubCall) => unknown)
export type StubRoutes = Record<string, StubReply>

/** The call never answers: shows the loading state. */
export const NEVER = Symbol('never answers')

class StubStatus {
  readonly code: number
  readonly body: unknown
  constructor(code: number, body: unknown) {
    this.code = code
    this.body = body
  }
}

/** An error answer: problem details by default, the way the server sends them. */
export function status(code: number, body: unknown = { title: 'The request failed' }): StubStatus {
  return new StubStatus(code, body)
}

export function matchRoute(key: string, method: string, pathname: string): Record<string, string> | null {
  const [keyMethod, keyPath] = key.split(' ')
  if (keyMethod !== method || !keyPath) return null
  const want = keyPath.split('/')
  const got = pathname.split('/')
  if (want.length !== got.length) return null
  const params: Record<string, string> = {}
  for (let i = 0; i < want.length; i++) {
    if (want[i].startsWith(':')) params[want[i].slice(1)] = decodeURIComponent(got[i])
    else if (want[i] !== got[i]) return null
  }
  return params
}

function json(code: number, body: unknown): Response {
  if (code === 204 || body === undefined) return new Response(null, { status: code === 200 ? 204 : code })
  return new Response(JSON.stringify(body), { status: code, headers: { 'Content-Type': 'application/json' } })
}

export function stubApi(routes: StubRoutes): () => void {
  const real = window.fetch
  const stub: typeof window.fetch = async (input, init) => {
    const raw = typeof input === 'string' ? input : input instanceof URL ? input.href : input.url
    const url = new URL(raw, window.location.origin)
    if (!url.pathname.startsWith('/api')) return real(input, init)
    const method = (init?.method ?? (input instanceof Request ? input.method : 'GET')).toUpperCase()
    for (const [key, reply] of Object.entries(routes)) {
      const params = matchRoute(key, method, url.pathname)
      if (!params) continue
      const body = typeof init?.body === 'string' ? (JSON.parse(init.body) as unknown) : undefined
      const answer = typeof reply === 'function' ? (reply as (call: StubCall) => unknown)({ url, params, body }) : reply
      if (answer === NEVER) return new Promise<Response>(() => {})
      if (answer instanceof StubStatus) return json(answer.code, answer.body)
      return json(200, answer)
    }
    console.warn(`stubApi: no route for "${method} ${url.pathname}" (answered 404)`)
    return json(404, { title: `This story has no answer for ${method} ${url.pathname}` })
  }
  window.fetch = stub
  return () => {
    if (window.fetch === stub) window.fetch = real
  }
}

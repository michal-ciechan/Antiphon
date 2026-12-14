import { describe, expect, it } from 'vitest'
import type { ByoaAuthModeDto } from '../../api/byoa'
import { BYOA_CONTEXT_SCHEMA, mergeByoaContext, type ByoaPageContribution } from './byoaContext'
import { buildByoaJson, buildByoaPrompt, formatByoaSize, type ByoaPromptOptions } from './byoaPrompt'

/** GitHub #113: the copied prompt and JSON: toggles, size, the instruction block, and no key unless one was made. */

const KEY_SHAPE = /byoa_[A-Za-z0-9_-]{43}/

const page: ByoaPageContribution = {
  area: 'reviews',
  title: 'Review run: octo/repo #42',
  route: '/reviews/:runId',
  guide: 'reviews',
  tab: 'findings',
  filters: { repo: 'octo/repo', q: null },
  ids: { runId: 'run-1', headSha: 'abc123' },
  visible: { status: 'AtGate', stage: 'HumanGate', round: 2, openGate: 'Merge gate (MergeGate, gate g-1)' },
  errors: ['Could not refresh the run'],
  items: [
    { kind: 'finding', id: 'f-2', label: 'F2 Minor: unused import', fields: { severity: 'Minor' }, body: 'VISIBLE-BODY', diff: '@@ -1 +1 @@\n-a\n+b' },
  ],
  links: [{ label: 'This run', href: '/reviews/run-1' }],
  apiRoutes: [{ method: 'GET', path: '/api/review-runs/run-1', description: 'the run', scope: 'reviews.read' }],
}

const selection = {
  items: [
    { kind: 'finding', id: 'f-1', label: 'F1 Blocker: SQL injection', fields: { severity: 'Blocker', location: 'src/db.ts:10' }, body: 'SELECTED-BODY', diff: '@@ -10 +10 @@\n-x\n+y' },
  ],
  apiRoutes: [{ method: 'POST' as const, path: '/api/review-findings/f-1/responses', description: 'respond', scope: 'reviews.write' }],
}

const context = mergeByoaContext(page, [selection], { pathname: '/reviews/run-1', search: '?tab=findings' }, 'https://antiphon.example')

function options(overrides: Partial<ByoaPromptOptions> = {}): ByoaPromptOptions {
  return { includeBodies: true, includeDiffs: false, selectedOnly: false, baseUrl: 'https://antiphon.example', login: 'alice', ...overrides }
}

describe('byoa prompt', () => {
  it('merges the page and the selection into one schema with an absolute address', () => {
    expect(context.schema).toBe(BYOA_CONTEXT_SCHEMA)
    expect(context.page.url).toBe('https://antiphon.example/reviews/run-1?tab=findings')
    expect(context.selection.map((i) => i.id)).toEqual(['f-1'])
    expect(context.apiRoutes.map((r) => r.path)).toEqual(['/api/review-runs/run-1', '/api/review-findings/f-1/responses'])
  })

  it('has the instruction block, the state, the selection, ids, links and routes, and no key', () => {
    const text = buildByoaPrompt(context, options())
    expect(text).toContain('## About Antiphon')
    expect(text).toContain('X-Antiphon-Api-Key: $ANTIPHON_API_KEY')
    expect(text).toContain('Do not approve, decide a gate')
    expect(text).toContain('https://antiphon.example/byoa/reviews.md')
    expect(text).toContain('- tab: findings')
    expect(text).toContain('- filters: repo=octo/repo')
    expect(text).toContain('runId=run-1')
    expect(text).toContain('- openGate: Merge gate (MergeGate, gate g-1)')
    expect(text).toContain('- Could not refresh the run')
    expect(text).toContain('finding: F1 Blocker: SQL injection (id f-1)')
    expect(text).toContain('- This run: https://antiphon.example/reviews/run-1')
    expect(text).toContain('- GET https://antiphon.example/api/review-runs/run-1: the run (scope reviews.read)')
    expect(text).not.toMatch(KEY_SHAPE)
    expect(buildByoaJson(context, options())).not.toMatch(KEY_SHAPE)
  })

  it('bodies, diffs and selected-only toggles change exactly what is included', () => {
    const plain = buildByoaPrompt(context, options({ includeBodies: false }))
    expect(plain).not.toContain('SELECTED-BODY')
    expect(plain).not.toContain('VISIBLE-BODY')
    expect(plain).not.toContain('```diff')
    expect(plain).toContain('Bodies (finding bodies, summaries, descriptions) are left out')

    const withDiffs = buildByoaPrompt(context, options({ includeDiffs: true }))
    expect(withDiffs).toContain('```diff')
    expect(withDiffs).toContain('SELECTED-BODY')

    const selectedOnly = buildByoaPrompt(context, options({ selectedOnly: true }))
    expect(selectedOnly).toContain('SELECTED-BODY')
    expect(selectedOnly).not.toContain('F2 Minor: unused import')
    expect(selectedOnly).toContain('1 visible item(s) are left out')

    const json = JSON.parse(buildByoaJson(context, options({ selectedOnly: true, includeBodies: false })))
    expect(json.schema).toBe(BYOA_CONTEXT_SCHEMA)
    expect(json.items).toEqual([])
    expect(json.selection[0].body).toBeUndefined()
    expect(json.auth.environmentVariable).toBe('ANTIPHON_API_KEY')
    expect(json.auth.oneOffKey).toBeUndefined()
  })

  it('includes a short-lived key only when one was made, and says to keep it in the environment', () => {
    const secret = 'byoa_' + 'A'.repeat(43)
    const text = buildByoaPrompt(context, options({ oneOffKey: { secret, scopes: ['reviews.read'], expiresAt: '2026-12-03T12:00:00Z' } }))
    expect(text).toContain(`export ANTIPHON_API_KEY='${secret}'`)
    expect(text).toContain('never write it to a file')
    const json = JSON.parse(buildByoaJson(context, options({ oneOffKey: { secret, scopes: ['reviews.read'], expiresAt: null } })))
    expect(json.auth.oneOffKey.value).toBe(secret)
  })

  it('behind a gateway that does not pass keys, shows the device-flow command and never a key', () => {
    const auth: ByoaAuthModeDto = {
      mode: 'header-identity',
      keyHeader: 'X-Antiphon-Api-Key',
      keyEnvironmentVariable: 'ANTIPHON_API_KEY',
      keysReachApp: false,
      deviceFlowCommand: 'antiphon-token --device',
      tokenHeader: 'Authorization',
      tokenEnvironmentVariable: 'ANTIPHON_TOKEN',
      baseUrl: null,
      viewerLogin: 'alice',
      keyAuthenticated: false,
    }
    const secret = 'byoa_' + 'B'.repeat(43)
    const text = buildByoaPrompt(context, options({ auth, oneOffKey: { secret, scopes: ['reviews.read'], expiresAt: null } }))
    expect(text).toContain('antiphon-token --device')
    expect(text).toContain('Authorization: Bearer $ANTIPHON_TOKEN')
    expect(text).not.toContain(secret)
    const json = JSON.parse(buildByoaJson(context, options({ auth })))
    expect(json.auth.header).toBe('Authorization')
    expect(json.auth.deviceFlowCommand).toBe('antiphon-token --device')
  })

  it('GitHub #208: a one-off key states its expiry and how to refresh', () => {
    const secret = 'byoa_' + 'C'.repeat(43)
    const text = buildByoaPrompt(context, options({ oneOffKey: { secret, scopes: ['reviews.read'], expiresAt: '2026-12-03T12:00:00Z' } }))
    expect(text).toContain('It expires at 2026-12-03T12:00:00Z.')
    expect(text).toContain('copy this page again from Antiphon')
  })

  it('GitHub #208: behind a gateway, an opt-in credential goes in ANTIPHON_TOKEN with its expiry and refresh, and nowhere without opt-in', () => {
    const auth: ByoaAuthModeDto = {
      mode: 'header-identity',
      keyHeader: 'X-Antiphon-Api-Key',
      keyEnvironmentVariable: 'ANTIPHON_API_KEY',
      keysReachApp: false,
      deviceFlowCommand: 'antiphon-token --device',
      tokenHeader: 'Authorization',
      tokenEnvironmentVariable: 'ANTIPHON_TOKEN',
      baseUrl: null,
      viewerLogin: 'alice',
      keyAuthenticated: false,
      gatewaySetup: 'C',
      credentialSource: 'token-command',
    }
    const token = 'fake-gateway-test-token'
    const gatewayCredential = { token, header: 'Authorization', scheme: 'Bearer', source: 'token-command', scope: 'antiphon.read', expiresAt: '2026-12-08T10:15:00Z' }
    expect(buildByoaPrompt(context, options({ auth }))).not.toContain(token)

    const text = buildByoaPrompt(context, options({ auth, gatewayCredential }))
    expect(text).toContain(`export ANTIPHON_TOKEN='${token}'`)
    expect(text).toContain('Authorization: Bearer $ANTIPHON_TOKEN')
    expect(text).toContain("minted by the instance's token command; scope: antiphon.read; expires 2026-12-08T10:15:00Z")
    expect(text).toContain('It expires at 2026-12-08T10:15:00Z. After that requests answer 401')
    expect(text).toContain('or run `antiphon-token --device`')

    const json = JSON.parse(buildByoaJson(context, options({ auth, gatewayCredential })))
    expect(json.auth.gatewayCredential.value).toBe(token)
    expect(json.auth.gatewayCredential.expiresAt).toBe('2026-12-08T10:15:00Z')
    expect(json.auth.headers.Authorization).toBe('Bearer $ANTIPHON_TOKEN')
    expect(json.auth.refresh).toContain('antiphon-token --device')
    // Where keys reach the app, a gateway credential is never copied.
    expect(buildByoaPrompt(context, options({ gatewayCredential }))).not.toContain(token)
  })

  it('without a proxy, sends the key in X-Antiphon-Api-Key and names the agent in X-Antiphon-Agent', () => {
    const text = buildByoaPrompt(context, options())
    expect(text).toContain('X-Antiphon-Api-Key: $ANTIPHON_API_KEY')
    expect(text).toContain('X-Antiphon-Agent: <your agent name, e.g. codex or claude-code>')
    expect(text).not.toContain('behind a proxy')
    expect(text).not.toContain('Authorization:')
    const json = JSON.parse(buildByoaJson(context, options()))
    expect(json.auth.proxyAuthorizationScheme).toBeNull()
    expect(json.auth.headers).toEqual({
      'X-Antiphon-Api-Key': '$ANTIPHON_API_KEY',
      'X-Antiphon-Agent': '<your agent name, e.g. codex or claude-code>',
    })
  })

  it('behind a proxy that authenticates with Authorization, sends that header and the key in X-Antiphon-Api-Key', () => {
    const auth: ByoaAuthModeDto = {
      mode: 'direct',
      keyHeader: 'X-Antiphon-Api-Key',
      keyEnvironmentVariable: 'ANTIPHON_API_KEY',
      keysReachApp: true,
      deviceFlowCommand: null,
      tokenHeader: 'Authorization',
      tokenEnvironmentVariable: 'ANTIPHON_TOKEN',
      baseUrl: null,
      viewerLogin: 'alice',
      keyAuthenticated: false,
      proxyAuthorizationScheme: 'Negotiate',
    }
    const text = buildByoaPrompt(context, options({ auth }))
    expect(text).toContain('behind a proxy that authenticates with the `Authorization` header (scheme Negotiate)')
    expect(text).toContain("the same header the person's browser sent for this page")
    expect(text).toContain('Authorization: Negotiate $ANTIPHON_TOKEN')
    expect(text).toContain('ask the person how they get one')
    expect(text).toContain('Never ask the person to paste it into this conversation')
    expect(text).toContain('X-Antiphon-Api-Key: $ANTIPHON_API_KEY')
    expect(text).toContain('never in `Authorization`')
    expect(text).toContain('X-Antiphon-Agent: <your agent name, e.g. codex or claude-code>')
    // Only the scheme is known: no credential follows it anywhere but the environment-variable template.
    expect(text).not.toMatch(/Negotiate (?!\$ANTIPHON_TOKEN|…)\S/)
    expect(text).not.toMatch(KEY_SHAPE)

    const withCommand = buildByoaPrompt(context, options({ auth: { ...auth, deviceFlowCommand: 'corp-sso token' } }))
    expect(withCommand).toContain('run `corp-sso token`')

    const json = JSON.parse(buildByoaJson(context, options({ auth })))
    expect(json.auth.proxyAuthorizationScheme).toBe('Negotiate')
    expect(json.auth.tokenEnvironmentVariable).toBe('ANTIPHON_TOKEN')
    expect(json.auth.headers).toEqual({
      Authorization: 'Negotiate $ANTIPHON_TOKEN',
      'X-Antiphon-Api-Key': '$ANTIPHON_API_KEY',
      'X-Antiphon-Agent': '<your agent name, e.g. codex or claude-code>',
    })
  })

  it('behind a gateway that does not pass keys, uses the detected scheme instead of Bearer', () => {
    const auth: ByoaAuthModeDto = {
      mode: 'header-identity',
      keyHeader: 'X-Antiphon-Api-Key',
      keyEnvironmentVariable: 'ANTIPHON_API_KEY',
      keysReachApp: false,
      deviceFlowCommand: 'antiphon-token --device',
      tokenHeader: 'Authorization',
      tokenEnvironmentVariable: 'ANTIPHON_TOKEN',
      baseUrl: null,
      viewerLogin: 'alice',
      keyAuthenticated: false,
      proxyAuthorizationScheme: 'Negotiate',
    }
    const text = buildByoaPrompt(context, options({ auth }))
    expect(text).toContain('Authorization: Negotiate $ANTIPHON_TOKEN')
    expect(text).not.toContain('Bearer $ANTIPHON_TOKEN')
    expect(JSON.parse(buildByoaJson(context, options({ auth }))).auth.headers.Authorization).toBe('Negotiate $ANTIPHON_TOKEN')
  })

  it('reports the size in bytes and approximate tokens', () => {
    expect(formatByoaSize('abcd')).toBe('4 B · ~1 tokens')
    expect(formatByoaSize('x'.repeat(4096))).toBe('4.0 KB · ~1.0k tokens')
    const small = formatByoaSize(buildByoaPrompt(context, options({ includeBodies: false })))
    const large = formatByoaSize(buildByoaPrompt(context, options({ includeBodies: true, includeDiffs: true })))
    expect(small).not.toBe(large)
  })

  it('a page that contributed nothing still gives its address and says so', () => {
    const bare = mergeByoaContext(null, [], { pathname: '/hosts', search: '' }, 'https://antiphon.example')
    const text = buildByoaPrompt(bare, options())
    expect(text).toContain('- address: https://antiphon.example/hosts')
    expect(text).toContain('This page contributes no BYOA context yet')
  })

  it('lists the view state the address carries, the deck slide included (GitHub #265)', () => {
    const run = mergeByoaContext(null, [], { pathname: '/reviews/run-1', search: '?tab=trace&sessions=1&layout=cost', hash: '#/3' },
      'https://antiphon.example')
    expect(run.urlState).toEqual({ tab: 'trace', sessions: '1', layout: 'cost', '#': '/3' })
    const text = buildByoaPrompt(run, options())
    expect(text).toContain('- address: https://antiphon.example/reviews/run-1?tab=trace&sessions=1&layout=cost#/3')
    expect(text).toContain('- view state in the address: tab=trace; sessions=1; layout=cost; #=/3')
    expect(buildByoaPrompt(mergeByoaContext(null, [], { pathname: '/hosts', search: '' }, 'https://antiphon.example'), options()))
      .not.toContain('view state in the address')
  })
})

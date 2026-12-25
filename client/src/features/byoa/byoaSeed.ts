import type { ByoaKeyDto, ByoaKeyRequestDto, ByoaScopeDto } from '../../api/byoa'
import { useByoaContextStore, useByoaUiStore, type ByoaPageContribution, type ByoaSelectionContribution } from './byoaContext'

/** Story data for the BYOA drawer, keys and guide pages. Key prefixes are words, never key-shaped values. Dates are fixed. */

/** Closes the drawer and forgets what a page said about itself, so one story's page never shows up in the next. */
export function byoaContextReset(): void {
  useByoaUiStore.setState({ opened: false })
  useByoaContextStore.setState({ page: null, selections: {} })
}

/** What the review run page tells the drawer: a run at its gate with four open findings. */
export const RUN_CONTEXT: ByoaPageContribution = {
  area: 'reviews', title: 'Review run: lumen/payments-api #612', route: '/reviews/:runId', guide: 'reviews', tab: 'findings',
  filters: { severity: ['Blocker', 'Major'] },
  ids: { runId: 'run-612' },
  visible: { status: 'AtGate', stage: 'HumanGate', round: 2, openFindings: 4, openBlockers: 1 },
  items: [
    {
      kind: 'finding', id: 'f-2', label: 'F2 Major: the retry sleeps while holding the row lock',
      fields: { severity: 'Major', file: 'src/Ledger/Settle.cs', line: 88 },
      body: 'SettleAsync waits 5 seconds between attempts inside the transaction, so every other payout on this account waits too.',
    },
    {
      kind: 'finding', id: 'f-3', label: 'F3 Minor: the metric is named after the old writer',
      fields: { severity: 'Minor', file: 'src/Ledger/Metrics.cs', line: 12 },
      body: 'ledger_writer_append_total still counts settles.',
    },
  ],
  links: [{ label: 'The run', href: '/reviews/run-612' }],
  apiRoutes: [
    { method: 'GET', path: '/api/review-runs/run-612', description: 'the run with its rounds and findings', scope: 'reviews.read' },
    { method: 'POST', path: '/api/review-findings/f-1/comments', description: 'reply on a finding', scope: 'reviews.write' },
  ],
}

/** The finding the person has open beside the drawer. */
export const RUN_SELECTION: ByoaSelectionContribution = {
  items: [
    {
      kind: 'finding', id: 'f-1', label: 'F1 Blocker: a settled entry can be written twice',
      fields: { severity: 'Blocker', file: 'src/Ledger/Writer.cs', line: 141 },
      body: 'AppendAsync checks for the entry and then inserts it in a second statement. Two workers can both pass the check.',
      diff: '@@ -139,3 +139,4 @@\n   if (await ExistsAsync(entry.Id)) return;\n-  await InsertAsync(entry);\n'
        + '+  await InsertAsync(entry with { Settled = true });',
    },
  ],
}

const key = (id: string, name: string, scopes: string[], extra: Partial<ByoaKeyDto> = {}): ByoaKeyDto => ({
  id, name, prefix: id, scopes, ownerLogin: 'asmith', ownerDisplayName: 'Alice Smith', rateLimitPerMinute: 120, oneOff: false,
  createdAt: '2026-12-02T09:12:00Z', expiresAt: '2027-01-01T09:12:00Z', revokedAt: null, lastUsedAt: '2026-12-21T17:04:00Z',
  requestCount: 212,
  status: 'active', ...extra,
})

/** Four keys: a broad one in daily use, one that may approve, a one-off that ran out, and one revoked. */
export const KEYS: ByoaKeyDto[] = [
  key('laptop', 'laptop claude code', ['cards.read', 'cards.write', 'agents.read', 'agents.write', 'reviews.read', 'reviews.write',
    'schedules.read']),
  key('helper', 'review helper', ['reviews.read', 'reviews.write', 'reviews.approve'],
    { requestCount: 37, lastUsedAt: '2026-12-20T18:02:00Z' }),
  key('oneoff', 'one-off: Review run: lumen/payments-api #612', ['reviews.read'], {
    oneOff: true, status: 'expired', expiresAt: '2026-12-18T12:00:00Z', createdAt: '2026-12-18T11:00:00Z', requestCount: 9,
    lastUsedAt: '2026-12-18T11:20:00Z',
  }),
  key('oldci', 'ci suite gate', ['experiments.read', 'experiments.run'], {
    status: 'revoked', revokedAt: '2026-12-11T08:00:00Z', requestCount: 640, lastUsedAt: '2026-12-11T07:58:00Z', rateLimitPerMinute: 30,
  }),
]

const scope = (name: string, description: string): ByoaScopeDto => ({ name, area: name.split('.')[0], description, routes: [] })
export const SCOPES: ByoaScopeDto[] = [
  scope('reviews.read', 'Read review runs, findings and gates'),
  scope('reviews.write', 'Comment, resolve and dismiss findings'),
  scope('reviews.approve', 'Decide gates as you'),
  scope('cards.read', 'Read boards and cards'),
  scope('cards.write', 'Create, edit and move cards'),
  scope('agents.read', 'Read agents and sessions'),
  scope('agents.write', 'Message, start and stop agents'),
]

const request = (n: number, method: string, path: string, extra: Partial<ByoaKeyRequestDto> = {}): ByoaKeyRequestDto => ({
  id: `req-${n}`, keyId: 'helper', keyName: 'review helper', keyPrefix: 'helper', ownerLogin: 'asmith', method, path, statusCode: 200,
  scope: 'reviews.read', outcome: 'allowed', reviewRunId: 'run-612', at: `2026-12-20T18:0${n}:00Z`, durationMs: 40, agent: 'claude-code',
  ...extra,
})

/** What the review helper key did: two reads, a reply, and a board write its scopes do not allow. */
export const KEY_REQUESTS: ByoaKeyRequestDto[] = [
  request(4, 'POST', '/api/cards', { statusCode: 403, outcome: 'scope_denied', scope: 'cards.write' }),
  request(3, 'POST', '/api/review-findings/f-1/comments', { statusCode: 201, scope: 'reviews.write' }),
  request(2, 'GET', '/api/review-runs/run-612/findings'),
  request(1, 'GET', '/api/review-runs/run-612', { agent: null }),
]

export const GUIDE_MARKDOWN = [
  '# BYOA guide: reviews',
  '',
  'Read review runs, their findings and gates, and answer them, as the person whose key you hold.',
  '',
  '## Find a run',
  '',
  '```http',
  'GET https://antiphon.example/api/review-runs?repo=lumen/payments-api&pr=612',
  '```',
  '',
  'The newest run is first. `status` says where it is; `AtGate` means a person has to decide.',
  '',
  '## Work the findings',
  '',
  '| What | Call | Scope |',
  '| --- | --- | --- |',
  '| List findings | `GET /api/review-runs/{id}/findings` | reviews.read |',
  '| Reply | `POST /api/review-findings/{id}/comments` | reviews.write |',
  '| Decide a gate | `POST /api/review-gates/{id}/decide` | reviews.approve |',
  '',
  '## Rules',
  '',
  '- Do not decide a gate unless the person asked for that decision.',
  '- Stop and say so when a call answers 403: the key does not have the scope.',
].join('\n')

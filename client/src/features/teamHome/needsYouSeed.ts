import type { AskDto, InboxItemDto } from '../../api/asks'
import type { NeedsMeActionDto, NeedsMeDto, NeedsMeItemDto, NeedsMeKind } from '../../api/teamHome'
import { PEOPLE_ROUTES } from '../../shared/chromeSeed'
import type { StubRoutes } from '../../stories/support/stubApi'
import { ago, NOW } from '../agents/agentsSeed'
import { attentionOf, attentionRoutes, CENSUS_ROW, ROWS } from '../attention/attentionSeed'
import { QUESTION } from '../board/cardSeed'
import type { NeedsYouItem } from './needsYouModel'

/** Story data for the longest list a tech lead opens after a day off, and for the pages that become part of it. */

const act = (kind: string, label: string, url: string, extra: Partial<NeedsMeActionDto> = {}): NeedsMeActionDto => ({
  kind, label, method: 'POST', url, needsText: false, body: null, textField: null, choiceField: null, choices: null, ...extra,
})

function item(id: string, source: string, kind: NeedsMeKind, title: string, detail: string, minutes: number, action: NeedsMeActionDto,
  extra: Partial<NeedsYouItem> = {}): NeedsYouItem {
  return {
    id, source, kind, title, detail, link: '/reviews/run-612', since: ago(minutes), slaState: null, repo: null, team: null, owner: null,
    audience: 'me', primaryAction: action, actions: [action], ...extra,
  }
}

const approve = (id: string) => act('approve-gate', 'Approve', `/api/review-gates/${id}/decision`, { body: { decision: 'Approve' } })
const take = (id: string) => act('take-gate', 'Take', `/api/review-gates/${id}/assign`, { body: { login: 'asmith' } })
const decide = (id: string) => act('decide-card', 'Decide', `/api/needs-me/cards/${id}/decide`, { needsText: true, textField: 'answer' })
const reply = (id: string) => act('reply-task', 'Reply', `/api/agent-tasks/${id}/reply`, { needsText: true, textField: 'message',
  body: { origin: 'Human' } })
const answer = (id: string) => act('answer-ask', 'Answer', `/api/asks/${id}/act`, {
  body: { version: 2, channel: 'inbox' }, choiceField: 'actionId', textField: 'reason',
  choices: [
    { id: 'accept', label: 'Accept', needsText: false }, { id: 'reject', label: 'Reject', needsText: true },
    { id: 'explain', label: 'Explain', needsText: false }, { id: 'defer', label: 'Not now', needsText: true },
    { id: 'help', label: 'Help', needsText: false },
  ],
})

const gate = (n: number, title: string, detail: string, minutes: number, extra: Partial<NeedsYouItem> = {}) =>
  item(`gate:g${n}`, 'ReviewGate', 'Code', title, detail, minutes, approve(`g${n}`), { repo: `payments-api#${n}`, team: 'payments-core',
    ...extra })
const free = (n: number, repo: string, title: string, detail: string, minutes: number, extra: Partial<NeedsYouItem> = {}) =>
  item(`gate:t${n}`, 'ReviewGate', 'Code', title, detail, minutes, take(`t${n}`), { repo: `${repo}#${n}`, team: 'payments-core',
    audience: 'team', ...extra })
const fix = (n: number, title: string, detail: string, minutes: number) => {
  const send = act('send-to-fix', 'Send an agent', `/api/changes/runs/r${n}/fix`)
  return item(`change:r${n}`, 'MyChange', 'Code', title, detail, minutes, send, { repo: `payments-api#${n}` })
}

export const VERY_BUSY_ITEMS: NeedsYouItem[] = [
  gate(617, 'Hotfix: correct VAT rounding on invoices',
    '1 nit open, checks passed. It names you: src/Invoices/** needs somebody from payments-core.', 366,
    { slaState: 'Breached' }),
  gate(604, 'Webhooks: retry delivery with jittered backoff', 'Three rounds without a person, 1 minor open.', 200, { slaState: 'Warn' }),
  item('architecture:612', 'Architecture', 'Architecture', 'Split the ledger writer into append and settle',
    'It changes src/Ledger/Writer.cs, which always needs a person.', 95,
    act('approve-architecture', 'Approve', '/api/changes/architecture'), { repo: 'payments-api#612', team: 'payments-core' }),
  gate(640, 'Payout table: sort by amount', '3 screens changed, 1 flagged by the layout check.', 40, { kind: 'UI',
    repo: 'web-portal#640' }),
  fix(596, 'Refunds: zero-decimal currencies', '1 major and 2 minor findings are open.', 180),
  fix(588, 'Refund reasons: publish the enum', 'build and integration-tests failed after your last push.', 52),
  item('failure:599', 'Shipped', 'Failure', 'Ledger totals are off by a cent after 4.18',
    'The release check failed on staging 3 minutes after your change went out.', 75,
    act('open', 'Open', '/changes', { method: null }), { repo: 'payments-api#599' }),
  item('ask:a1', 'Ask', 'Question', 'Rename the settlement job?',
    'The agent wants to rename SettleJob to LedgerSettlementJob across 14 files.', 8, answer('a1'),
    { repo: 'payments-api', owner: 'asmith', link: '/inbox' }),
  item('task:t1', 'AgentQuestion', 'Question', 'Split LedgerWriter into append and settle', 'Which branch should this land on?', 130,
    reply('t1'), {
    owner: 'asmith', link: '/orchestrator?tab=delegations&task=t1',
    question: 'Which branch should this land on?\n1. main: it ships with the next release on Thursday.\n2. release/2026.12: it ships '
      + 'tonight, and needs a second approval.',
  }),
  item('task:t2', 'AgentQuestion', 'Question', 'Add retries to the settlement job',
    'How many times should a settlement retry before it gives up, and should it page somebody when it does?', 22, reply('t2'),
    { owner: 'asmith', link: '/orchestrator?tab=delegations&task=t2' }),
  item('card:422', 'CardDecision', 'Decision', 'CARD-0422 Take back the double payouts', QUESTION.split('\n')[0], 600, decide('422'),
    { owner: 'asmith', link: '/boards/b1?card=422', question: QUESTION }),
  item('card:431', 'CardDecision', 'Decision', 'CARD-0431 Drop support for the v1 webhook format',
    'Three customers still send v1 webhooks. Do we switch it off on 1 January, or give them until March?', 1_520, decide('431'),
      { owner: 'asmith', link: '/boards/b1?card=431' }),
  item('watch:w1', 'HealthWatch', 'Rollback', 'Roll back payments-api 4.18 in production?',
    'Errors are at 2.4%, against 0.3% before the release, for 12 minutes.', 12,
    act('decide', 'Roll back', '/api/rollbacks/w1/approve'), { repo: 'payments-api', slaState: 'Breached' }),
  item('promote:p1', 'Promotion', 'Promote', 'Send payments-api 4.19 to production', 'All 6 checks passed on beta 3 hours ago.', 180,
    act('promote', 'Promote', '/api/promotions/p1/approve'),
    { repo: 'payments-api' }),
  free(609, 'payments-api', 'Drop legacy settlement_v1 table', 'A migration that cannot be undone.', 340, { slaState: 'Breached' }),
  free(3036, 'payments-api', 'Webhooks: drop unknown event versions', '1 minor open.', 780, { slaState: 'Breached' }),
  free(3008, 'payments-api', 'Alerts: page on a stuck settlement', '1 major and 3 minor open.', 770, { slaState: 'Breached' }),
  free(618, 'payments-api', 'Ledger: reconcile partial refunds nightly',
    'The author disputed a finding twice, and it was held both times.', 72),
  free(3020, 'ledger-jobs', 'Ledger: post reversals in batches', 'Clean, and waiting for an approval.', 156),
  free(3024, 'ledger-jobs', 'Runner: drain sessions before an upgrade', '1 major and 3 minor open.', 540, { slaState: 'Breached' }),
  free(3028, 'payments-api', 'Refund limits per merchant and per day, with an override for support agents', '2 minor open.', 31),
  free(3032, 'payments-api', 'Invoices: add the tax point date', '2 minor open.', 420, { slaState: 'Breached' }),
  free(2284, 'web-portal', 'Checkout: persist the cart across sessions', 'It has no owner team.', 120, { audience: 'unowned', team: null }),
  item('job:j1', 'Schedule', 'JobFailed', 'Nightly ledger reconciliation failed',
    'It stopped after 14 minutes: 3 accounts differ by more than a cent.', 420,
    act('open', 'Open', '/schedules?schedule=nightly', { method: null }), { link: '/schedules?schedule=nightly' }),
  item('shipped:s1', 'Shipped', 'Shipped', 'Payout CSV export is in production', 'payments-api 4.18', 125, act('seen', 'Got it',
    '/api/shipped/s1/seen')),
  item('report:r1', 'Schedule', 'JobReport', 'Weekly dependency report', '4 packages are out of date, none with a known hole.', 300,
    act('open', 'Open', '/schedules?schedule=weekly', { method: null })),
]

const FLEET = [...ROWS.filter((r) => r.kind !== 'BlockedQuestion' && r.kind !== 'CardNeedsDecision'), CENSUS_ROW]

const NOTES: InboxItemDto[] = [
  { id: 'n1', kind: 'grill-invite', title: 'Hugo Martin asks you to question a design: Outbox transport', body: 'Before it is built.',
    link: '/thread/c1', cardId: null,
    sourceId: null, createdAt: ago(48), readAt: null },
  { id: 'n2', kind: 'disagreement', title: 'Two reviewers disagree on payments-api 412', body: 'Whether the ledger writer needs a lock.',
    link: '/reviews', cardId: null,
    sourceId: null, createdAt: ago(900), readAt: ago(800) },
]

const answered: AskDto = {
  id: 'a0', version: 3, kind: 'proposal', subject: { kind: 'card', id: 'c9', link: '/boards/b1?card=c9' },
    title: 'Delete the old export job?',
  body: 'Nothing has called it since March.', actions: [], allowsPrompt: false, recipients: [{ login: 'asmith', reason: 'owner' }],
    state: 'Answered',
  answeredBy: 'asmith', answeredAt: ago(1_400), answerActionId: 'accept', answerText: null, expiresAt: null, escalation: 'none',
    deferredUntil: null, closedReason: null,
  createdAt: ago(1_600), updatedAt: ago(1_400), canAct: false, thread: [],
}
const asOpenAsk = (i: NeedsMeItemDto): AskDto => ({
  ...answered, id: i.id.slice(4), version: 2, title: i.title, body: i.detail ?? '', state: 'Open', answeredBy: null, answeredAt: null,
    answerActionId: null, canAct: true,
  allowsPrompt: true, createdAt: i.since, updatedAt: i.since,
  actions: (i.actions[0].choices ?? []).map((c) => ({
    id: c.id, label: c.label, command: `/${c.id}`, style: c.id === 'accept' ? 'primary' : 'default', needsReason: c.needsText,
      confirm: false, answers: true, uiOnly: false,
    description: null,
  })),
  thread: [
    { seq: 1, at: i.since, author: 'ledger-writer-split', channel: 'agent', kind: 'note',
      text: 'The new name matches the table it writes.', actionId: null, pending: false },
  ],
})

export function veryBusyNeeds(items: NeedsMeItemDto[] = VERY_BUSY_ITEMS): NeedsMeDto {
  return {
    login: 'asmith', displayName: 'Alice Smith', isOperator: true, teams: ['payments-core'], lens: 'me', items, fleet: FLEET,
      count: items.length, generatedAt: ago(0),
  }
}

/** The answers behind the list; `clock` is the moment the story stands at, when it is not NOW. */
export const veryBusyRoutes = (clock = NOW): StubRoutes => ({
  ...attentionRoutes(attentionOf([...ROWS, CENSUS_ROW])),
  ...PEOPLE_ROUTES,
  'GET /api/needs-me': veryBusyNeeds(
    VERY_BUSY_ITEMS.map((i) => ({ ...i, since: new Date(Date.parse(i.since) + clock - NOW).toISOString() }))),
  'GET /api/push/config': { enabled: false, publicKey: null },
  'GET /api/inbox': NOTES,
  'GET /api/asks': ({ url }: { url: URL }) => (url.searchParams.get('state') === 'history' ? [answered]
    : VERY_BUSY_ITEMS.filter((i) => i.source === 'Ask').map(asOpenAsk)),
  'GET /api/asks/links': [],
  'GET /api/asks/preferences': { findingAsks: true, findingMinSeverity: 'Minor', findingMaxPerRound: 3 },
  'GET /api/asks/:id': () => VERY_BUSY_ITEMS.filter((i) => i.source === 'Ask').map(asOpenAsk)[0],
})

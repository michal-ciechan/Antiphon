import type { AttentionItemDto } from '../../api/attention'
import type { ChangeFixDto, RunChangeDto } from '../../api/changes'
import type { NeedsMeActionDto, NeedsMeDto, NeedsMeItemDto } from '../../api/teamHome'
import attentionFixture from '../../test/fixtures/contract/attention.json'

/** Story data for a full Needs me and for a review run's change. Times are relative to STORY_NOW, which the stories pass as `now`. */

export const STORY_NOW = Date.parse('2026-12-21T15:00:00Z')
const ago = (minutes: number) => new Date(STORY_NOW - minutes * 60_000).toISOString()

const act = (kind: string, label: string, url: string, extra: Partial<NeedsMeActionDto> = {}): NeedsMeActionDto => ({
  kind, label, method: 'POST', url, needsText: false, body: null, textField: null, choiceField: null, choices: null, ...extra,
})

function item(id: string, kind: NeedsMeItemDto['kind'], title: string, detail: string, minutes: number, action: NeedsMeActionDto,
  extra: Partial<NeedsMeItemDto> = {}): NeedsMeItemDto {
  return {
    id, source: 'ReviewGate', kind, title, detail, link: '/reviews/run-612', since: ago(minutes), slaState: null, repo: null, team: null,
    owner: null,
    audience: 'me', primaryAction: action, actions: [action], ...extra,
  }
}

const open = (url: string): NeedsMeActionDto => act('open', 'Open', url, { method: null })

/** One of every kind, some late, some a team's: what a tech lead finds after a day off. */
export const BUSY_ITEMS: NeedsMeItemDto[] = [
  item('watch:w1', 'Rollback', 'Roll back payments-api 4.18 in production?',
    'Error rate 2.4% against 0.3% before the release, for 12 minutes.', 12,
    act('decide', 'Roll back', '/api/rollbacks/w1/approve'), { source: 'HealthWatch', repo: 'lumen/payments-api', slaState: 'Breached' }),
  item('architecture:612', 'Architecture', 'Split the ledger writer into append and settle',
    'Architecture review: require-person: paths src/Ledger/** matched src/Ledger/Writer.cs', 95,
    act('approve-architecture', 'Approve', '/api/changes/architecture'), { repo: 'lumen/payments-api#612', team: 'payments-core',
      slaState: 'DueSoon' }),
  item('gate:g88', 'UI', 'web-console #88: Payout table: sort by amount', 'UI review: 3 stories changed, 1 flagged by the layout check',
    310,
    act('take-gate', 'Take', '/api/review-gates/g88/assign'), { repo: 'lumen/web-console', team: 'web-experience', audience: 'team',
      slaState: 'Breached' }),
  item('gate:g618', 'Code', 'payments-api #618: Retry settlement with a jittered backoff', '2 open findings, none blocking', 45,
    act('approve-gate', 'Approve', '/api/review-gates/g618/decide'), { repo: 'lumen/payments-api' }),
  item('card:2417', 'Decision', 'CARD-2417 Outbox transport',
    'Kafka or Postgres for the outbox? Kafka adds a broker to run and an on-call rota for it; '
      + 'Postgres keeps it in one transaction but caps us near 4,000 events a second.', 600,
    act('decide-card', 'Decide', '/api/needs-me/cards/2417/decide', { needsText: true, textField: 'answer' }),
    { source: 'CardDecision', owner: 'asmith' }),
  item('ask:a1', 'Question', 'Rename the settlement job?', 'The agent wants to rename SettleJob to LedgerSettlementJob across 14 files.', 8,
    act('answer-ask', 'Answer', '/api/asks/a1/act', {
      choiceField: 'actionId', textField: 'reason',
      choices: [{ id: 'accept', label: 'Accept', needsText: false }, { id: 'reject', label: 'Reject', needsText: true }],
    }), { source: 'Ask', repo: 'lumen/payments-api', owner: 'asmith' }),
  item('promote:p1', 'Promote', 'Promote payments-api 4.19 to production', 'All 6 checks passed on beta 3 hours ago.', 180,
    act('promote', 'Promote', '/api/promotions/p1/approve'),
    { source: 'Promotion', repo: 'lumen/payments-api' }),
  item('job:j1', 'JobFailed', 'Nightly ledger reconciliation failed', 'exit 1 after 14m02s: 3 accounts differ by more than 0.01', 420,
    open('/schedules?schedule=nightly'), { source: 'Schedule' }),
  item('shipped:s1', 'Shipped', 'Payout CSV export is in production', 'payments-api 4.18, 2 hours ago', 125,
    act('seen', 'Got it', '/api/shipped/s1/seen'), { source: 'Shipped', repo: 'lumen/payments-api' }),
]

const FLEET = attentionFixture.items as unknown as AttentionItemDto[]

export function needsMe(items: NeedsMeItemDto[], withFleet = false): NeedsMeDto {
  return {
    login: 'asmith', displayName: 'Alice Smith', isOperator: withFleet, teams: ['payments-core'], lens: 'me', items,
    fleet: withFleet ? FLEET : null,
    count: items.length, generatedAt: ago(0),
  }
}

const fix = (id: string, extra: Partial<ChangeFixDto>): ChangeFixDto => ({
  id, runId: 'run-612', round: 1, headSha: 'a1b2c3d4', findingIds: [], failedChecks: [], startedBy: 'asmith', automatic: false,
  reason: 'Sent by Alice Smith',
  agentTaskId: 'task-9', agentTaskTitle: 'Fix review findings on lumen/payments-api#612', agentTaskStatus: 'Succeeded', mode: 'fresh',
  createdAt: ago(200), ...extra,
})

/** A person wrote it, CI failed after the last fix, and an agent can be sent. */
export const FAILED_CHECK_CHANGE: RunChangeDto = {
  runId: 'run-612', repo: 'lumen/payments-api', prNumber: 612, headRef: 'asmith/ledger-writer-split', builtBy: null, openFindings: 1,
  canFix: true, cannotFixReason: null,
  fixes: [
    fix('f1', { findingIds: ['a', 'b', 'c'] }),
    fix('f2', {
      round: 2, failedChecks: ['build', 'integration-tests'], automatic: true, startedBy: 'auto-fix', mode: 'resumed',
      agentTaskStatus: 'Failed', createdAt: ago(35),
      reason: 'Repo rule Review:Polling:Repos[lumen/payments-api].AutoFix: 2 failed checks in round 2',
    }),
  ],
}

/** An agent built it and nothing is wrong yet: no findings, no fixes. */
export const CLEAN_CHANGE: RunChangeDto = {
  runId: 'run-612', repo: 'lumen/payments-api', prNumber: 612, headRef: 'antiphon/ledger-writer-split', openFindings: 0, canFix: false,
  fixes: [],
  cannotFixReason: 'There is nothing to fix: no open findings and no failed checks.',
  builtBy: {
    taskId: 'task-1', taskTitle: 'Split LedgerWriter into append and settle', taskStatus: 'Succeeded', cardId: 'card-2420',
    cardIdentifier: 'CARD-2420',
    cardTitle: 'Ledger writer split', boardId: 'board-1', ownerLogin: 'asmith', source: 'opened',
  },
}

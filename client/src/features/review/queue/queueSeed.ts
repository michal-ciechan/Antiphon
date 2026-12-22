import type {
  CodeOwnerDto,
  QueueItemDto,
  QueueScope,
  ReviewGateDto,
  ReviewKpisDto,
  ReviewOpenGateDto,
  ReviewPollingDto,
  ReviewRunListResult,
  ReviewRunSummaryDto,
  ReviewTriggerStatusDto,
} from '../../../api/reviewEngine'
import type { StubCall, StubRoutes } from '../../../stories/support/stubApi'
import { hoursAgo, minutesAgo } from '../apiPageSeed'
import { FAKE_PEOPLE, FAKE_TEAM_SLA_MINUTES, personName, runIdFor, seedGuid } from '../fake/seed'
import type { QueueFiltersDto } from './queueFilters'
import { BUILT_IN_SECTIONS, type QueueSectionsDto } from './queueSections'

/** Runs and queue items for the runs list and the review queue, as Alice Smith (payments-core) sees them. */

const team = (name: string): CodeOwnerDto => ({ kind: 'Team', name })
const sha = (n: number, salt = 7) => (n * 2_654_435 + salt * 40_503).toString(16).padStart(10, 'a').slice(0, 10)

type RunExtra = Omit<Partial<ReviewRunSummaryDto>, 'subject'> & { subject?: Partial<ReviewRunSummaryDto['subject']> }

function run(repo: string, n: number, title: string, author: string, { subject, ...extra }: RunExtra = {}): ReviewRunSummaryDto {
  return {
    id: runIdFor(n),
    subject: {
      id: seedGuid(2, n), host: 'GitHub', repo: `lumen/${repo}`, prNumber: n, title, url: `https://github.com/lumen/${repo}/pull/${n}`,
      authorLogin: author,
      authorDisplayName: personName(author), authorResolvedBy: null, openedByLogin: author, baseRef: 'main',
      headRef: `${author}/change-${n}`, baseSha: sha(n, 3), headSha: sha(n),
      owners: [team('payments-core')], labels: [], isDraft: false, size: 'M', authorResolution: null, ...subject,
    },
    status: 'AtGate', stage: 'HumanGate', round: 1, botOnlyRounds: 0, needsHumanApproval: true, openFindings: 0, openBlockers: 0,
    openMajors: 0, openMinors: 0, openNits: 0,
    models: ['gpt-5.6-luna', 'sonnet'], costUsd: 1.24, costActualUsd: 0.06, costEstimatedUsd: 1.18,
    blastRadius: { reach: 2, externalContract: 1, data: 2, rollbackAtRelease: 1, reversalAfterMonths: 2, exposure: 2 },
    startedAt: hoursAgo(5), updatedAt: minutesAgo(40),
    waitingOn: 'Humans', ...extra,
  }
}

const gate = (n: number, kind: ReviewOpenGateDto['kind'], teamKey: string | null, assigneeLogin: string | null,
  openedMinutesAgo: number): ReviewOpenGateDto => ({
  id: seedGuid(5, n), kind, nodeId: 'gate',
  title: kind === 'ApprovalGate' ? 'Approval' : kind === 'DisputedFindings' ? 'Disputed findings' : 'Human review',
  assignee: assigneeLogin ? personName(assigneeLogin) : null, assigneeLogin, openedAt: minutesAgo(openedMinutesAgo), teamKey,
  addressedTo: assigneeLogin ? [assigneeLogin] : [],
  addressedPersonally: assigneeLogin ? [assigneeLogin] : [], allowedDecisions: ['Approve', 'AnotherRound', 'Close'], viewerCanDecide: true,
  viewerCannotDecideReason: null,
})

/** Waiting for Alice: a gate assigned to them, their pull request with fixes to push, and one of theirs behind its head. */
const FOR_ME = [
  run('payments-api', 617, 'Hotfix: correct VAT rounding on invoices', 'hmartin', {
    openGate: gate(617, 'ApprovalGate', 'payments-core', 'asmith', 366), openNits: 1, openFindings: 1, sections: ['s:hotfixes'],
    subject: { labels: ['hotfix'], size: 'S' },
  }),
  run('payments-api', 596, 'Refunds: zero-decimal currencies', 'asmith', {
    status: 'AwaitingFixes', stage: 'AwaitingFixes', waitingOn: 'Author', openFindings: 3, openMajors: 1, openMinors: 2, round: 2,
  }),
  run('payments-api', 588, 'Refund reasons: publish the enum', 'asmith', {
    status: 'Approved', stage: 'Approval', waitingOn: null, behindHeadSha: sha(589), behindSince: minutesAgo(25), behindCommits: 2,
  }),
]

/** Alice's own pull requests that wait on someone else: a named person, a person past their SLA, and a team nobody has claimed for. */
const MY_PRS = [
  run('payments-api', 612, 'Refunds: idempotency keys and partial refunds', 'asmith', {
    openGate: gate(612, 'ReviewGate', 'payments-core', 'hmartin', 216), round: 3, botOnlyRounds: 3, openFindings: 6, openBlockers: 1,
    openMajors: 3, openMinors: 2, costUsd: 5.9,
    blastRadius: { reach: 4, externalContract: 5, data: 4, rollbackAtRelease: 3, reversalAfterMonths: 4, exposure: 4 },
    subject: { size: 'L', owners: [team('payments-core'), team('platform-sre')] },
  }),
  run('web-portal', 2301, 'Refund status on the order page', 'asmith', {
    openGate: gate(2301, 'ApprovalGate', 'web-experience', 'druiz', 130), subject: { owners: [team('web-experience')], size: 'S' },
  }),
  run('ledger-jobs', 97, 'Nightly export: skip reversed refunds', 'asmith', { openGate: gate(97, 'ApprovalGate', 'platform-sre', null, 55),
    subject: { owners: [team('platform-sre')] } }),
]

const FOR_MY_TEAM = [
  run('payments-api', 609, 'Drop legacy settlement_v1 table', 'ksato', {
    openGate: gate(609, 'ApprovalGate', 'payments-core', null, 336), round: 2,
    blastRadius: { reach: 3, externalContract: 1, data: 5, rollbackAtRelease: 4, reversalAfterMonths: 5, exposure: 2 },
  }),
  run('payments-api', 618, 'Ledger: reconcile partial refunds nightly', 'cwei', {
    openGate: gate(618, 'DisputedFindings', 'payments-core', null, 72), round: 3, openFindings: 2, openMajors: 1, openMinors: 1,
    costUsd: 4.35,
  }),
  run('payments-api', 604, 'Webhooks: retry delivery with jittered backoff', 'lnovak',
    { openGate: gate(604, 'ReviewGate', 'payments-core', 'ksato', 20), openFindings: 1, openMinors: 1 }),
]

const FOR_OTHER_TEAMS = [
  run('antiphon', 1842, 'Review executor: lease-based node scheduling', 'bokafor', {
    openGate: gate(1842, 'ApprovalGate', 'platform-runtime', 'grao', 48), viewerTeams: [],
    subject: { owners: [team('platform-runtime')], size: 'XL' },
  }),
  run('web-portal', 2284, 'Checkout: persist cart across sessions', 'icosta', {
    openGate: gate(2284, 'ApprovalGate', 'web-experience', 'druiz', 118), viewerTeams: [], openFindings: 4, openBlockers: 1, openMajors: 1,
    openMinors: 2, subject: { owners: [team('web-experience')] },
  }),
]

/** Nobody to ask: an unresolved author behind a service account, and a repository without code owners. */
const UNOWNED = [
  run('antiphon', 1846, 'Teams: sync org/team membership from GitHub daily', 'antiphon-delegate', {
    openGate: gate(1846, 'ReviewGate', 'platform-runtime', null, 24), openFindings: 2, openMajors: 1, openMinors: 1,
    subject: { authorResolvedBy: 'unknown', authorDisplayName: null, owners: [team('platform-runtime')] },
  }),
  run('scripts', 41, 'Rotate the sandbox merchant fixtures', 'fhaddad', { openGate: gate(41, 'ApprovalGate', null, null, 410),
    subject: { owners: [], size: 'XS' } }),
]

const MOVING = [
  run('payments-api', 623, 'Payout webhooks: sign with the merchant key', 'cwei',
    { status: 'AwaitingFixes', stage: 'AwaitingFixes', waitingOn: 'Author', openFindings: 2, openMajors: 2 }),
  run('web-portal', 2292, 'Copy: rename "Workspace" to "Project" in navigation', 'fhaddad', {
    status: 'AwaitingFixes', stage: 'AwaitingFixes', waitingOn: 'Author', openFindings: 1, openMinors: 1,
    subject: { owners: [team('web-experience')] },
  }),
  run('web-portal', 2290, 'Settings: migrate preferences page to Mantine 8', 'druiz', {
    status: 'Running', stage: 'Review', waitingOn: 'Bot', subject: { owners: [team('web-experience')], size: 'L' },
    updatedAt: minutesAgo(2),
    activeExecutions: [{ nodeId: 'reviewer', itemKey: 'correctness', startedAt: minutesAgo(3) },
      { nodeId: 'reviewer', itemKey: 'security', startedAt: minutesAgo(3) }],
  }),
  run('payments-api', 621, 'Bump Npgsql from 9.0.3 to 9.0.4', 'ksato', {
    status: 'Queued', stage: 'Intake', waitingOn: 'Bot', queue: { position: 1, ahead: 0, liveAhead: 0, waiting: 'a free reviewer seat' },
    costUsd: 0,
    subject: { authorResolvedBy: 'commit-author', openedByLogin: 'renovate[bot]', size: 'XS' }, updatedAt: minutesAgo(6),
  }),
  run('antiphon', 1839, 'Pack builder: ledger rows for related files', 'jweber', {
    status: 'Queued', stage: 'Intake', waitingOn: 'Bot', queue: { position: 2, ahead: 1, liveAhead: 1, waiting: 'a free reviewer seat' },
    costUsd: 0, subject: { owners: [team('platform-runtime')] },
    updatedAt: minutesAgo(4),
  }),
]

const FAILED = [
  run('antiphon', 1851, 'Runner doctor: check agent CLI versions at registration', 'elindqvist', {
    status: 'Failed', stage: 'Review', waitingOn: null, failureReason: 'reviewer (security): the seat was lost after 3 tries',
    subject: { owners: [team('platform-runtime')] }, updatedAt: hoursAgo(3),
  }),
]

const EVAL_RUNS = [
  ...[1, 2].map((repeat) => run('payments-api', 700 + repeat, 'Refunds: idempotency keys and partial refunds', 'asmith', {
    status: 'Approved', stage: 'Approval', waitingOn: null, dryRun: true, eval: { evalId: 'ev-1220-cheap-chain', suite: 'payments-core',
      case: 'refund-idempotency', variant: 'cheap-chain', repeat },
  })),
  run('web-portal', 2310, 'Order search: debounce the query', 'icosta', { status: 'Approved', stage: 'Approval', waitingOn: null,
    dryRun: true, openFindings: 1, openMinors: 1, subject: { owners: [team('web-experience')] } }),
]

const REST = [
  run('payments-api', 625, 'Money: use minor units in the invoice API', 'lnovak', {
    status: 'AwaitingChecks', stage: 'Approval', waitingOn: 'Bot',
    checks: { headSha: sha(625), state: 'pending', passed: 6, total: 9, summary: '6 of 9 checks passed', readAt: minutesAgo(1),
      checks: [] },
  }),
  run('payments-api', 615, 'Refund export: stream the CSV', 'hmartin', { status: 'AwaitingMerge', stage: 'BranchMaintenance',
    waitingOn: null, clean: true }),
]

const FINISHED = [
  run('payments-api', 602, 'Idempotency store: index by merchant', 'ksato', { status: 'Merged', stage: 'Done', waitingOn: null,
    updatedAt: hoursAgo(20) }),
  run('web-portal', 2270, 'Experiment: dark mode toggle in the header', 'fhaddad',
    { status: 'Closed', stage: 'Done', waitingOn: null, updatedAt: hoursAgo(26), subject: { owners: [team('web-experience')] } }),
]

/** At least one run for every built-in section of the runs list. */
export const EVERY_SECTION: ReviewRunSummaryDto[] = [
  ...FOR_ME, ...MY_PRS, ...FOR_MY_TEAM, ...FOR_OTHER_TEAMS, ...UNOWNED, ...MOVING, ...FAILED, ...EVAL_RUNS, ...REST, ...FINISHED,
]

const REASONS: Record<ReviewOpenGateDto['kind'], string[]> = {
  ApprovalGate: ['Category: migration', 'Reversal after months 5 ≥ 4'],
  ReviewGate: ['Bot-only rounds 3/3', 'External contract 5 ≥ 4'],
  DisputedFindings: ['The author disputed F1 twice; the adjudicator held both times'],
  LearnProposal: [],
  MergeGate: [],
}

/** The queue item of a run with an open gate, as `viewer` sees it. */
export function queueItem(r: ReviewRunSummaryDto, viewer = 'asmith', extra: Partial<ReviewGateDto> = {}): QueueItemDto {
  const open = r.openGate
  if (!open) throw new Error(`Run ${r.id} has no open gate`)
  const age = Math.round((Date.parse(minutesAgo(0)) - Date.parse(open.openedAt)) / 60_000)
  const sla = FAKE_TEAM_SLA_MINUTES[open.teamKey ?? ''] ?? 240
  const own = r.subject.authorLogin === viewer
  return {
    run: r, ageWorkingMinutes: age, slaWorkingMinutes: sla, slaState: age >= sla ? 'Breached' : age >= sla * 0.75 ? 'Warn' : 'Ok',
    gate: {
      id: open.id, runId: r.id, kind: open.kind, status: open.assigneeLogin ? 'Assigned' : 'Unassigned', teamKey: open.teamKey ?? null,
      assigneeLogin: open.assigneeLogin ?? null,
      assigneeDisplayName: open.assignee, openedAt: open.openedAt, decidedAt: null, decidedBy: null, decision: null, steerPrompt: null,
      reasons: REASONS[open.kind],
      allowedDecisions: ['Approve', 'AnotherRound', 'Close'], viewerCanDecide: !own,
      viewerCannotDecideReason: own ? 'You are the author' : null, passes: [], ...extra,
    },
  }
}

const gated = (runs: ReviewRunSummaryDto[]) => runs.filter((r) => r.openGate)

const PASSED: Partial<ReviewGateDto> = { passes: [{ login: 'cwei', reason: 'Not familiar with this area', at: minutesAgo(290) }] }

/** The Mine tab, as the server fills it: what is assigned to the viewer, and their team's gates nobody took. */
const isMine = (i: QueueItemDto) =>
  i.gate.assigneeLogin === 'asmith' ||
  (!i.gate.assigneeLogin && i.gate.teamKey === 'payments-core' && i.run.subject.authorLogin !== 'asmith')

/** The queue by tab: one gate assigned to Alice and two free ones, three on Alice's pull requests, three on the team. */
export const QUEUE: Record<QueueScope, QueueItemDto[]> = {
  Mine: gated([...FOR_ME, ...FOR_MY_TEAM]).map((r) => queueItem(r)).filter(isMine),
  MyPrs: MY_PRS.map((r) => queueItem(r)),
  Teams: FOR_MY_TEAM.map((r, i) => queueItem(r, 'asmith', i === 0 ? PASSED : {})),
  All: gated(EVERY_SECTION).map((r) => queueItem(r)),
}

const BUSY_TITLES = [
  'Ledger: post reversals in batches', 'Payouts: retry on 429 from the bank gateway', 'Invoices: add the tax point date',
  'Checkout: show the delivery fee before the last step',
  'Runner: drain sessions before an upgrade', 'Search: rank exact order numbers first', 'Webhooks: drop unknown event versions',
  'Refund limits per merchant and per day, with an override for support agents',
  'Alerts: page on a stuck settlement', 'API: page size limits on list endpoints',
]
const BUSY_REPOS: [repo: string, team: string][] = [['payments-api', 'payments-core'], ['web-portal', 'web-experience'],
  ['antiphon', 'platform-runtime'], ['ledger-jobs', 'payments-core']]
const KINDS: ReviewOpenGateDto['kind'][] = ['ApprovalGate', 'ReviewGate', 'ApprovalGate', 'DisputedFindings']
const HUMANS = FAKE_PEOPLE.filter((p) => !p.service)

/** 46 more gates over four repositories, half of them unclaimed, some long past their SLA. */
export const BUSY_RUNS: ReviewRunSummaryDto[] = Array.from({ length: 46 }, (_, i) => {
  const [repo, teamKey] = BUSY_REPOS[i % BUSY_REPOS.length]
  const author = HUMANS[(i * 5 + 1) % HUMANS.length].login
  const members = HUMANS.filter((p) => p.teams.includes(teamKey) && p.login !== author)
  const n = 3_000 + i
  return run(repo, n, BUSY_TITLES[i % BUSY_TITLES.length], author, {
    openGate: gate(n, KINDS[i % KINDS.length], teamKey, i % 2 ? members[i % members.length].login : null, 15 + ((i * 97) % 900)),
    round: 1 + (i % 4), openFindings: i % 5,
    openMajors: i % 5 > 2 ? 1 : 0, openMinors: Math.min(i % 5, 3), subject: { owners: [team(teamKey)],
      size: (['XS', 'S', 'M', 'L', 'XL'] as const)[i % 5] }, costUsd: 0.4 + (i % 7) * 0.61,
  })
})

const BUSY_ALL = [...QUEUE.All, ...BUSY_RUNS.map((r) => queueItem(r))].sort((a, b) => b.ageWorkingMinutes - a.ageWorkingMinutes)

export const BUSY_QUEUE: Record<QueueScope, QueueItemDto[]> = {
  Mine: BUSY_ALL.filter(isMine),
  MyPrs: BUSY_ALL.filter((i) => i.run.subject.authorLogin === 'asmith'),
  Teams: BUSY_ALL.filter((i) =>
    i.gate.teamKey === 'payments-core' && i.run.subject.authorLogin !== 'asmith' && i.gate.assigneeLogin !== 'asmith'),
  All: BUSY_ALL,
}

export const FILTERS: QueueFiltersDto = {
  filters: [
    { name: 'Hide drafts', query: '-is:draft', defaultOn: true, icon: null, source: 'instance' },
    { name: 'Has blockers', query: 'blockers:>0', defaultOn: false, icon: null, source: 'instance' },
    { name: 'Small', query: 'size:XS,S', defaultOn: false, icon: null, source: 'org:lumen' },
    { name: 'Migrations', query: 'path:db/migrations/**', defaultOn: false, icon: null, source: 'team:lumen/payments-core' },
  ],
  saved: [{ name: 'Refunds', query: 'refund in:title', defaultOn: false, icon: null, source: 'mine' }],
  on: { 'Has blockers': true },
  qualifiers: [
    { qualifier: 'author:', values: 'a login or @me', example: 'author:@me', meaning: 'Pull requests by this person' },
    { qualifier: 'repo:', values: 'owner/name', example: 'repo:lumen/payments-api', meaning: 'One repository' },
    { qualifier: 'size:', values: 'XS, S, M, L, XL', example: 'size:XS,S', meaning: 'The size of the change' },
    { qualifier: 'is:', values: 'draft, behind, paused', example: '-is:draft', meaning: 'A state; a minus sign leaves it out' },
  ],
}

export const BUILT_IN_ONLY: QueueSectionsDto = { sections: BUILT_IN_SECTIONS, state: {} }

/** The built-in sections, one the team lead configured and one of Alice's own. */
export const CUSTOM_SECTIONS: QueueSectionsDto = {
  sections: [
    { key: 's:hotfixes', name: 'Hotfixes', query: 'label:hotfix', builtIn: null, order: 5, collapsed: false, hidden: false, repeat: true,
      source: 'team:lumen/payments-core' },
    ...BUILT_IN_SECTIONS,
    { key: 'my:refunds', name: 'Refunds', query: 'refund in:title', builtIn: null, order: 60, collapsed: false, hidden: false,
      repeat: false, source: 'mine' },
  ],
  state: {},
}

export const queueRoutes = (queue: Record<QueueScope, QueueItemDto[]>, sections: QueueSectionsDto = BUILT_IN_ONLY): StubRoutes => ({
  'GET /api/review-queue-filters': { ...FILTERS, on: {} },
  'GET /api/review-queue-sections': sections,
  'GET /api/review-triggers/caps': [],
  'GET /api/review-queue': ({ url }: StubCall) => {
    const items = queue[(url.searchParams.get('scope') ?? 'All') as QueueScope]
    return { items, total: items.length }
  },
})

const TRIGGER_STATUS: ReviewTriggerStatusDto = {
  enabled: true, healthy: true, state: 'healthy', lastMessageAt: minutesAgo(1), lastConsumeAt: minutesAgo(1), lag: 0, lastError: null,
  decodeFailures: 0, partitionLag: { '0': 0 },
  lastCatchUpAt: hoursAgo(9), lastCatchUpReason: 'startup', handled: { pull_request: 412, issue_comment: 88 }, ignored: { push: 903 },
  failed: {}, pollingIntervalSeconds: 300, unrecognised: 0,
  fallbackPolls: 2, missed: 0, late: 1, refresh: null, lastMessageProducedAt: minutesAgo(1),
}

const pollingRepo = (name: string, extra: Partial<ReviewPollingDto['repos'][number]> = {}): ReviewPollingDto['repos'][number] => ({
  repo: `lumen/${name}`, host: 'GitHub', baseBranches: ['main'], includeDrafts: false, skipLabels: ['no-review'], requireLabel: null,
  includePaths: [], excludePaths: [], pathMatch: 'any', ...extra,
})
const pass = (name: string, openPullRequests: number, runsStarted: number, error: string | null = null) => ({
  repo: `lumen/${name}`, openPullRequests, runsStarted, runsRefreshed: 1, commandsHandled: 0, error,
  pathSkipped: name === 'antiphon' ? 3 : 0,
})

export const POLLING: ReviewPollingDto = {
  enabled: true, intervalSeconds: 300, commandPrefix: '/antiphon', running: false,
  repos: [pollingRepo('payments-api'), pollingRepo('web-portal', { requireLabel: 'antiphon' }),
    pollingRepo('antiphon', { includePaths: ['server/**', 'client/**'] })],
  lastPass: { trigger: 'timer', startedAt: minutesAgo(3), finishedAt: minutesAgo(3), ok: true,
    repos: [pass('payments-api', 9, 1), pass('web-portal', 6, 0), pass('antiphon', 11, 0)] },
}

export const POLLING_FAILED: ReviewPollingDto = {
  ...POLLING,
  lastPass: {
    trigger: 'timer', startedAt: minutesAgo(3), finishedAt: minutesAgo(2), ok: false,
    repos: [pass('payments-api', 0, 0, 'GitHub answered 403: API rate limit exceeded, resets at 09:52 UTC'), pass('web-portal', 6, 0),
      pass('antiphon', 11, 0)],
  },
}

export const KPIS: ReviewKpisDto = {
  inReview: 3, waitingOnHumans: 11, averageRounds: 1.8, costTodayUsd: 18.42, costPerAcceptedFindingUsd: 0.61,
  modelUsage: [
    { model: 'opus', provider: 'claude', transport: 'Seat', calls: 38, costUsd: 9.81 },
    { model: 'gpt-5.6-luna', provider: 'codex', transport: 'Seat', calls: 64, costUsd: 5.22 },
    { model: 'sonnet', provider: 'claude', transport: 'Seat', calls: 41, costUsd: 3.17 },
    { model: 'jev-1.14.0', provider: 'litellm', transport: 'Http', calls: 210, costUsd: 0.22 },
  ],
}

const FINISHED_STATUSES = new Set(['Merged', 'Closed'])

/** The runs list over `runs`: `active=true` leaves the finished ones out and says how many there are. */
export const runsRoutes = (runs: ReviewRunSummaryDto[], sections: QueueSectionsDto = BUILT_IN_ONLY): StubRoutes => ({
  ...queueRoutes({ ...QUEUE, All: gated(runs).map((r) => queueItem(r)) }, sections),
  'GET /api/review-runs': ({ url }: StubCall): ReviewRunListResult => {
    const activeOnly = url.searchParams.get('active') === 'true'
    const finished = runs.filter((r) => FINISHED_STATUSES.has(r.status))
    const items = activeOnly ? runs.filter((r) => !finished.includes(r)) : runs
    return { items, total: items.length, activeOnly, finished: finished.length, finishedHidden: activeOnly ? finished.length : 0,
      failedActiveDays: 7 }
  },
  'GET /api/review-runs/kpis': KPIS,
  'GET /api/review-triggers': TRIGGER_STATUS,
  'GET /api/review-polling': POLLING,
})

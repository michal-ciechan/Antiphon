import type { CardDecisionsDto, GrillStatusDto, GrillSummaryDto, GrillQuestionDto, CardProposalDto } from '../../api/cardGrill'
import type {
  BoardColumnDto, CardDiffDto, CardDiscussionCommentDto, CardDto, CardRelationshipDto, CardRelationshipsDto, CardRevisionDto, CardStatus,
} from '../../api/boards'
import type { AgentRegistryDto } from '../../api/agents'
import type { CardFileStatus, CardPrivateNotes } from '../../api/cardFiles'
import type { CardThreadDto, CardThreadTaskDto } from '../../api/cardThread'
import { status, type StubRoutes } from '../../stories/support/stubApi'
import { BOARD_ID, ago, session, sessionRoutes } from '../agents/agentsSeed'

// Cards of the Payments board, one per state a person opens a card in. Shared by the card stories and the Decisions stories.

const COLUMN: Record<CardStatus, string> = {
  Backlog: 'col-backlog', InProgress: 'col-progress', NeedsDecision: 'col-decision', Review: 'col-review', Done: 'col-done',
  Canceled: 'col-canceled',
}
const column = (cardStatus: CardStatus, name: string, columnOrder: number, extra: Partial<BoardColumnDto> = {}): BoardColumnDto => ({
  id: COLUMN[cardStatus], stateKey: cardStatus, name, columnOrder, cardStatus, isActive: false, isTerminal: false,
  maxConcurrentSessions: null, cards: [], ...extra,
})
export const COLUMNS: BoardColumnDto[] = [
  column('Backlog', 'Backlog', 0), column('NeedsDecision', 'Needs decision', 1), column('InProgress', 'In progress', 2, { isActive: true }),
  column('Review', 'Review', 3), column('Done', 'Done', 4, { isTerminal: true }), column('Canceled', 'Canceled', 5, { isTerminal: true }),
]

const FILES: CardFileStatus = {
  boardId: BOARD_ID, enabled: true, syncCardFiles: false, repositoryVisibility: 'Private', visibilitySource: 'Configured',
  repositoryPath: '/srv/work/payments-api', directory: 'docs/cards', eligible: false, reason: 'Card files are off for this board',
  warnings: [], ignored: null, workingTreeRemovalPending: null, gitRemovalPending: null, removalPending: false, autoCommit: false,
  intervalSeconds: 60,
}

export function card(n: number, title: string, cardStatus: CardStatus, extra: Partial<CardDto> = {}): CardDto {
  return {
    id: `card-${n}`, boardId: BOARD_ID, boardColumnId: COLUMN[cardStatus], ownerSessionId: null, ownerLogin: 'asmith',
    createdByLogin: 'hmartin',
    currentWorktreeId: null, assignedAgentId: null, assignedAgentName: null, agentQueuePosition: null, activeWorkflowRunId: null,
    workflowRunStatus: null, currentWorkflowStageName: null, identifier: `CARD-0${n}`, title, description: '', importance: 'Normal',
    importanceProvenance: 'Human', urgency: 'Normal', dueAt: null, urgentSince: null, effectiveUrgency: 'Normal',
    quadrant: 'Someday', rank: 3,
    labels: [], status: cardStatus, concurrencyToken: `card-${n}-v4`, createdAt: ago(9_000), updatedAt: ago(40), startedAt: null,
    completedAt: null,
    terminalReason: null, sessions: [], revisionCount: 1, cardFileStatus: FILES,
    archivedAt: null, archivedReason: null, archivedBy: null, ...extra,
  }
}

const TWICE = 'Payouts were posted twice for 14 merchants on 20 December.\n\nThe nightly job and the payout webhook both settle a batch. '
  + 'Make sure a batch can only be settled once, and add a test that runs both at the same time.'

/** Parked until a person decides. */
export const DECIDE: CardDto = card(418, 'Refund the 14 merchants who were paid twice', 'NeedsDecision', {
  revisionCount: 6,
  description: 'Finance needs the double payouts of 20 December corrected before the month closes.', importance: 'High',
  effectiveUrgency: 'Soon', dueAt: '2026-12-23T17:00:00Z', labels: ['ledger', 'finance'],
})
export const QUESTION = 'Fourteen merchants were paid twice, 8,240 EUR in total.\n\n'
  + 'A. Take it off their next payout. Nothing to approve, and they see one line on the statement.\n'
  + 'B. Send 14 separate debit requests. Finance has to approve each one.\n\n'
  + 'I recommend A: it is done by Wednesday, and every one of them has a payout due that covers it.'
export const DECIDE_TOO: CardDto = card(431, 'Drop support for the v1 webhook format', 'NeedsDecision', { labels: ['webhooks'] })

/** An agent is on it now. */
export const RUNNING: CardDto = card(412, 'Stop a batch from being settled twice', 'InProgress', {
  description: TWICE, importance: 'High', assignedAgentName: 'ledger-writer-split', currentWorkflowStageName: 'Code', startedAt: ago(95),
  sessions: [session(1, { status: 'Running' }), session(9, { status: 'Stopped', endedAt: ago(300), exitCode: 0 })], labels: ['ledger'],
  externalIssue: { trackerKind: 'GitHubIssues', key: '412', url: 'https://github.com/acme/payments-api/issues/412', author: 'druiz' },
})
/** Written, with a diff for a person to read. */
export const REVIEW: CardDto = card(409, 'Retry webhook deliveries with backoff', 'Review', {
  description: 'Retry a failed delivery five times over an hour, then page on-call.', currentWorktreeId: 'worktree-409',
  labels: ['webhooks'], sessions: [session(3, { status: 'Stopped', endedAt: ago(55), exitCode: 0 })],
})
/** Its session failed, and two other cards have to land first. */
export const STUCK: CardDto = card(426, 'Move the payout table to the new API', 'InProgress', {
  description: 'web-console still reads payouts from the old endpoint.', openBlockerCount: 1, effectiveUrgency: 'Soon',
  dueAt: '2026-12-19T17:00:00Z',
  blockers: [
    { identifier: 'CARD-0412', status: 'InProgress', resolved: false }, { identifier: 'CARD-0398', status: 'Done', resolved: true },
  ],
  sessions: [
    session(4, { status: 'Failed', endedAt: ago(70), exitCode: 1, failureReason: 'Claude resume session was not found: 5e551000' }),
  ],
})
/** Raised by somebody outside the team; nobody has rated it. */
export const IMPORTED: CardDto = card(440, 'Payout export has no currency column', 'Backlog', {
  importanceProvenance: 'Auto', ownerLogin: null, createdByLogin: null,
  externalIssue: {
    trackerKind: 'GitHubIssues', key: '440', url: 'https://github.com/acme/payments-api/issues/440', author: 'ksato',
    authorIsOperator: false, needsHumanReview: true,
  },
})

const revision = (n: number, kind: CardRevisionDto['kind'], minutes: number, extra: Partial<CardRevisionDto> = {}): CardRevisionDto => ({
  id: `revision-${n}`, cardId: DECIDE.id, revisionNumber: n, kind, title: null, description: null, importance: null, urgency: null,
  dueAt: null, labels: null, fromColumnId: null, toColumnId: null, fromStatus: null, toStatus: null, reason: null, editedBy: null,
  createdAt: ago(minutes), terminalReason: null, completedAt: null, ...extra,
})
const move = (from: CardStatus, to: CardStatus): Partial<CardRevisionDto> => ({
  fromColumnId: COLUMN[from], toColumnId: COLUMN[to], fromStatus: from, toStatus: to,
})
export const REVISIONS: CardRevisionDto[] = [
  revision(6, 'Move', 48, { ...move('InProgress', 'NeedsDecision'), reason: QUESTION, editedBy: 'payments-lead' }),
  revision(5, 'RelationshipRemoved', 180, { relatedCardIdentifier: 'CARD-0398', editedBy: 'hmartin' }),
  revision(4, 'ContentEdit', 400, {
    title: 'Fix double payouts', description: 'Some merchants were paid twice.', importance: 'Normal', urgency: 'Normal',
    labels: ['ledger'], editedBy: 'asmith',
  }),
  revision(3, 'Reopen', 1_300, {
    ...move('Done', 'InProgress'), reason: 'Finance found four more merchants.', editedBy: 'druiz',
    terminalReason: 'Ten merchants corrected.', completedAt: ago(1_900),
  }),
  revision(2, 'Reorder', 2_000, { position: 7, editedBy: 'asmith' }),
  revision(1, 'Move', 2_600, { ...move('Backlog', 'InProgress'), editedBy: 'payments-lead' }),
]

const relation = (
  n: number, identifier: string, title: string, relatedStatus: CardStatus, extra: Partial<CardRelationshipDto> = {},
): CardRelationshipDto => ({
  id: `relation-${n}`, kind: 'BlockedBy', cardId: STUCK.id, relatedCardId: `card-${identifier}`, relatedIdentifier: identifier,
  relatedTitle: title,
  relatedBoardId: BOARD_ID, relatedStatus, relatedArchivedAt: null, resolved: relatedStatus === 'Done', reason: null, createdBy: 'asmith',
  createdAt: ago(900), ...extra,
})
export const RELATIONSHIPS: CardRelationshipsDto = {
  blockedBy: [
    relation(1, 'CARD-0412', 'Stop a batch from being settled twice', 'InProgress'),
    relation(2, 'CARD-0398', 'Publish the payouts API', 'Done', { relatedArchivedAt: ago(300) }),
  ],
  blocks: [relation(3, 'CARD-0433', 'Delete the old payouts endpoint', 'Backlog')],
}

const comment = (
  n: number, author: string | null, minutes: number, body: string, extra: Partial<CardDiscussionCommentDto> = {},
): CardDiscussionCommentDto => ({
  id: `comment-${n}`, cardId: DECIDE.id, body, author, origin: 'Antiphon', externalCommentId: null, externalUrl: null,
  createdAt: ago(minutes), syncedAt: null, ...extra,
})
export const COMMENTS: CardDiscussionCommentDto[] = [
  comment(1, 'druiz', 260, 'Finance would rather not approve 14 separate debits this week.', {
    origin: 'External', externalUrl: 'https://github.com/acme/payments-api/issues/418#issuecomment-1',
  }),
  comment(2, 'hmartin', 190, 'All 14 have a payout due by Wednesday.\nThe smallest is 610 EUR, so every one covers its correction.'),
  comment(3, null, 45, 'Waiting for the decision before I touch the ledger.'),
]

export const DIFF: CardDiffDto = {
  baseBranch: 'main', headBranch: 'card/409-webhook-retries', prNumber: 431, prState: 'open',
  prTitle: 'Retry webhook deliveries with backoff', prUrl: 'https://github.com/acme/payments-api/pull/431',
  files: [
    {
      filename: 'src/Webhooks/DeliveryJob.cs', additions: 5, deletions: 2,
      patch: '@@ -21,9 +21,12 @@ public class DeliveryJob\n   public async Task Run(Delivery delivery)\n   {\n'
        + '-    await _sender.Send(delivery);\n'
        + '-    delivery.MarkSent();\n+    for (var attempt = 1; attempt <= MaxAttempts; attempt++)\n+    {\n'
        + '+      if (await _sender.TrySend(delivery)) return;\n'
        + '+      await Task.Delay(Backoff(attempt));\n+    }\n   }',
    },
    {
      filename: 'tests/Webhooks/DeliveryJobTests.cs', additions: 3, deletions: 0,
      patch: '@@ -40,3 +40,6 @@ public class DeliveryJobTests\n   }\n+  [Test]\n+  public async Task Gives_up_after_five_attempts() =>\n'
        + '+    await Assert.That(await Attempts(alwaysFails)).IsEqualTo(5);\n }',
    },
  ],
}

const question = (n: number, title: string, extra: Partial<GrillQuestionDto> = {}): GrillQuestionDto => ({
  id: `q${n}`, title, status: 'open', round: 1, kind: 'choice', decisionLabel: null, settledBy: null, disputed: false, removed: null,
  answers: [], history: [], thread: [], ...extra,
})
const said = (
  by: string, label: string, note: string | null = null,
): GrillQuestionDto['answers'][number] => ({ by, at: ago(70), label, note, kind: 'answer' })
export const GRILL: GrillSummaryDto = {
  id: 'grill-1', cardId: DECIDE.id, topic: 'How we correct double payouts', owner: 'asmith', decider: 'druiz', people: ['druiz', 'hmartin'],
  questions: 3,
  open: 1, answered: 1, disputed: 1, handled: 1, lastSeq: 9, queued: 1, finished: false, upstreamCommit: '4c1d09e', createdAt: ago(200),
  pageUrl: '/grill/grill-1',
}
export const PROPOSALS: CardProposalDto[] = [
  {
    id: 'proposal-1', cardId: DECIDE.id, sessionId: GRILL.id, status: 'proposed', checkpoint: 'midway', proposedTitle: null,
    baseDescription: '',
    proposedDescription: 'Correct the double payouts on the next payout run.\nTell each merchant by email the day before.',
    diff: '-Finance needs the double payouts corrected.\n+Correct the double payouts on the next payout run.\n'
      + '+Tell each merchant by email the day before.',
    added: 2, removed: 1, stale: false, reason: 'Two of three questions settled', proposedBy: 'payments-lead', createdAt: ago(30),
    resolvedBy: null, revisionNumber: null,
  },
]
export const GRILL_STATUS: GrillStatusDto = {
  session: GRILL, agentAttached: true, proposals: PROPOSALS, skillUrl: '/grill/skill',
  questions: [
    question(1, 'Take it off the next payout, or send debit requests?', {
      disputed: true, answers: [
        said('druiz', 'A: Next payout', 'Fewer approvals.'), said('hmartin', 'B: Debit requests', 'Cleaner in the ledger.'),
      ],
      thread: [{ who: 'agent', by: null, text: 'Both keep the ledger balanced.', at: ago(60) }],
    }),
    question(
      2, 'Do we tell the merchants first?',
      {
        status: 'answered', decisionLabel: 'A: Yes, by email the day before', settledBy: 'druiz',
        answers: [said('druiz', 'A: Yes, by email the day before')],
      },
    ),
    question(3, 'Who signs off the total?'),
  ],
  pages: [{
    name: 'merchants', version: 2, kind: 'html', title: 'The 14 merchants', sessionId: GRILL.id, createdBy: 'payments-lead',
    createdAt: ago(80), url: '/pages/merchants', versions: [1, 2],
  }],
}

const threadTask = (n: number, title: string, extra: Partial<CardThreadTaskDto> = {}): CardThreadTaskDto => ({
  id: `7a5c${n}000-0000-4000-8000-000000000001`, title, status: 'Succeeded', kind: 'Worker', agentKind: 'ClaudeCode', modelLevel: 'High',
  agentName: 'ledger-writer-split', agentSessionId: session(9).id, createdAt: ago(300), dispatchedAt: ago(299), completedAt: ago(260),
  nextCheckAt: null, checkCount: 2, costUsd: 1.84, subtreeCostUsd: 1.84, matchedOn: 'title', latestCheck: null,
  result: 'Both callers read the batch before locking it.', resultFilePath: null, failureReason: null, ...extra,
})
const CODING = threadTask(2, 'Write the fix', {
  status: 'Working', createdAt: ago(95), dispatchedAt: ago(95), completedAt: null, result: null, nextCheckAt: ago(-12),
  latestCheck: { text: 'Tests pass; opening the pull request.', fromInterpreter: true, at: ago(4) },
})
const threadOf = (of: CardDto): CardThreadDto => ({
  card: of, identifier: of.identifier, repoRoot: '/srv/work/payments-api', reposConsulted: true, generatedAt: ago(0), plans: [],
  tasks: [
    threadTask(1, `Investigate ${of.identifier}`),
    ...(of.status === 'InProgress' ? [CODING] : []),
  ],
  commits: [{ sha: 'c0ffee1c0ffee1', shortSha: 'c0ffee1', author: 'hmartin', date: ago(20), subject: 'Lock the batch before settling' }],
})

const NOTHING_SETTLED: CardDecisionsDto = { markdown: '## Decisions\n\nNo settled questions yet.\n' }
const SETTLED: CardDecisionsDto = {
  markdown: '## Decisions\n\n### How we correct double payouts\n\n'
    + '- **q2 Do we tell the merchants first?**: A: Yes, by email the day before. (decided by druiz)\n',
}

const REGISTRY: AgentRegistryDto = {
  defaultDefinition: 'claude',
  definitions: [{ name: 'claude', kind: 'ClaudeCode', isDefault: true }, { name: 'codex', kind: 'Codex', isDefault: false }],
}
const NOTES: CardPrivateNotes = { cardId: DECIDE.id, revisionNumber: null, privateNotes: null, concurrencyToken: 'notes-1' }

/** Everything an open card asks the server for. */
export function cardRoutes(shown: CardDto): StubRoutes {
  return {
    'GET /api/cards/:id': shown,
    'GET /api/cards/:id/revisions': shown.id === DECIDE.id ? REVISIONS : REVISIONS.slice(-1),
    'GET /api/cards/:id/relationships': shown.id === STUCK.id ? RELATIONSHIPS : { blockedBy: [], blocks: [] },
    'GET /api/cards/:id/discussion': shown.id === DECIDE.id ? COMMENTS : [],
    'GET /api/cards/:id/diff': DIFF,
    'GET /api/cards/:id/thread': threadOf(shown),
    'GET /api/cards/:id/private-notes': NOTES,
    'GET /api/cards/:id/grill': shown.id === DECIDE.id ? [GRILL] : [],
    'GET /api/cards/:id/grill/:session': GRILL_STATUS,
    'GET /api/cards/:id/decisions': shown.id === DECIDE.id ? SETTLED : NOTHING_SETTLED,
    'GET /api/cards/:id/proposals': shown.id === DECIDE.id ? PROPOSALS : [],
    'GET /api/agents/definitions': REGISTRY,
    'GET /api/boards/:id/card-files/status': FILES,
    'GET /api/changes/links': [],
    'GET /api/changes/view': status(404, { title: 'No change for this card' }),
    'GET /api/schedules': { schedules: [] },
    'GET /api/attention': { generatedAt: ago(0), runnerConsulted: true, items: [] },
    ...sessionRoutes(),
  }
}

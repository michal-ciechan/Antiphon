import type { ChangeViewDto, FlowStageDto, FlowStripDto, PlanCommentDto, PlanDiffDto, PlanRevisionDto, TeamFlowDto,
  TeamFlowStageDto } from '../../api/flows'

/** Story data for the change page, the stage strip, the team flow and plan review: payments-api #612, "Split the ledger writer". */

/** The moment the stories happen at, so "2h ago" reads the same whenever they are opened. */
export const CHANGE_NOW = Date.parse('2026-12-21T15:00:00Z')

const stage = (id: string, label: string, state: FlowStageDto['state'], extra: Partial<FlowStageDto> = {}): FlowStageDto => ({
  id, label, review: null, state, advisory: false, detail: null, waitingOn: null, ...extra,
})

function strip(stages: FlowStageDto[], extra: Partial<FlowStripDto> = {}): FlowStripDto {
  return {
    flow: 'feature', revision: '3f9a1c2b7d10', layer: 'repo', source: 'rules', reason: "match hints of 'feature': title 'split'",
    unsure: false,
    stages, current: stages.find((s) => s.state === 'waiting' || s.state === 'current')?.id ?? null,
    waitingOnPerson: stages.some((s) => s.state === 'waiting'), problems: [], ...extra,
  }
}

const ui = (state: FlowStageDto['state'], detail: string) => stage('ui', 'UI', state, { review: 'ui', advisory: true, detail })

export const STRIPS: { name: string; strip: FlowStripDto }[] = [
  {
    name: 'Waiting on an architect',
    strip: strip([
      stage('shape', 'Shape', 'done'),
      stage('architecture', 'Architecture', 'waiting', { review: 'architecture', detail: 'require-person: paths src/Ledger/**',
        waitingOn: '@hmartin' }),
      ui('skipped', 'when: paths client/** did not match'),
      stage('build', 'Build', 'done'), stage('code', 'Code review', 'not-reached', { review: 'code' }),
      stage('merge', 'Merge', 'not-reached'),
      stage('staging', 'Staging', 'not-reached', { detail: 'after merge' }), stage('production', 'Production', 'not-reached',
        { detail: 'after merge' }),
    ]),
  },
  {
    name: 'Being built',
    strip: strip([stage('shape', 'Shape', 'done'), stage('build', 'Build', 'current'),
      stage('code', 'Code review', 'not-reached', { review: 'code' }), stage('merge', 'Merge', 'not-reached')]),
  },
  {
    name: 'Code review failed',
    strip: strip([stage('build', 'Build', 'done'), stage('code', 'Code review', 'failed', { review: 'code', detail: '3 open findings' }),
      stage('merge', 'Merge', 'not-reached')], { flow: 'hotfix' }),
  },
  {
    name: 'Merged and live',
    strip: strip([stage('build', 'Build', 'done'), stage('code', 'Code review', 'done', { review: 'code' }),
      stage('merge', 'Merge', 'done'), stage('production', 'Production', 'done')]),
  },
  {
    name: 'Flow guessed, and its file is broken',
    strip: strip([stage('build', 'Build', 'done'), stage('code', 'Code review', 'current', { review: 'code' }),
      stage('merge', 'Merge', 'not-reached')], {
      flow: 'default', layer: 'builtin', source: 'default', reason: 'no hint matched', unsure: true,
      problems: ["hotfix.yaml: unknown key 'stage'", 'feature.yaml: no such team payments-cor'],
    }),
  },
]

/** The change waits on an architect, who is the viewer: an agent looked first, and a person sent the first plan back. */
export const CHANGE: ChangeViewDto = {
  title: 'Split the ledger writer into append and settle', repo: 'lumen/payments-api', prNumber: 612, url: null, cardId: 'card-2420',
  cardIdentifier: 'CARD-2420', runId: 'run-612', taskId: 'task-1', ownerLogin: 'asmith', strip: STRIPS[0].strip,
  flow: {
    id: 'flow-1', repo: 'lumen/payments-api', prNumber: 612, cardId: 'card-2420', flow: 'feature', layer: 'repo',
    location: '.antiphon/flows/feature.yaml',
    revision: '3f9a1c2b7d10', source: 'rules', reason: "match hints of 'feature': title 'split'", unsure: false,
    flows: ['feature', 'hotfix', 'docs-only', 'default'],
    problems: [], classifiedAt: '2026-12-21T09:02:00Z',
  },
  architecture: [
    {
      id: 'a2', stageId: 'architecture', reviewer: 'agent', actor: 'architecture-reviewer', decision: 'approved', requirePerson: true,
      reason: 'paths src/Ledger/**',
      summary: 'Append and settle no longer share a transaction. The idempotency key moves to settle; the migration is additive.',
      planPath: 'docs/plans/ledger-writer-split.md', planRevision: '8c21f0e4aa', createdAt: '2026-12-21T13:10:00Z',
    },
    {
      id: 'a1', stageId: 'architecture', reviewer: 'person', actor: 'hmartin', decision: 'changes-requested', requirePerson: true,
      reason: 'paths src/Ledger/**',
      summary: 'Say what happens to entries appended but never settled.', planPath: 'docs/plans/ledger-writer-split.md',
      planRevision: '1b7d03c9f2',
      createdAt: '2026-12-20T16:45:00Z',
    },
  ],
  architectureGate: {
    stageId: 'architecture', requirePerson: true, why: 'paths src/Ledger/** matched src/Ledger/Writer.cs', approverTeams: ['payments-core'],
    approverUsers: ['hmartin'], viewerCanApprove: true, state: 'waiting',
  },
  planPath: 'docs/plans/ledger-writer-split.md',
}

/** The classifier guessed, two flow files are broken, and the advisory UI stage asks for a look. */
export const UNSURE_CHANGE: ChangeViewDto = {
  ...CHANGE, title: 'Payout table: sort by amount', repo: 'lumen/web-console', prNumber: 88, cardId: null, cardIdentifier: null,
  planPath: null, ownerLogin: 'druiz',
  architecture: [], architectureGate: null,
  strip: strip([stage('build', 'Build', 'done'), ui('waiting', '3 stories changed; advisory'),
    stage('code', 'Code review', 'current', { review: 'code' }), stage('merge', 'Merge', 'not-reached')], {
    flow: 'default', unsure: true, problems: STRIPS[4].strip.problems,
  }),
  flow: {
    ...CHANGE.flow!, repo: 'lumen/web-console', prNumber: 88, cardId: null, flow: 'default', layer: 'builtin', location: 'built in',
    source: 'default',
    reason: 'no hint matched the title, the labels or the 6 files', unsure: true, flows: ['default'], problems: STRIPS[4].strip.problems,
  },
}

const count = (id: string, label: string, n: number, waiting = 0, failed = 0): TeamFlowStageDto => ({ id, label, review: null, count: n,
  waitingOnPerson: waiting, failed })

/** A full week for the whole company: five flows, 61 changes. */
export const BUSY_TEAM_FLOW: TeamFlowDto = {
  lens: 'team', team: null, repo: null, changes: 61, waitingOnPerson: 14, repos: ['lumen/payments-api', 'lumen/web-console', 'lumen/ledger',
    'lumen/runtime'],
  teams: ['payments-core', 'platform-runtime', 'platform-sre', 'web-experience'], generatedAt: '2026-12-21T15:00:00Z',
  flows: [
    {
      flow: 'feature', changes: 34,
      stages: [
        count('shape', 'Shape', 3, 1), count('architecture', 'Architecture', 6, 5), count('ui', 'UI', 2, 2),
        count('build', 'Build', 9, 0, 2),
        count('code', 'Code review', 11, 3, 4), count('merge', 'Merge', 2), count('staging', 'Staging', 1),
        count('production', 'Production', 0),
      ],
    },
    { flow: 'hotfix', changes: 4, stages: [count('build', 'Build', 1), count('code', 'Code review', 2, 1, 1), count('merge', 'Merge', 1)] },
    { flow: 'dependency-update', changes: 15, stages: [count('build', 'Build', 4, 0, 3), count('code', 'Code review', 10),
      count('merge', 'Merge', 1, 1)] },
    { flow: 'docs-only', changes: 7, stages: [count('code', 'Code review', 6, 1), count('merge', 'Merge', 1)] },
    { flow: 'default', changes: 1, stages: [count('build', 'Build', 1), count('code', 'Code review', 0), count('merge', 'Merge', 0)] },
  ],
}

export const PLAN_FILE = 'docs/plans/ledger-writer-split.md'
export const PLAN_SECTIONS = ['', 'Why', 'Append and settle', 'Entries that never settle', 'Migration', 'Rollout']

export const PLAN_REVISIONS: PlanRevisionDto[] = [
  { sha: '8c21f0e4aa19', author: 'antiphon-delegate', at: '2026-12-21T12:58:00Z',
    subject: 'Plan: say what happens to entries that never settle' },
  { sha: '1b7d03c9f25e', author: 'Alice Smith', at: '2026-12-20T11:20:00Z', subject: 'Plan: split the ledger writer' },
]

const comment = (id: string, section: string, author: string, body: string, state: PlanCommentDto['state'],
  createdAt: string): PlanCommentDto => ({
  id, file: PLAN_FILE, section, revision: '1b7d03c9f25e', body, author, state, taskId: state === 'open' ? null : 'task-7', createdAt,
})
export const PLAN_COMMENTS: PlanCommentDto[] = [
  comment('p1', 'Entries that never settle', 'hmartin',
    'What sweeps an entry that was appended but whose settle never ran? Name the job and how long it waits.', 'resolved',
  '2026-12-20T16:40:00Z'),
  comment('p2', 'Migration', 'hmartin',
    'Add the column nullable first, backfill, then make it required. One step would lock the table for minutes.', 'open',
  '2026-12-21T13:30:00Z'),
  comment('p3', 'Rollout', 'ksato', 'Which metric tells us to roll back?', 'open', '2026-12-21T14:05:00Z'),
]

export const PLAN_DIFF: PlanDiffDto = {
  file: PLAN_FILE, from: '1b7d03c9f25e', to: '8c21f0e4aa19',
  diff: [
    `--- a/${PLAN_FILE}`, `+++ b/${PLAN_FILE}`, '@@ -31,4 +31,9 @@ ## Entries that never settle',
    ' An entry is written by append and marked settled by settle.', '-Unsettled entries are retried.',
    '+LedgerSettlementJob retries an unsettled entry every 5 minutes for 24 hours.',
    '+After 24 hours it raises a NeedsDecision card and stops retrying.', '+',
    '+| Age | What happens |', '+| --- | --- |', '+| over 24 h | card for payments-core |', ' ',
  ].join('\n'),
}

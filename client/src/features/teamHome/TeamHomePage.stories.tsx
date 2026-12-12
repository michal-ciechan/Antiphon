import type { Meta, StoryObj } from '@storybook/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { agentTaskKeys, type AgentTaskListEnvelopeDto, type AgentTaskSummaryDto } from '../../api/agentTasks'
import { boardKeys, type CardDto, type CardListDto } from '../../api/boards'
import { teamHomeKeys, type MeDto, type NeedsMeDto, type NeedsMeItemDto } from '../../api/teamHome'
import type { AttentionItemDto } from '../../api/attention'
import { changeKeys, type MyChangesDto, type RunChangeDto } from '../../api/changes'
import { MyChangesPane } from './MyChangesPane'
import { RunChangePanel } from './RunChangePanel'
import { NeedsMePane } from './NeedsMePane'
import { myWorkSince } from './myWorkSince'
import { TeamHomePage } from './TeamHomePage'

/** GitHub #235: the team home at `/`, seeded so it renders with no network. */
const NOW = Date.now()
const ago = (minutes: number) => new Date(NOW - minutes * 60_000).toISOString()

const post = (url: string, label: string, kind: string, extra: Partial<NeedsMeItemDto['primaryAction']> = {}) => ({
  kind, label, method: 'POST', url, needsText: false, body: null, textField: null, choiceField: null, choices: null, ...extra,
})

const ITEMS: NeedsMeItemDto[] = [
  {
    id: 'gate:g1', source: 'ReviewGate', kind: 'Architecture', title: 'payments-api #412: Split the ledger writer',
    detail: 'Repo rule: architecture review for changes under src/Ledger', link: '/reviews/r1', since: ago(95), slaState: 'DueSoon',
    repo: 'lumen/payments-api', team: 'payments-core', owner: null, audience: 'me',
    primaryAction: post('/api/review-gates/g1/decision', 'Approve', 'approve-gate', { body: { decision: 'Approve' } }),
    actions: [post('/api/review-gates/g1/decision', 'Approve', 'approve-gate', { body: { decision: 'Approve' } })],
  },
  {
    id: 'card:c1', source: 'CardDecision', kind: 'Decision', title: 'CARD-2417 Outbox transport',
    detail: 'Kafka or Postgres for the outbox? Kafka adds a broker to run; Postgres keeps it in one transaction.', link: '/thread/c1',
    since: ago(40), slaState: null, repo: null, team: null, owner: 'alice', audience: 'me',
    primaryAction: post('/api/needs-me/cards/c1/decide', 'Decide', 'decide-card', { needsText: true, textField: 'answer' }),
    actions: [post('/api/needs-me/cards/c1/decide', 'Decide', 'decide-card', { needsText: true, textField: 'answer' })],
  },
  {
    id: 'ask:a1', source: 'Ask', kind: 'Question', title: 'Rename the settlement job?', detail: 'The agent wants to rename SettleJob to LedgerSettlementJob across 14 files.',
    link: '/inbox', since: ago(12), slaState: null, repo: 'lumen/payments-api', team: null, owner: 'alice', audience: 'me',
    primaryAction: post('/api/asks/a1/act', 'Answer', 'answer-ask', {
      body: { version: 2, channel: 'inbox' }, choiceField: 'actionId', textField: 'reason',
      choices: [{ id: 'accept', label: 'Accept', needsText: false }, { id: 'reject', label: 'Reject', needsText: true }],
    }),
    actions: [post('/api/asks/a1/act', 'Answer', 'answer-ask', {
      body: { version: 2, channel: 'inbox' }, choiceField: 'actionId', textField: 'reason',
      choices: [{ id: 'accept', label: 'Accept', needsText: false }, { id: 'reject', label: 'Reject', needsText: true }],
    })],
  },
  {
    id: 'gate:g2', source: 'ReviewGate', kind: 'UI', title: 'web-console #88: New payout table', detail: 'UI review: 3 stories changed',
    link: '/reviews/r2', since: ago(300), slaState: 'Breached', repo: 'lumen/web-console', team: 'payments-core', owner: null, audience: 'team',
    primaryAction: post('/api/review-gates/g2/assign', 'Take', 'take-gate', { body: { login: 'alice' } }),
    actions: [post('/api/review-gates/g2/assign', 'Take', 'take-gate', { body: { login: 'alice' } })],
  },
]

const FLEET = [
  { kind: 'DeadSession', severity: 'Error', title: 'Worker 3 stopped answering', headline: 'No output for 22 minutes', actions: [], sinceUtc: ago(22) },
] as unknown as AttentionItemDto[]

const ME: MeDto = { login: 'alice', displayName: 'Alice Moreno', isOperator: true, teams: ['payments-core', 'lumen/payments-core'], isBootstrapAdmin: false }
const NEEDS: NeedsMeDto = {
  login: 'alice', displayName: 'Alice Moreno', isOperator: true, teams: ME.teams, lens: 'me', items: ITEMS, fleet: FLEET,
  count: ITEMS.length, generatedAt: ago(0),
}

const card = (id: string, identifier: string, title: string, status: CardDto['status']) =>
  ({ id, identifier, title, status, boardId: 'b1', ownerLogin: 'alice', archivedAt: null, updatedAt: ago(30) }) as unknown as CardDto
const CARDS: CardListDto = {
  cards: [
    card('c1', 'CARD-2417', 'Outbox transport', 'NeedsDecision'),
    card('c2', 'CARD-2420', 'Ledger writer split', 'InProgress'),
    card('c3', 'CARD-2399', 'Payout CSV export', 'Review'),
  ],
  truncated: false,
}
const task = (id: string, title: string, status: AgentTaskSummaryDto['status'], minutes: number) =>
  ({ id, title, status, cardId: null, ownerLogin: 'alice', createdAt: ago(minutes) }) as unknown as AgentTaskSummaryDto
const TASKS = {
  scope: null,
  items: [task('t1', 'Split LedgerWriter into append and settle', 'Working', 18), task('t2', 'Answer: which retry policy?', 'Blocked', 50)],
  excluded: {},
} as unknown as AgentTaskListEnvelopeDto

/** GitHub #236: two of alice's changes: one her agent built, waiting on her with a blocker and a failed check; one an agent is fixing. */
const BUILT_BY = {
  taskId: 't1', taskTitle: 'Split LedgerWriter into append and settle', taskStatus: 'Succeeded' as const, cardId: null, cardIdentifier: 'CARD-2420',
  cardTitle: 'Ledger writer split', boardId: 'b1', ownerLogin: 'alice', source: 'opened',
}
const FIX = {
  id: 'f1', runId: 'r4', round: 2, headSha: 'a1b2c3', findingIds: ['x', 'y'], failedChecks: [], startedBy: 'auto-fix', automatic: true,
  reason: 'Repo rule Review:Polling:Repos[lumen/payments-api].AutoFix: 2 new Blocker finding(s) in round 2', agentTaskId: 't9',
  agentTaskTitle: 'Fix review findings on lumen/payments-api#415', agentTaskStatus: 'Working' as const, mode: 'resumed', createdAt: ago(6),
}
const CHANGES: MyChangesDto = {
  login: 'alice',
  generatedAt: ago(0),
  items: [
    {
      repo: 'lumen/payments-api', prNumber: 412, title: 'Split the ledger writer', url: null, runId: 'r1', stage: 'AwaitingFixes', status: 'AwaitingFixes',
      waitingOn: 'me', waitingOnDetail: '3 open finding(s)', openFindings: 3, openBlockers: 1, failedChecks: ['build'], pendingChecks: 0, authored: false,
      builtBy: BUILT_BY, latestFix: null, canFix: true, updatedAt: ago(25),
    },
    {
      repo: 'lumen/payments-api', prNumber: 415, title: 'Settlement retries', url: null, runId: 'r4', stage: 'AwaitingFixes', status: 'AwaitingFixes',
      waitingOn: 'agent', waitingOnDetail: 'Fixing: Fix review findings on lumen/payments-api#415 (Working)', openFindings: 2, openBlockers: 2,
      failedChecks: [], pendingChecks: 1, authored: true, builtBy: null, latestFix: FIX, canFix: false, updatedAt: ago(6),
    },
    {
      repo: 'lumen/web-console', prNumber: 88, title: 'New payout table', url: null, runId: 'r2', stage: 'HumanGate', status: 'AtGate',
      waitingOn: 'reviewer', waitingOnDetail: 'Review gate: @bruno', openFindings: 0, openBlockers: 0, failedChecks: [], pendingChecks: 0, authored: true,
      builtBy: null, latestFix: null, canFix: false, updatedAt: ago(70),
    },
  ],
}
const RUN_CHANGE: RunChangeDto = {
  runId: 'r4', repo: 'lumen/payments-api', prNumber: 415, headRef: 'antiphon/t3', builtBy: { ...BUILT_BY, taskId: 't3', taskTitle: 'Settlement retries', cardIdentifier: null },
  fixes: [FIX], openFindings: 2, canFix: false, cannotFixReason: 'A fix is already running (Fix review findings on lumen/payments-api#415).',
}

function seeded(): QueryClient {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: Infinity, refetchInterval: false } } })
  client.setQueryData(teamHomeKeys.me, ME)
  client.setQueryData(teamHomeKeys.needs('me'), NEEDS)
  client.setQueryData(teamHomeKeys.push, { enabled: true, publicKey: 'BAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA' })
  client.setQueryData(boardKeys.cardsFor({ updatedSince: myWorkSince(NOW) }), CARDS)
  client.setQueryData(agentTaskKeys.list(false, { since: 'default' }), TASKS)
  client.setQueryData(changeKeys.mine, CHANGES)
  client.setQueryData(changeKeys.run('r4'), RUN_CHANGE)
  return client
}

const meta: Meta<typeof TeamHomePage> = {
  title: 'Pages/Team home',
  component: TeamHomePage,
  parameters: { layout: 'padded' },
  decorators: [
    (Story) => (
      <QueryClientProvider client={seeded()}>
        <MemoryRouter>
          <Story />
        </MemoryRouter>
      </QueryClientProvider>
    ),
  ],
}
export default meta

type Story = StoryObj<typeof TeamHomePage>

/** Desktop: Needs me (with the Fleet group, as an operator) beside My changes and My work in flight. */
export const Desktop: Story = {}

/** Phone: the Needs me band on its own (the page puts it first, above In motion). */
export const NeedsMeOnPhone: Story = {
  globals: { viewport: { value: 'iphone12' } },
  render: () => <NeedsMePane now={NOW} />,
}

/** GitHub #236, phone: My changes, with who each change waits on and Send agent to fix. */
export const MyChangesOnPhone: Story = {
  globals: { viewport: { value: 'iphone12' } },
  render: () => <MyChangesPane now={NOW} />,
}

/** GitHub #236: on a review run, who built the change and the fixes sent (here one the repo rule started, still running). */
export const RunChange: Story = {
  render: () => <RunChangePanel runId="r4" now={NOW} />,
}

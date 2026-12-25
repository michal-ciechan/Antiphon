import { Group, Stack, Table, Text } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import type { ReactNode } from 'react'
import type {
  FindingStatus, GateKind, QueueItemStatus, ReviewOpenGateDto, ReviewRunDetailDto, ReviewRunStatus, ReviewStage, Severity, SyncState,
} from '../../../api/reviewEngine'
import { NOW, ago, httpApi, requiredChecks, seededFindings, seededRun, storyFrame } from '../run/runStorySeed'
import {
  FindingStatusBadge, FlagBadges, GateKindBadge, ModelBadges, QueueStatusBadge, RunStatusBadge, SeverityBadge, StageText, SyncBadge,
} from './ReviewBadges'
import { RunActivity } from './RunActivity'
import { ChecksDetails, RunHealthBadge } from './RunHealthBadge'

/** Every badge of the review pages side by side, to compare names and colours. */
const meta: Meta = {
  title: 'Review/Badges',
  beforeEach: () => httpApi({ 'GET /api/review-runs/:id/findings': { items: seededFindings(612), total: seededFindings(612).length } }),
}
export default meta

type Story = StoryObj

const RUN_STATUSES: ReviewRunStatus[] = [
  'Queued', 'Running', 'AwaitingFixes', 'AwaitingChecks', 'AtGate', 'Approved', 'AwaitingMerge', 'Merged', 'Closed', 'Failed',
  'SkippedBudget',
]
const STAGES: ReviewStage[] = [
  'Intake', 'Categorise', 'Select', 'Review', 'Collate', 'Verify', 'Publish', 'AwaitingFixes', 'HumanGate', 'Approval', 'BranchMaintenance',
  'Done',
]
const SEVERITIES: Severity[] = ['Blocker', 'Major', 'Minor', 'Nit']
const FINDING_STATUSES: FindingStatus[] = ['Open', 'WillFix', 'Fixed', 'Disputed', 'Dismissed', 'Deferred', 'Accepted', 'Outdated']
const GATES: GateKind[] = ['ReviewGate', 'ApprovalGate', 'DisputedFindings', 'MergeGate', 'LearnProposal']
const QUEUE: QueueItemStatus[] = ['Unassigned', 'Assigned', 'InProgress', 'Done']
const SYNC: SyncState[] = ['Pending', 'Synced', 'Failed']

const row = (name: string, badges: ReactNode) => (
  <Table.Tr key={name}>
    <Table.Td w={170}>
      <Text size="xs" c="dimmed">{name}</Text>
    </Table.Td>
    <Table.Td>
      <Group gap={8}>{badges}</Group>
    </Table.Td>
  </Table.Tr>
)

const refunds = seededRun(612)
const gate: ReviewOpenGateDto = {
  id: refunds.gates[0].id, kind: 'ReviewGate', nodeId: 'human-review', title: 'Human review (bot-round limit)', assignee: 'Hugo Martin',
  openedAt: ago(216),
  assigneeLogin: 'hmartin', teamKey: 'payments-core',
}

/** Every badge in every state. */
export const Gallery: Story = {
  render: () =>
    storyFrame(
      <Table maw={1100} verticalSpacing="xs">
        <Table.Tbody>
          {row('Run status', RUN_STATUSES.map((s) => <RunStatusBadge key={s} status={s} />))}
          {row('Stage', [...STAGES.map((s) => <StageText key={s} stage={s} />),
            <StageText key="gate" stage="HumanGate" openGate={gate} />])}
          {row('Severity', SEVERITIES.map((s) => <SeverityBadge key={s} severity={s} />))}
          {row('Finding status', FINDING_STATUSES.map((s) => <FindingStatusBadge key={s} status={s} />))}
          {row('Flags', <FlagBadges flags={['security', 'data-loss', 'external']} bypassesRoundBar />)}
          {row('Gate kind', GATES.map((k) => <GateKindBadge key={k} kind={k} />))}
          {row('Gate assignment', QUEUE.map((s) => <QueueStatusBadge key={s} status={s} />))}
          {row('Sync to GitHub', SYNC.map((s) => <SyncBadge key={s} state={s} quietWhenSynced={false} />))}
          {row('Models', <ModelBadges models={['jev-1.14.0', 'gpt-5.6-luna', 'haiku', 'sonnet', 'opus', 'grok-4.7-low']} />)}
        </Table.Tbody>
      </Table>,
    ),
}

const quiet: Partial<ReviewRunDetailDto> = { openFindings: 0, openBlockers: 0, openMajors: 0, openMinors: 0, openNits: 0 }
const sha = refunds.subject.headSha
const HEALTH: { label: string; run: ReviewRunDetailDto }[] = [
  { label: 'Clean, checks passed', run: seededRun(609, { ...quiet, status: 'Approved', clean: true, checks: requiredChecks(sha) }) },
  { label: 'Clean, checks running', run: seededRun(609,
    { ...quiet, status: 'AwaitingChecks', clean: true, checks: requiredChecks(sha, { pending: ['unit-tests'] }) }) },
  { label: 'Findings and a red check', run: { ...refunds, status: 'AwaitingFixes',
    checks: requiredChecks(sha, { failed: ['contract-tests'] }) } },
  { label: 'Waiting on a person', run: { ...refunds, openGate: gate, checks: requiredChecks(sha) } },
  { label: 'Only minor findings below the bar (shows nothing)',
    run: seededRun(609, { ...quiet, openFindings: 2, openMinors: 2, openBelowBar: 2, status: 'AwaitingFixes' }) },
  { label: 'Checks could not be read', run: seededRun(609, { ...quiet, clean: true, checks: { ...requiredChecks(sha), unknown: true } }) },
]

/** A run's health at a glance, as the runs list shows it. */
export const RunHealth: Story = {
  render: () =>
    storyFrame(
      <Table maw={820} verticalSpacing="xs">
        <Table.Tbody>{HEALTH.map(({ label, run }) => row(label, <RunHealthBadge run={run} />))}</Table.Tbody>
      </Table>,
    ),
}

/** The required checks, spelled out: reviewed commit, and the newer one beside it. */
export const RequiredChecks: Story = {
  render: () =>
    storyFrame(
      <Stack maw={520} gap="xl">
        <ChecksDetails checks={requiredChecks(sha, { failed: ['contract-tests'], pending: ['unit-tests'] })} />
        <ChecksDetails checks={{ ...requiredChecks(sha), latest: requiredChecks('9f04c1be77aa', { pending: ['build', 'unit-tests'] }) }} />
        <ChecksDetails checks={null} />
      </Stack>,
    ),
}

const ACTIVITY: { label: string; run: ReviewRunDetailDto }[] = [
  {
    label: 'Reviewers working',
    run: seededRun(618, {
      activeExecutions: [
        { nodeId: 'reviewer', itemKey: 'security', startedAt: ago(4) },
        { nodeId: 'reviewer', itemKey: 'concurrency', startedAt: ago(3) },
        { nodeId: 'reviewer', itemKey: 'data', startedAt: ago(1) },
      ],
    }),
  },
  { label: 'One step working', run: seededRun(2290, { activeExecutions: [{ nodeId: 'categorise', itemKey: null, startedAt: ago(1) }] }) },
  { label: 'Waiting on a person', run: { ...refunds, openGate: gate } },
  { label: 'Waiting on the author', run: seededRun(1839) },
  { label: 'Waiting for the merge', run: seededRun(1835) },
  { label: 'Queued', run: seededRun(621) },
]

/** What a run is doing right now. */
export const Activity: Story = {
  render: () =>
    storyFrame(
      <Table maw={900} verticalSpacing="xs">
        <Table.Tbody>{ACTIVITY.map(({ label, run }) => row(label, <RunActivity run={run} now={NOW} />))}</Table.Tbody>
      </Table>,
    ),
}

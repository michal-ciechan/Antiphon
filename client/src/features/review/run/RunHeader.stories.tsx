import type { Meta, StoryObj } from '@storybook/react'
import { userEvent, within } from 'storybook/test'
import type { ReviewOpenGateDto, ReviewRunDetailDto } from '../../../api/reviewEngine'
import { NOW, ago, httpApi, requiredChecks, seededGate, seededRun, storyFrame } from './runStorySeed'
import { RunHeader } from './RunHeader'

/** The top of the run page: which pull request, where the review stands, and what can be done to it. */
const meta: Meta = {
  title: 'Review/Run header',
  beforeEach: () => httpApi(),
}
export default meta

type Story = StoryObj

const noop = () => {}
const header = (run: ReviewRunDetailDto) =>
  storyFrame(<RunHeader run={run} now={NOW} onRefresh={noop} refreshing={false} onRequestRound={noop} onCloseRun={noop} />)

/** The open gate as the run list's summary carries it. */
function openGateOf(run: ReviewRunDetailDto, title: string): ReviewOpenGateDto {
  const gate = seededGate(run)
  return {
    id: gate.id,
    kind: gate.kind,
    nodeId: gate.kind === 'ReviewGate' ? 'human-review' : 'human-approve',
    title,
    assignee: gate.assigneeDisplayName,
    assigneeLogin: gate.assigneeLogin,
    openedAt: gate.openedAt,
    teamKey: gate.teamKey,
  }
}

const refunds = seededRun(612)

/** Just opened: waiting its turn behind three other runs. */
export const Queued: Story = {
  render: () => header(seededRun(621, { queue: { position: 4, ahead: 3, liveAhead: 2, waiting: 'waiting for a reviewer seat' } })),
}

/** Reviewers are working on round 3. */
export const Running: Story = { render: () => header(seededRun(618)) }

/** Findings were posted and the author has work to do. */
export const WaitingOnAuthor: Story = { render: () => header(seededRun(1839)) }

/** The bot stopped after three rounds and Hugo Martin has to decide. */
export const WaitingOnHuman: Story = {
  render: () => header({ ...refunds, openGate: openGateOf(refunds, 'Human review (bot-round limit)') }),
}

/** Clean, but the required checks are still running or red. */
export const WaitingOnChecks: Story = {
  render: () => {
    const run = seededRun(609, { status: 'AwaitingChecks', stage: 'Approval', waitingOn: 'Bot' })
    return header({ ...run, checks: requiredChecks(run.subject.headSha, { failed: ['contract-tests'], pending: ['unit-tests'] }) })
  },
}

/** A step failed: which one and why. */
export const Failed: Story = { render: () => header(seededRun(1851)) }

/** A person approved it. */
export const Approved: Story = { render: () => header(seededRun(2292)) }

/** Merged: the actions that no longer apply are gone. */
export const Merged: Story = { render: () => header(seededRun(2279)) }

/** Everything at once: paused, behind the latest push, capped reviewers, config layers, ignored by a colleague, a long title. */
export const Busy: Story = {
  render: () =>
    header({
      ...refunds,
      status: 'AwaitingFixes',
      stage: 'AwaitingFixes',
      waitingOn: 'Author',
      gates: [],
      subject: {
        ...refunds.subject,
        title: 'Refunds: idempotency keys, partial refunds, settlement amounts on the webhook and the reconciliation report for finance',
        labels: ['refunds', 'needs-migration'],
      },
      foundByOthers: 3,
      paused: { by: 'hmartin', at: ago(130), reason: 'Waiting for the ledger schema decision on Thursday', until: null },
      behindHeadSha: '9f04c1be77aa',
      behindSince: ago(55),
      behindCommits: 4,
      costSupersededUsd: 0.62,
      ignoreCount: 1,
      ignoredBy: [{ login: 'ksato', displayName: 'Kenji Sato', at: ago(300) }],
      reviewerActivity: {
        calls: 4,
        turns: 96,
        toolCalls: 214,
        tools: { Read: 131, Grep: 58, Glob: 25 },
        turnsWarnAt: 30,
        reviewers: [
          {
            executionId: refunds.nodes[0].id, group: 'concurrency', iteration: 3, turns: 41, toolCalls: 96, tools: { Read: 62, Grep: 34 },
            fileReads: 62, readsOutsidePack: 19, filesOutsidePack: 11, flagged: true,
            transcriptUrl: `/reviews/${refunds.id}/executions/${refunds.nodes[0].id}/transcript`,
          },
        ],
      },
      configBundles: {
        team: 'lumen/payments-core',
        configHash: '7be14c09aa31f2d8',
        kinds: { checks: 'a41c09be2210', prompts: '5520dd18c3f0', models: 'e90b11f4a7c2' },
      },
      workflowHash: '9c41e2b07d3a',
      policyHash: '30cf5b1e8a94',
      costFooter: {
        headline: '**Review cost:** ≈$6.02 over 3 rounds, 62 cents of it on superseded rounds',
        rounds: ['Round 3: $2.31, prefix hit 82%', 'Round 2: $2.06, prefix hit 79%', 'Round 1: $1.65, no cache'],
        earlierRounds: null,
        totals: 'Total: 412k input tokens (318k cached), 19k output tokens',
      },
    }),
}

/** A dry run that recorded a review and an approval, ready to publish or promote. */
export const DryRun: Story = {
  render: () =>
    header(
      seededRun(609, {
        status: 'Closed', stage: 'Done', waitingOn: null, gates: [], dryRun: true,
        dryRunWrites: [
          { at: ago(80), kind: 'review', sha: seededRun(609).subject.headSha, summary: 'review with 2 inline comments',
            body: 'Two minor findings.' },
          { at: ago(79), kind: 'approve', sha: seededRun(609).subject.headSha, summary: 'approval review', body: 'Approved by Antiphon.' },
        ],
      }),
    ),
}

/** What it cost, pointed at. */
export const CostExplained: Story = {
  ...WaitingOnHuman,
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement)
    await userEvent.hover(canvas.queryByTestId('run-cost') ?? (await canvas.findByText(/^≈?\$6$/)))
  },
}

/** Everything else that can be done to a review, opened where it is behind a menu. */
export const MoreActions: Story = {
  ...WaitingOnHuman,
  play: async ({ canvasElement }) => {
    const more = within(canvasElement).queryByTestId('run-more-actions')
    if (more) await userEvent.click(more)
  },
}

/** Waiting on a human, on a phone. */
export const WaitingOnHumanOnPhone: Story = { ...WaitingOnHuman, globals: { viewport: { value: 'iphone12' } } }

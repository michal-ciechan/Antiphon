import { Box } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import { userEvent, within } from 'storybook/test'
import type { ReviewFindingDto, ReviewGateDto, ReviewRunDetailDto, ReviewViewerDto } from '../../../api/reviewEngine'
import { GatePanel } from './GatePanel'
import {
  ALICE, DANA, HUGO, NOW, ago, disputeReason, httpApi, requiredChecks, seededFinding, seededFindings, seededGate, seededRun, storyFrame,
} from './runStorySeed'

/** The approve / another round / close moment on the run page, in each state a person can meet it. */
const meta: Meta = {
  title: 'Review/Gate panel',
  beforeEach: () => httpApi(),
}
export default meta

type Story = StoryObj

const panel = (run: ReviewRunDetailDto, gate: ReviewGateDto, findings: ReviewFindingDto[], viewer: ReviewViewerDto) =>
  storyFrame(
    <Box maw={380}>
      <GatePanel run={run} gate={gate} findings={findings} viewer={viewer} now={NOW} />
    </Box>,
  )

const refunds = seededRun(612)
const refundsWithChecks: ReviewRunDetailDto = { ...refunds, checks: requiredChecks(refunds.subject.headSha) }
const refundFindings = seededFindings(612)
const settlement = seededRun(609)
const settlementWithChecks: ReviewRunDetailDto = { ...settlement, checks: requiredChecks(settlement.subject.headSha) }
const settlementFindings = seededFindings(609)
const hotfix = seededRun(617)

const pick = async (canvasElement: HTMLElement, label: RegExp) =>
  userEvent.click(await within(canvasElement).findByRole('radio', { name: label }))

/** A clean round assigned to the viewer: nothing blocks, approve is one choice and one click away. */
export const AssignedToMe: Story = {
  render: () =>
    panel(
      settlementWithChecks,
      seededGate(settlement, { status: 'Assigned', assigneeLogin: 'hmartin', assigneeDisplayName: 'Hugo Martin', passes: [] }),
      settlementFindings,
      HUGO,
    ),
}

/** Approve is picked: the button names the commit being approved. */
export const ApprovePicked: Story = {
  ...AssignedToMe,
  play: ({ canvasElement }) => pick(canvasElement, /^Approve/),
}

/** Another round is picked: the steer for the reviewers is typed before the round starts. */
export const AnotherRoundWithSteer: Story = {
  ...AssignedToMe,
  play: async ({ canvasElement }) => {
    await pick(canvasElement, /^Another round/)
    await userEvent.type(
      await within(canvasElement).findByRole('textbox'),
      'Recheck the settlement backfill against the nightly export window; skip style nits.',
    )
  },
}

/** Nobody has claimed the gate, a colleague passed on it, and a required check is red. */
export const UnassignedChecksFailing: Story = {
  render: () =>
    panel(
      { ...settlement, checks: requiredChecks(settlement.subject.headSha, { failed: ['contract-tests'], pending: ['openapi-lint'] }) },
      seededGate(settlement),
      settlementFindings,
      HUGO,
    ),
}

/** The bot-round limit gate with a blocker still open: approving records it as accepted risk. */
export const BlockersOpen: Story = {
  render: () => panel(refundsWithChecks, seededGate(refunds), refundFindings, HUGO),
  play: ({ canvasElement }) => pick(canvasElement, /^Approve/),
}

/** The pull request's own author: every choice is disabled and the reason is spelled out. */
export const NotAllowedAuthor: Story = {
  render: () =>
    panel(
      refundsWithChecks,
      seededGate(refunds, {
        viewerCanDecide: false,
        viewerCannotDecideReason:
          "You're the author of payments-api#612: authors can't decide their own gate. Your replies still count as human involvement.",
      }),
      refundFindings,
      ALICE,
    ),
}

/** Assigned to a colleague: the viewer has to take it from the queue first. */
export const NotAllowedAssignedElsewhere: Story = {
  render: () =>
    panel(
      refundsWithChecks,
      seededGate(refunds, {
        viewerCanDecide: false,
        viewerCannotDecideReason: 'Assigned to Hugo Martin. Take it from the queue to decide it.',
      }),
      refundFindings,
      DANA,
    ),
}

/** The hotfix lane: approve or close only, no extra bot round. */
export const HotfixAssignedToMe: Story = {
  render: () =>
    panel(
      { ...hotfix, checks: requiredChecks(hotfix.subject.headSha, { pending: ['contract-tests'] }) },
      seededGate(hotfix),
      seededFindings(617),
      ALICE,
    ),
}

const ledger = seededRun(618)
const ledgerGate = seededGate(ledger, { kind: 'DisputedFindings' })
const ledgerF1 = seededFinding(618, 'F1')
const lockRace = seededFinding(612, 'F3', { key: 'F3', status: 'Disputed' })
const openApi = seededFinding(612, 'F5', { key: 'F5', status: 'Disputed' })

/** One disputed finding waits for a ruling: agree with the author, agree with the review, or leave it. */
export const DisputePending: Story = {
  render: () =>
    panel(
      { ...ledger, checks: requiredChecks(ledger.subject.headSha, { pending: ['unit-tests'] }) },
      {
        ...ledgerGate,
        reasonDetails: [disputeReason(ledgerF1, 'asmith', 'the ledger entry is written by the outbox consumer, not here')],
      },
      [ledgerF1],
      HUGO,
    ),
}

/** Three disputes on one gate, one already settled elsewhere and the other two ruled differently. */
export const DisputesRuledOneByOne: Story = {
  render: () =>
    panel(
      { ...ledger, checks: requiredChecks(ledger.subject.headSha) },
      {
        ...ledgerGate,
        reasonDetails: [
          disputeReason({ ...ledgerF1, status: 'Dismissed' }, 'asmith', 'the outbox consumer writes the entry', {
            settled: 'dismissed',
            settledBy: 'ksato',
            settledAt: ago(35),
          }),
          disputeReason(lockRace, 'asmith', 'the row version already rejects the second save'),
          disputeReason(openApi, 'asmith', 'additive fields do not need a version bump in this repo'),
        ],
      },
      [{ ...ledgerF1, status: 'Dismissed' }, lockRace, openApi],
      HUGO,
    ),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement)
    await userEvent.click(await canvas.findByTestId('dispute-choice-F3-Approve'))
    await userEvent.click(await canvas.findByTestId('dispute-choice-F5-AnotherRound'))
  },
}

/** Already approved by a colleague. */
export const DecidedApproved: Story = {
  render: () => {
    const run = seededRun(2292)
    return panel(run, run.gates[0], seededFindings(2292), DANA)
  },
}

/** Already sent back for another round, with the steer that went to the reviewers. */
export const DecidedAnotherRound: Story = {
  render: () => panel(ledger, ledger.gates.find((g) => g.status === 'Done')!, [ledgerF1], ALICE),
}

/** Closed without an approval. */
export const DecidedClosed: Story = {
  render: () =>
    panel(
      settlement,
      seededGate(settlement, {
        status: 'Done',
        assigneeLogin: 'hmartin',
        assigneeDisplayName: 'Hugo Martin',
        decidedAt: ago(18),
        decidedBy: 'hmartin',
        decision: 'Close',
        passes: [],
      }),
      settlementFindings,
      ALICE,
    ),
}

/** A dispute gate that settled itself: every finding on it was answered elsewhere. */
export const DisputeSuperseded: Story = {
  render: () =>
    panel(
      ledger,
      {
        ...ledgerGate,
        status: 'Done',
        decidedAt: ago(12),
        decision: null,
        reasons: ['superseded: every disputed finding on it was settled'],
        reasonDetails: [
          disputeReason({ ...ledgerF1, status: 'Fixed' }, 'asmith', 'the outbox consumer writes the entry', {
            settled: 'fixed',
            settledBy: 'asmith',
            settledAt: ago(12),
          }),
        ],
      },
      [{ ...ledgerF1, status: 'Fixed' }],
      HUGO,
    ),
}

/** The merge gate, with an approval given on GitHub at an older commit shown beside it. */
export const MergeGate: Story = {
  render: () => {
    const run = seededRun(1835)
    const reviewed = run.subject.headSha
    return panel(
      { ...run, checks: requiredChecks(reviewed) },
      seededGate(settlement, {
        kind: 'MergeGate',
        runId: run.id,
        status: 'Assigned',
        assigneeLogin: 'hmartin',
        assigneeDisplayName: 'Hugo Martin',
        passes: [],
        openedAt: ago(20),
        reasons: ['Approved and green: merge needs a person on this repository'],
        hostApproval: {
          login: 'ksato',
          reviewId: '2811904417',
          commitSha: '4be1a07c55d2',
          submittedAt: ago(190),
          action: 'older',
          reviewedHead: reviewed,
          commitsSince: 2,
          seenAt: ago(20),
        },
      }),
      seededFindings(1835),
      HUGO,
    )
  },
  play: ({ canvasElement }) => pick(canvasElement, /^Merge/),
}

/** The gate with a blocker, on a phone. */
export const OnPhone: Story = {
  globals: { viewport: { value: 'iphone12' } },
  render: () => panel(refundsWithChecks, seededGate(refunds), refundFindings, HUGO),
}

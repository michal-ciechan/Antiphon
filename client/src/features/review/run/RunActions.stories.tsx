import { Stack } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import { userEvent, within } from 'storybook/test'
import type { DryRunWriteDto, ReviewRunDetailDto } from '../../../api/reviewEngine'
import { status, type StubRoutes } from '../../../stories/support/stubApi'
import { CloseRunModal } from './CloseRunModal'
import { StopRoundModal } from './StopRoundModal'
import { PromoteDryRunModal } from './PromoteDryRunModal'
import { PublishDryRunModal } from './PublishDryRunModal'
import { RequestRoundModal } from './RequestRoundModal'
import { PauseButton, PausedBanner, QueuePauseAction, ReviewLatestButton } from './RunPauseControls'
import { NOW, ago, httpApi, seededGate, seededRun, storyFrame } from './runStorySeed'

/** What a person can do to a run from its header: another round, pause, close, and publishing or promoting a dry run. */
const meta: Meta = {
  title: 'Review/Run actions',
  beforeEach: () => httpApi(),
}
export default meta

type Story = StoryObj

const noop = () => {}
const refunds = seededRun(612)
const waiting = seededRun(1839)

/** Press a button of an open dialog (dialogs render outside the story's root). */
const press = (name: RegExp | string): Story['play'] => async ({ canvasElement }) =>
  userEvent.click(await within(canvasElement.ownerDocument.body).findByRole('button', { name }))

const requestRound = () => storyFrame(<RequestRoundModal runId={waiting.id} opened onClose={noop} />)

/** Ask for another round, with an optional steer. */
export const RequestRound: Story = { render: requestRound }

/** The round was refused because one is already running. */
export const RequestRoundRefused: Story = {
  beforeEach: () =>
    httpApi({
      'POST /api/review-runs/:id/rounds': status(409,
        { title: 'Conflict', status: 409, detail: 'Round 3 is already running on this head.' }),
    }),
  render: requestRound,
  play: press(/round$/i),
}

/** Close the run, with an optional reason. */
export const StopRound: Story = { render: () => storyFrame(<StopRoundModal run={refunds} opened onClose={noop} onCloseRun={noop} />) }
export const CloseRun: Story = { render: () => storyFrame(<CloseRunModal runId={refunds.id} opened onClose={noop} />) }

/** Too late: it was merged in the meantime. */
export const CloseRunRefused: Story = {
  beforeEach: () =>
    httpApi({
      'POST /api/review-runs/:id/close': status(409, {
        title: 'Conflict', status: 409, code: 'review_run_finished', detail: 'The run is merged.',
      }),
    }),
  render: () => storyFrame(<CloseRunModal runId={refunds.id} opened onClose={noop} />),
  play: press(/^Close (the )?run$/),
}

const paused = (patch: Partial<NonNullable<ReviewRunDetailDto['paused']>> = {}): ReviewRunDetailDto => ({
  ...waiting,
  paused: { by: 'hmartin', at: ago(130), reason: 'Waiting for the ledger schema decision on Thursday', until: null, ...patch },
})
const BEHIND = { behindHeadSha: '9f04c1be77aa', behindSince: ago(55), behindCommits: 4 }

/** The pause controls side by side: pause, review what was pushed since, and the queue's small menu. */
export const PauseControls: Story = {
  render: () =>
    storyFrame(
      <Stack align="flex-start">
        <PauseButton run={waiting} />
        <ReviewLatestButton run={{ ...waiting, ...BEHIND }} />
        <ReviewLatestButton run={{ ...refunds, ...BEHIND }} gate={seededGate(refunds,
          { viewerCanDecide: false, viewerCannotDecideReason: 'Assigned to Hugo Martin.' })} />
        <QueuePauseAction run={waiting} />
      </Stack>,
    ),
}

/** Paused: with a reason and commits waiting, with an end time, and with neither. */
export const PausedBanners: Story = {
  render: () =>
    storyFrame(
      <Stack maw={900}>
        <PausedBanner run={{ ...paused(), ...BEHIND }} now={NOW} />
        <PausedBanner run={paused({ by: 'asmith', reason: 'Refactoring first', until: '2026-12-22T09:00:00Z' })} now={NOW} />
        <PausedBanner run={paused({ by: 'ksato', reason: null, at: ago(6) })} now={NOW} />
      </Stack>,
    ),
}

/** Pausing: an optional reason and an optional time to resume. */
export const PauseDialog: Story = { render: () => storyFrame(<PauseButton run={waiting} />), play: press('Pause auto re-review') }

/** Resuming. */
export const ResumeDialog: Story = { render: () => storyFrame(<PausedBanner run={paused()} now={NOW} />), play: press('Resume') }

const head = seededRun(609).subject.headSha
const REVIEW: DryRunWriteDto = {
  at: ago(80), kind: 'review', sha: head, summary: 'review with 2 inline comments',
  body: 'Antiphon review, round 2: two findings.\n\nThe backfill finishes before readers move, but the drop has no way back.',
  comments: [
    { path: 'db/migrations/20261203_drop_settlement_v1.sql', line: 4,
      body: 'Major: no Down step. Keep a copy of settlement_v1 until 3.6.0.' },
    { path: 'src/Settlement/SettlementReader.cs', line: 61, body: 'Minor: this reader still names settlement_v1 in its log message.' },
  ],
}
const APPROVE: DryRunWriteDto = { at: ago(79), kind: 'approve', sha: head, summary: 'approval review', body: 'Approved by Antiphon.' }

function dryRun(writes: DryRunWriteDto[], stopped = false): ReviewRunDetailDto {
  const run = seededRun(609, { status: 'Closed', stage: 'Done', waitingOn: null, gates: [], dryRun: true, dryRunWrites: writes })
  const last = run.nodes[run.nodes.length - 1]
  return stopped
    ? { ...run, nodes: [...run.nodes, { ...last, id: `${last.id}-wait`, nodeId: 'await-fixes', kind: 'Wait', itemKey: null,
      status: 'Succeeded', outcome: 'would-wait' }] }
    : run
}

const publish = (run: ReviewRunDetailDto) => storyFrame(<PublishDryRunModal run={run} opened onClose={noop} />)
const promote = (run: ReviewRunDetailDto) => storyFrame(<PromoteDryRunModal run={run} opened onClose={noop} />)
const refuse = (path: string, body: Record<string,
  unknown>): StubRoutes => ({ [`POST /api/review-runs/:id/${path}`]: status(409, { title: 'Conflict', status: 409, ...body }) })

/** Publishing a dry run: the review and comments it would post, and whether to approve too. */
export const PublishDryRun: Story = { render: () => publish(dryRun([REVIEW, APPROVE])) }

/** The pull request moved since the dry run, so publishing is refused. */
export const PublishDryRunStale: Story = {
  beforeEach: () => httpApi(refuse('publish-dry-run',
    { code: 'review_dry_run_stale', detail: 'The pull request is at 9f04c1b; this dry run reviewed 77c0d5e.' })),
  render: () => publish(dryRun([REVIEW])),
  play: async ({ canvasElement }) =>
    userEvent.click((await within(canvasElement.ownerDocument.body).findAllByRole('button', { name: /^Publish/ }))[0]),
}

/** Turning a dry run that stopped at a wait into a live run. */
export const PromoteDryRun: Story = { render: () => promote(dryRun([REVIEW], true)) }

/** Another live run already covers this pull request. */
export const PromoteDryRunRefused: Story = {
  beforeEach: () =>
    httpApi(refuse('promote-dry-run', { code: 'review_open_run_exists', detail: 'A live run is already open on this pull request.',
      openRunId: refunds.id })),
  render: () => promote(dryRun([REVIEW], true)),
  play: async ({ canvasElement }) =>
    userEvent.click((await within(canvasElement.ownerDocument.body).findAllByRole('button', { name: /^Promote/ }))[0]),
}

import type { Meta, StoryObj } from '@storybook/react'
import { fireEvent, within } from 'storybook/test'
import type { ReviewFindingDto, ReviewGateDto, ReviewRunDetailDto, ReviewViewerDto } from '../../../../api/reviewEngine'
import { ALICE, HUGO, NOW, ago, httpApi, requiredChecks, seededGate, seededRun, storyFrame } from '../runStorySeed'
import { DROPPED, REFUND_FINDINGS } from './findingStorySeed'
import { FindingsTab } from './FindingsTab'

const plain = seededRun(612)
const gate = seededGate(plain)
const run: ReviewRunDetailDto = { ...plain, checks: requiredChecks(plain.subject.headSha), gates: [gate] }
const withGate = (patch: Partial<ReviewGateDto>): ReviewRunDetailDto => ({ ...run, gates: [{ ...gate, ...patch } as ReviewGateDto] })

/** The Findings tab: the list, the open finding and the decision, with two findings the author disputes. */
const meta: Meta = {
  title: 'Review/Findings tab',
  parameters: { layout: 'fullscreen' },
  beforeEach: () => httpApi({
    'GET /api/review-runs/:id/findings/dropped': { items: DROPPED },
    'POST /api/review-runs/:id/responses': { items: [] },
    'POST /api/review-gates/:id/decision': run,
    'GET /api/review-runs/:id/change': { runId: run.id, repo: run.subject.repo, prNumber: 612, headRef: run.subject.headRef, builtBy: null,
      fixes: [], openFindings: 3, canFix: true },
    'POST /api/review-runs/:id/fix': { fix: { mode: 'resumed' }, alreadyRunning: false },
  }),
}
export default meta

type Story = StoryObj

const tab = (r: ReviewRunDetailDto, viewer: ReviewViewerDto, open?: string, findings: ReviewFindingDto[] = REFUND_FINDINGS) =>
  storyFrame(<FindingsTab run={r} findings={findings} viewer={viewer} now={NOW} initialFindingKey={open} />)

const asAuthor = withGate({
  viewerCanDecide: false,
  viewerCannotDecideReason:
    "You're the author of payments-api#612: authors can't decide their own gate. Your replies still count as human involvement.",
})

/** Clicks what is there: today's screen has none of these buttons. */
const press = (...ids: string[]): Story['play'] => async ({ canvasElement }) => {
  const canvas = within(canvasElement)
  await canvas.findByTestId('review-finding-F1')
  for (const id of ids) {
    const button = canvas.queryByTestId(id)
    if (button) await fireEvent.click(button)
  }
}

/** Seen by the person who decides, nothing ruled on yet. */
export const ToDecide: Story = { render: () => tab(run, HUGO) }

/** One finding must be fixed, two are let go, and the blocker's reason is being asked for. */
export const LettingBlockerGo: Story = { ...ToDecide, play: press('rule-drop-F6', 'rule-drop-F7', 'rule-drop-F1') }

/** Every finding that needs a ruling has one: ready to send back. */
export const ReadyToSendBack: Story = { ...ToDecide, play: press('rule-fix-F1', 'rule-fix-F3', 'rule-drop-F5', 'rule-drop-F6') }

/** Seen by the author, who cannot decide but can answer. */
export const AsAuthor: Story = { render: () => tab(asAuthor, ALICE) }

/** A disputed finding is open, seen by the person who settles it. */
export const DisputeOpen: Story = { render: () => tab(run, HUGO, 'F3') }

/** The person who decides sides with the author. */
export const AuthorWins: Story = { ...DisputeOpen, play: press('dispute-drop') }

/** The author opens a minor finding they dispute. */
export const AuthorSettlesMinor: Story = { render: () => tab(asAuthor, ALICE, 'F5') }

/** Approved, and it can still be undone. */
export const Approved: Story = {
  render: () => tab(withGate({ status: 'Done', decision: 'Approve', decidedBy: 'hmartin', decidedAt: ago(4), canUndo: true }), HUGO),
}

/** Sent back with a note. */
export const SentBack: Story = {
  render: () => tab(withGate({
    status: 'Done', decision: 'AnotherRound', decidedBy: 'hmartin', decidedAt: ago(4),
      steerPrompt: 'Must be fixed: F1, F3. Check the lock against a Redis failover.',
  }), HUGO),
}

/** The person who decides, on a phone. */
export const ToDecideOnPhone: Story = { ...ToDecide, globals: { viewport: { value: 'iphone12' } } }

/** The disputed finding, on a phone. */
export const DisputeOnPhone: Story = { ...DisputeOpen, globals: { viewport: { value: 'iphone12' } } }

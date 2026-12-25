import type { Meta, StoryObj } from '@storybook/react'
import { userEvent, within } from 'storybook/test'
import { status } from '../../stories/support/stubApi'
import { inApp, storyApi } from '../agents/agentsSeed'
import { BlockedQuestionCard } from './BlockedQuestionCard'
import { BLOCKED_DETAIL, NO_MODEL_DETAIL, SECOND_ROUND, blocked, taskRoutes } from './taskSeed'

const asking = (extra: Parameters<typeof blocked>[0]) => ({ ...BLOCKED_DETAIL, blocked: blocked(extra) })

/** What a delegate stopped to ask, with the box to answer it. Opens at the top of a blocked task. */
const meta: Meta<typeof BlockedQuestionCard> = {
  title: 'Delegations/BlockedQuestionCard',
  component: BlockedQuestionCard,
  args: { detail: BLOCKED_DETAIL, variant: 'full' },
  decorators: [inApp],
  beforeEach: () => storyApi(taskRoutes(BLOCKED_DETAIL)),
}
export default meta

type Story = StoryObj<typeof BlockedQuestionCard>

/** A question, the answer box, the goal, and what the delegate did so far. */
export const Question: Story = {}

/** The person already said what may be done, so one press can answer. */
export const CoveredByAuthority: Story = {
  args: {
    detail: asking({
      canContinue: true, authority: 'You may write any correction under 2,000 EUR without asking. Never touch the original entries.',
    }),
  },
}

/** The second question of the same task, with the first one and its answer below. */
export const SecondQuestion: Story = { args: { detail: { ...BLOCKED_DETAIL, blocked: SECOND_ROUND } } }

/** Not a question but a merge conflict that another task is resolving. */
export const MergeConflict: Story = {
  args: {
    detail: asking({
      kind: 'MergeConflict', question: 'src/Ledger/Writer.cs changed on main while I worked on it.',
      mergeTaskId: '7a5c9000-0000-4000-8000-000000000001',
    }),
  },
}

/** The run spent all it may spend. */
export const CostLimitReached: Story = {
  args: {
    detail: asking({
      kind: 'CostCeiling', canAnswer: false, cannotAnswerReason: 'This run has spent 25.10 USD of its 25 USD limit.',
      question: 'Run cost ceiling reached.',
    }),
  },
}

/** No model on the task's list is free. */
export const NoModelFree: Story = { args: { detail: NO_MODEL_DETAIL } }

/** The delegate's session is gone, so an answer cannot reach it. */
export const SessionGone: Story = {
  args: {
    detail: asking({
      canAnswer: false, cannotAnswerReason: 'The session ended 10 minutes ago. Retry starts a new one with the same goal.',
    }),
  },
}

/** The short form, inside an attention row. */
export const Compact: Story = { args: { variant: 'compact', onAnswered: () => {} } }

/** Phone. */
export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } } }

/** Cancel is pressed and the server refuses. */
export const CancelRefused: Story = {
  ...CostLimitReached,
  beforeEach: () => storyApi({
    'POST /api/agent-tasks/:id/cancel': status(409, {
      title: 'Conflict', detail: 'Its last commit is still being saved. Try again in a minute.',
    }),
    ...taskRoutes(BLOCKED_DETAIL),
  }),
  play: async ({ canvasElement }) => {
    await userEvent.click(within(canvasElement).getByRole('button', { name: 'Cancel' }))
  },
}

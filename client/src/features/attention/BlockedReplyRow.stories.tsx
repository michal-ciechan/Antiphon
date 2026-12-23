import type { Meta, StoryObj } from '@storybook/react'
import { status } from '../../stories/support/stubApi'
import { inApp, storyApi } from '../agents/agentsSeed'
import { BLOCKED, blocked } from '../delegations/taskSeed'
import { BlockedReplyRow } from './BlockedReplyRow'
import { attentionRoutes } from './attentionSeed'

/** The answer box that opens inside an attention row. */
const meta: Meta<typeof BlockedReplyRow> = {
  title: 'Attention/BlockedReplyRow',
  component: BlockedReplyRow,
  args: { taskId: BLOCKED.id, evidence: blocked().question, onDone: () => {} },
  decorators: [inApp],
  beforeEach: () => storyApi(attentionRoutes()),
}
export default meta

type Story = StoryObj<typeof BlockedReplyRow>

/** The question, the box, and what the delegate did so far. */
export const Question: Story = {}

/** The task could not be read, so only the row's own text is left to answer from. */
export const TaskUnavailable: Story = {
  beforeEach: () => storyApi({ 'GET /api/agent-tasks/:id': status(500, { title: 'The task could not be read' }) }),
}

import type { Meta, StoryObj } from '@storybook/react'
import type { AgentTaskDetailDto } from '../../api/agentTasks'
import { inApp, storyApi } from '../agents/agentsSeed'
import { TaskDrawer } from './TaskDrawer'
import { BLOCKED_DETAIL, DONE_DETAIL, FAILED_DETAIL, NO_MODEL_DETAIL, WORKING_DETAIL, hold, taskRoutes } from './taskSeed'

/** The drawer behind every task link: what it was asked, how it goes, and what a person can do about it. */
const meta: Meta<typeof TaskDrawer> = {
  title: 'Delegations/TaskDrawer',
  component: TaskDrawer,
  parameters: { layout: 'fullscreen' },
  decorators: [inApp],
}
export default meta

type Story = StoryObj<typeof TaskDrawer>
const showing = (detail: AgentTaskDetailDto): Story => ({
  args: { taskId: detail.summary.id, onClose: () => {} },
  beforeEach: () => storyApi(taskRoutes(detail)),
})

/** Waiting for an answer: the question and the reply box come first. */
export const Blocked: Story = showing(BLOCKED_DETAIL)

/** Working now. */
export const Running: Story = showing(WORKING_DETAIL)

/** Working past its time limit, held for a decision. */
export const PastItsTimeLimit: Story = showing({ ...WORKING_DETAIL, ceilingHold: hold() })

/** Failed twice. */
export const Failed: Story = showing(FAILED_DETAIL)

/** Finished, with its report and what should happen next. */
export const Done: Story = showing(DONE_DETAIL)

/** Stopped because no model on its list is free: pick another one. */
export const NoModelFree: Story = showing(NO_MODEL_DETAIL)

/** Phone: the question. */
export const BlockedOnPhone: Story = { ...Blocked, globals: { viewport: { value: 'iphone12' } } }

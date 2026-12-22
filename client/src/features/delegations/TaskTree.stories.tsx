import type { Meta, StoryObj } from '@storybook/react'
import { inApp, storyApi } from '../agents/agentsSeed'
import { TaskTree } from './TaskTree'
import { BLOCKED, LEAD_TASK, RUN } from './taskSeed'
import { buildTaskForest } from './taskVisuals'

/** The runs beside the delegations board: who asked whom for what. */
const meta: Meta<typeof TaskTree> = {
  title: 'Delegations/TaskTree',
  component: TaskTree,
  args: { forest: buildTaskForest(RUN), expanded: new Set([LEAD_TASK.id]), selectedId: BLOCKED.id, onToggle: () => {}, onSelect: () => {} },
  decorators: [inApp],
  beforeEach: () => storyApi(),
}
export default meta

type Story = StoryObj<typeof TaskTree>

/** One open run with five tasks, the blocked one picked, and an older run. */
export const TwoRuns: Story = {}

/** Nothing delegated yet. */
export const Empty: Story = { args: { forest: [], selectedId: null } }

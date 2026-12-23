import { Stack } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import { inApp, storyApi } from '../agents/agentsSeed'
import { TaskChip } from './TaskChip'
import { RUN, WORKING, task } from './taskSeed'

const LONG = task(9, 'Lock the batch before settling, in the job, the webhook and the manual page', { status: WORKING.status })

/** One task on the delegations board. */
const meta: Meta = {
  title: 'Delegations/TaskChip',
  decorators: [inApp],
  beforeEach: () => storyApi(),
}
export default meta

/** Every status: an orchestrator, working, blocked, failed, done, queued and a Codex task. The last one is picked. */
export const AllStates: StoryObj = {
  render: () => (
    <Stack w={300} gap="xs">
      {RUN.map((each) => (
        <TaskChip key={each.id} task={each} onOpen={() => {}} />
      ))}
      <TaskChip task={LONG} selected onOpen={() => {}} />
    </Stack>
  ),
}

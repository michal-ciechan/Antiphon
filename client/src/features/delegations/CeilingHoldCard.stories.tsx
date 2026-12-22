import type { Meta, StoryObj } from '@storybook/react'
import { inApp, storyApi } from '../agents/agentsSeed'
import { CeilingHoldCard } from './CeilingHoldCard'
import { WORKING_DETAIL, hold, taskRoutes } from './taskSeed'

/** A task ran into its time limit: it keeps working while a person decides whether it may go on. */
const meta: Meta<typeof CeilingHoldCard> = {
  title: 'Delegations/CeilingHoldCard',
  component: CeilingHoldCard,
  decorators: [inApp],
  beforeEach: () => storyApi(taskRoutes(WORKING_DETAIL)),
}
export default meta

type Story = StoryObj<typeof CeilingHoldCard>

/** Four hours are up: continue, extend by some minutes, or cancel. */
export const TimeIsUp: Story = { args: { detail: { ...WORKING_DETAIL, ceilingHold: hold() } } }

/** The last limit: only a command line can extend it now. */
export const LastLimit: Story = {
  args: {
    detail: {
      ...WORKING_DETAIL,
      ceilingHold: hold({ capReached: true, nextCeilingMinutes: 720, phaseKind: null, phaseLimitMinutes: null, phaseDeadlineAt: null }),
    },
  },
}

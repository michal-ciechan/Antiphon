import type { Meta, StoryObj } from '@storybook/react'
import { BOARD_ID, inApp, storyApi } from '../agents/agentsSeed'
import { SessionTabs } from './SessionTabs'
import { RUNNING, STUCK, cardRoutes } from './cardSeed'

/** A card's Sessions tab: the terminals of the agents that worked on it. */
const meta: Meta<typeof SessionTabs> = {
  title: 'Board/SessionTabs',
  component: SessionTabs,
  args: { boardId: BOARD_ID },
  decorators: [inApp],
  beforeEach: () => storyApi(cardRoutes(RUNNING)),
}
export default meta

type Story = StoryObj<typeof SessionTabs>

/** A running session, with an older one in the list. */
export const Running: Story = { args: { sessions: RUNNING.sessions } }

/** The session ended and cannot be resumed as it was. */
export const CannotResume: Story = { args: { sessions: STUCK.sessions } }

/** No agent has worked on the card. */
export const Empty: Story = { args: { sessions: [] } }

import type { Meta, StoryObj } from '@storybook/react'
import { inApp, storyApi } from '../agents/agentsSeed'
import { CardDiscussionPanel } from './CardDiscussionPanel'
import { DECIDE, cardRoutes } from './cardSeed'

/** A card's Discussion tab, shared with the issue it came from. */
const meta: Meta<typeof CardDiscussionPanel> = {
  title: 'Board/CardDiscussionPanel',
  component: CardDiscussionPanel,
  args: { cardId: DECIDE.id },
  decorators: [inApp],
  beforeEach: () => storyApi(cardRoutes(DECIDE)),
}
export default meta

type Story = StoryObj<typeof CardDiscussionPanel>

/** A comment from GitHub, one from a teammate, and one from the agent. */
export const Busy: Story = {}

/** Nobody has said anything. */
export const Empty: Story = { beforeEach: () => storyApi({ 'GET /api/cards/:id/discussion': [] }) }

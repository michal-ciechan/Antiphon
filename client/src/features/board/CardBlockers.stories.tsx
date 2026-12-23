import { Box } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import { inApp, storyApi } from '../agents/agentsSeed'
import { CardBlockers } from './CardBlockers'
import { RUNNING, STUCK, cardRoutes } from './cardSeed'

/** The card sidebar's list of what has to land first, at the sidebar's width. */
const meta: Meta<typeof CardBlockers> = {
  title: 'Board/CardBlockers',
  component: CardBlockers,
  decorators: [(Story) => <Box w={320}><Story /></Box>, inApp],
}
export default meta

type Story = StoryObj<typeof CardBlockers>

/** One open blocker, one done and archived, and a card that waits for this one. */
export const Blocked: Story = { args: { card: STUCK }, beforeEach: () => storyApi(cardRoutes(STUCK)) }

/** Nothing in the way. */
export const Empty: Story = { args: { card: RUNNING }, beforeEach: () => storyApi(cardRoutes(RUNNING)) }

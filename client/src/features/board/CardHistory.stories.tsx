import type { Meta, StoryObj } from '@storybook/react'
import { inApp, storyApi } from '../agents/agentsSeed'
import { CardHistory } from './CardHistory'
import { COLUMNS, DECIDE, cardRoutes } from './cardSeed'

/** A card's History tab: every move and edit, newest first. */
const meta: Meta<typeof CardHistory> = {
  title: 'Board/CardHistory',
  component: CardHistory,
  args: { cardId: DECIDE.id, columns: COLUMNS },
  decorators: [inApp],
  beforeEach: () => storyApi(cardRoutes(DECIDE)),
}
export default meta

type Story = StoryObj<typeof CardHistory>

/** Six entries: moved for a decision, unblocked, edited, reopened, reordered and started. */
export const Busy: Story = {}

/** A card nobody has moved or edited. */
export const Empty: Story = { beforeEach: () => storyApi({ 'GET /api/cards/:id/revisions': [] }) }

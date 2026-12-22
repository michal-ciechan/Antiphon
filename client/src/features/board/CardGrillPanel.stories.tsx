import type { Meta, StoryObj } from '@storybook/react'
import { inApp, storyApi } from '../agents/agentsSeed'
import { CardGrillPanel } from './CardGrillPanel'
import { DECIDE, RUNNING, cardRoutes } from './cardSeed'

/** A card's Grill tab: an agent asks people questions about the card, and their answers change it. */
const meta: Meta<typeof CardGrillPanel> = {
  title: 'Board/CardGrillPanel',
  component: CardGrillPanel,
  args: { cardId: DECIDE.id },
  decorators: [inApp],
  beforeEach: () => storyApi(cardRoutes(DECIDE)),
}
export default meta

type Story = StoryObj<typeof CardGrillPanel>

/** Two people disagree on one question, one is settled, one is open, and the agent proposes a new description. */
export const PeopleDisagree: Story = {}

/** Nobody has been asked anything yet. */
export const Empty: Story = { args: { cardId: RUNNING.id }, beforeEach: () => storyApi(cardRoutes(RUNNING)) }

/** Phone. */
export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } } }

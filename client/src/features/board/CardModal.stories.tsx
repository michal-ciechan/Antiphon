import type { Meta, StoryObj } from '@storybook/react'
import { screen, userEvent } from 'storybook/test'
import type { CardDto } from '../../api/boards'
import { BOARD_ID, inApp, storyApi } from '../agents/agentsSeed'
import { CardModal } from './CardModal'
import { COLUMNS, DECIDE, REVIEW, RUNNING, STUCK, cardRoutes } from './cardSeed'

/** A card opened full screen, in the states Pages/Board does not reach. */
const meta: Meta<typeof CardModal> = {
  title: 'Board/CardModal',
  component: CardModal,
  args: { boardId: BOARD_ID, columns: COLUMNS, opened: true, onClose: () => {} },
  parameters: { layout: 'fullscreen' },
  decorators: [inApp],
}
export default meta

type Story = StoryObj<typeof CardModal>
const showing = (card: CardDto): Story => ({ args: { card }, beforeEach: () => storyApi(cardRoutes(card)) })
const openTab = (name: RegExp) => async () => {
  await userEvent.click(await screen.findByRole('tab', { name }))
}

/** A person has to decide: the question sits above the tabs. */
export const NeedsDecision: Story = showing(DECIDE)

/** An agent is working on it; its terminal is the first thing shown. */
export const InProgress: Story = showing(RUNNING)

/** Finished work, with the diff to read. */
export const ReviewTheDiff: Story = { ...showing(REVIEW), play: openTab(/Diff/) }

/** Blocked by another card, overdue, and its session cannot be resumed. */
export const BlockedAndFailed: Story = showing(STUCK)

/** A new card. */
export const Create: Story = { ...showing(DECIDE), args: { card: null } }

/** Phone: the decision, with the card's thread below. */
export const NeedsDecisionOnPhone: Story = { ...NeedsDecision, globals: { viewport: { value: 'iphone12' } } }

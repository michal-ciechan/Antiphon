import type { Meta, StoryObj } from '@storybook/react'
import { status } from '../../stories/support/stubApi'
import { BOARD_ID, inApp, storyApi } from '../agents/agentsSeed'
import { DiffReview } from './DiffReview'
import { DIFF, REVIEW, cardRoutes } from './cardSeed'

/** A finished card's Diff tab: read the change, comment to the agent, or open the pull request. */
const meta: Meta<typeof DiffReview> = {
  title: 'Board/DiffReview',
  component: DiffReview,
  args: { boardId: BOARD_ID, card: REVIEW },
  decorators: [inApp],
  beforeEach: () => storyApi(cardRoutes(REVIEW)),
}
export default meta

type Story = StoryObj<typeof DiffReview>

/** Two files. A pull request can be opened only once the card is Done, so the button is off. */
export const TwoFiles: Story = {}

/** The card is Done, so its pull request can be opened. */
export const ReadyForAPullRequest: Story = { args: { card: { ...REVIEW, status: 'Done' } } }

/** The branch has no changes. */
export const NoChanges: Story = { beforeEach: () => storyApi({ ...cardRoutes(REVIEW), 'GET /api/cards/:id/diff': { ...DIFF, files: [] } }) }

/** The diff could not be read. */
export const LoadError: Story = {
  beforeEach: () => storyApi({ ...cardRoutes(REVIEW), 'GET /api/cards/:id/diff': status(409, { title: 'The worktree is gone' }) }),
}

import { notifications, notificationsStore } from '@mantine/notifications'
import type { Meta, StoryObj } from '@storybook/react'
import { fireEvent, screen, within } from 'storybook/test'
import { status } from '../../stories/support/stubApi'
import { BOARD_ID, inApp, storyApi } from '../agents/agentsSeed'
import { DiffReview } from './DiffReview'
import { DIFF, REVIEW, cardRoutes } from './cardSeed'
import { NOT_SENT, TOO_LONG, UNKNOWN } from './deliveryErrorSeed'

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

/**
 * Sends one comment, then keeps the message about it open: a story is looked at for longer than a message lasts.
 * Plain events leave the focus where it is, so no cursor blinks in a picture of the story.
 */
const sendsAComment: Story['play'] = async ({ canvasElement }) => {
  const canvas = within(canvasElement)
  await fireEvent.click(await canvas.findByLabelText('Comment on src/Webhooks/DeliveryJob.cs new line 23'))
  await fireEvent.change(await canvas.findByLabelText('Comment for src/Webhooks/DeliveryJob.cs new line 23'), {
    target: { value: 'Stop after the last attempt.' },
  })
  await fireEvent.click(canvas.getByLabelText('Send comment for src/Webhooks/DeliveryJob.cs new line 23'))
  await screen.findByRole('alert')
  notifications.updateState(notificationsStore, (shown) => shown.map((one) => ({ ...one, autoClose: false as const })))
}
const commentAnswers = (answer: unknown): Story['beforeEach'] => () => {
  notifications.clean()
  return storyApi({ ...cardRoutes(REVIEW), 'POST /api/cards/:id/comments': answer })
}

/** The runner did not answer, so nobody knows whether the comment reached the agent (409). */
export const CommentUnknown: Story = { beforeEach: commentAnswers(UNKNOWN.comment), play: sendsAComment }

/** The runner could not be reached, so the comment was not sent (503). */
export const CommentNotSent: Story = { beforeEach: commentAnswers(NOT_SENT.comment), play: sendsAComment }

/** The comment is above the limit of the runner's connection: nothing was sent, and sending it again does not help (413). */
export const CommentTooLong: Story = { beforeEach: commentAnswers(TOO_LONG.comment), play: sendsAComment }

import type { Meta, StoryObj } from '@storybook/react'
import { SessionMessageQueue } from './SessionMessageQueue'
import { QUEUED, TROUBLED, inApp, queueOf, session, sessionRoutes, storyApi } from './agentsSeed'

/** The terminal dialog's Messages tab: write to a live agent now, or leave it a message for when it finishes its turn. */
const meta: Meta<typeof SessionMessageQueue> = {
  title: 'Agents/SessionMessageQueue',
  component: SessionMessageQueue,
  args: { sessionId: session(1).id },
  decorators: [inApp],
}
export default meta

type Story = StoryObj<typeof SessionMessageQueue>

/** The agent is mid-turn with three messages waiting, one of them from a schedule. */
export const WaitingForTheTurnToEnd: Story = { beforeEach: () => storyApi(sessionRoutes()) }

/** Nothing queued and the agent is idle. */
export const Empty: Story = { beforeEach: () => storyApi(sessionRoutes(queueOf())) }

/** Two messages that need a person: one gave up after five tries, one was sent but never confirmed. */
export const NotDelivered: Story = { beforeEach: () => storyApi(sessionRoutes(queueOf({ messages: TROUBLED }))) }

/** An open menu in the agent's terminal blocks every message. */
export const BlockedByAMenu: Story = {
  beforeEach: () =>
    storyApi(
      sessionRoutes(
        queueOf({
          modalBlocked: true, modalBlockedReason: 'Remote Control menu blocks input',
          messages: QUEUED.slice(0, 1).map((message) => ({ ...message, modalBlocked: true, deliveryAttempts: 2 })),
        }),
      ),
    ),
}

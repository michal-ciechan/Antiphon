import type { Meta, StoryObj } from '@storybook/react'
import { userEvent, within } from 'storybook/test'
import { SmartComposer } from './SmartComposer'
import { inApp, queueOf, session, sessionRoutes, storyApi } from './agentsSeed'

/** The box for writing to an agent, used under the terminal, in Messages and beside the files view. */
const meta: Meta<typeof SmartComposer> = {
  title: 'Agents/SmartComposer',
  component: SmartComposer,
  args: { sessionId: session(1).id },
  decorators: [inApp],
  beforeEach: () => storyApi(sessionRoutes()),
}
export default meta

type Story = StoryObj<typeof SmartComposer>

const write = async (canvasElement: HTMLElement, text: string) => userEvent.type(await within(canvasElement).findByRole('textbox'), text)

/** Empty, set to send now. The three icons choose: type into the terminal, send now, or queue for later. */
export const Ready: Story = {}

/** A longer message, queued until the agent's turn ends. */
export const QueueALongMessage: Story = {
  args: { defaultMode: 'queue' },
  play: async ({ canvasElement }) =>
    write(
      canvasElement,
      'Check whether refunds take the same path as payouts.{Shift>}{Enter}{/Shift}If so, list the callers here first.',
    ),
}

/** Typing `/re` offers the matching commands and skills. */
export const CommandSuggestions: Story = { play: async ({ canvasElement }) => write(canvasElement, '/re') }

/** Sent, and the transcript confirmed the agent received it. */
export const Delivered: Story = { play: async ({ canvasElement }) => write(canvasElement, 'Open the pull request.{Enter}') }

/** Typed into the terminal, but nothing confirms the agent received it. */
export const NotConfirmed: Story = {
  beforeEach: () =>
    storyApi({
      ...sessionRoutes(),
      'POST /api/sessions/:id/messages': queueOf({
        lastDelivery: {
          verdict: 'Unverified', confirmedBy: 'screen', degraded: true, reason: 'No prompt in the transcript after 10 s.',
          at: '2026-12-21T15:10:00Z',
        },
      }),
    }),
  play: async ({ canvasElement }) => write(canvasElement, 'Open the pull request.{Enter}'),
}

/** One row until it is pressed: the form it takes beside the files view. */
export const Collapsed: Story = { args: { collapsible: true } }

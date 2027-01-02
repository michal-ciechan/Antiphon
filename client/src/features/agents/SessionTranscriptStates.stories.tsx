import type { Meta, StoryObj } from '@storybook/react'
import { userEvent, waitFor, within } from 'storybook/test'
import { SessionTranscriptPanel } from './SessionTranscriptPanel'
import { LONG_TRANSCRIPT, STANDING_ROUTES, ago, inApp, session, storyApi } from './agentsSeed'

const lines = (count: number) => LONG_TRANSCRIPT.slice(0, count)

/** The transcript panel in the states the contract fixture does not reach (see Agents/SessionTranscriptPanel for the plain one). */
const meta: Meta<typeof SessionTranscriptPanel> = {
  title: 'Agents/Session transcript states',
  component: SessionTranscriptPanel,
  args: { sessionId: session(1).id, liveStatus: 'Running' },
  decorators: [inApp],
  beforeEach: () => storyApi(),
}
export default meta

type Story = StoryObj<typeof SessionTranscriptPanel>

/** A long session as it opens: scrolled to the newest turn, which is still running, with a message queued into it. */
export const StillRunning: Story = { args: { initialEntries: LONG_TRANSCRIPT, withComposer: true } }

/** The middle of the work: thinking, tool calls, a failing test run opened up, and the fix. */
export const FailedToolOpened: Story = {
  args: { initialEntries: lines(24) },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement)
    await userEvent.click(canvas.getAllByRole('button', { name: 'Ran tests: 1 failed' }).at(-1)!)
    await userEvent.click(canvas.getAllByRole('button', { name: 'Thinking' })[1])
  },
}

/** The Download menu of a session: its first message, last answer, every call, or everything. */
export const DownloadMenu: Story = {
  args: { initialEntries: LONG_TRANSCRIPT },
  play: async ({ canvasElement }) => userEvent.click(within(canvasElement).getByRole('button', { name: 'Download transcript' })),
}

/** The person stopped the turn. */
export const Interrupted: Story = { args: { initialEntries: lines(28) } }

/** A live session nobody has written to yet. */
export const NothingSentYet: Story = { args: { initialEntries: [], transcriptBinding: 'awaiting-input', startedAt: ago(18) } }

/** A live session whose transcript cannot be found: the panel cannot show what the agent does. */
export const CannotRead: Story = { args: { initialEntries: [], transcriptBinding: 'unbound', agentId: 'agent-1' } }

/** No transcript and nothing known about the session. */
export const Empty: Story = { args: { initialEntries: [], liveStatus: null } }

/** A standing session of 3,120 lines as it opens. */
export const StandingSession: Story = { args: { traceToggle: false }, beforeEach: () => storyApi(STANDING_ROUTES) }

/** The same after the button above the oldest step drawn was pressed: a reader going back. */
export const StandingSessionGoingBack: Story = {
  ...StandingSession,
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement)
    await userEvent.click(await canvas.findByRole('button', { name: /^Show (older|[\d,]+ earlier steps)$/ }, { timeout: 10_000 }))
    await waitFor(() => canvas.getByTestId('reader-steps').querySelectorAll('[data-step]').length > 1000)
    canvas.getByTestId('reader-steps').scrollIntoView({ block: 'start' })
  },
}

/** Phone: the running session with its composer. */
export const OnPhone: Story = {
  args: { initialEntries: LONG_TRANSCRIPT, withComposer: true }, globals: { viewport: { value: 'iphone12' } },
}

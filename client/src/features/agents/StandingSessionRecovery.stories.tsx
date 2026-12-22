import type { Meta, StoryObj } from '@storybook/react'
import { screen, userEvent, within } from 'storybook/test'
import { StandingSessionRecovery } from './StandingSessionRecovery'
import { HELD, LEAD, agentRoutes, inApp, storyApi } from './agentsSeed'

/** The Agents page's recovery block: how an agent whose conversation was lost gets one back. */
const meta: Meta<typeof StandingSessionRecovery> = {
  title: 'Agents/StandingSessionRecovery',
  component: StandingSessionRecovery,
  args: { agent: HELD },
  parameters: { layout: 'fullscreen' },
  decorators: [inApp],
  beforeEach: () => storyApi(agentRoutes()),
}
export default meta

type Story = StoryObj<typeof StandingSessionRecovery>

/** Resuming failed three times: retry, pick another conversation, or start fresh. */
export const NeedsADecision: Story = {}

/** The list of earlier conversations, one of which cannot be resumed. */
export const PickAConversation: Story = {
  play: async ({ canvasElement }) => {
    await userEvent.click(within(canvasElement).getByRole('button', { name: 'Resume previous conversation' }))
    await screen.findByText(/Unavailable/)
  },
}

/** Confirming a fresh start, which leaves the old conversation behind. */
export const ConfirmAFreshStart: Story = {
  play: async ({ canvasElement }) => {
    await userEvent.click(within(canvasElement).getByRole('button', { name: 'Start fresh' }))
    await screen.findByText(/Unavailable/)
  },
}

/** A healthy running agent: only the quiet link is left. */
export const NothingWrong: Story = { args: { agent: LEAD } }

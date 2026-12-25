import type { Meta, StoryObj } from '@storybook/react'
import { screen, userEvent, within } from 'storybook/test'
import { NEVER, status } from '../../stories/support/stubApi'
import { inApp, storyApi } from '../agents/agentsSeed'
import { AttentionPanel } from './AttentionPanel'
import { BLOCKED_ROW, LEAKED_ROW, attentionOf, attentionRoutes } from './attentionSeed'

/** The attention list itself (see Pages/Attention for the page): everything that is stuck, worst first. */
const meta: Meta<typeof AttentionPanel> = {
  title: 'Attention/AttentionPanel',
  component: AttentionPanel,
  parameters: { layout: 'fullscreen' },
  decorators: [inApp],
  beforeEach: () => storyApi(attentionRoutes()),
}
export default meta

type Story = StoryObj<typeof AttentionPanel>

/** A busy afternoon: three things only a person can move, three broken, three suspect, one failure folded away. */
export const Busy: Story = {}

/** Answering a delegate's question without leaving the list. */
export const AnswerInline: Story = {
  beforeEach: () => storyApi(attentionRoutes(attentionOf([BLOCKED_ROW]))),
  play: async ({ canvasElement }) => userEvent.click(await within(canvasElement).findByRole('button', { name: 'Answer it' })),
}

/** Killing a session asks first. */
export const ConfirmKill: Story = {
  beforeEach: () => storyApi(attentionRoutes(attentionOf([LEAKED_ROW]))),
  play: async ({ canvasElement }) => {
    await userEvent.click(await within(canvasElement).findByRole('button', { name: 'Kill session' }))
    await screen.findByRole('button', { name: 'Leave it running' })
  },
}

/** A quiet day, but the runner did not answer, so leaked sessions are unknown. */
export const NothingStuck: Story = { beforeEach: () => storyApi(attentionRoutes(attentionOf([], { runnerConsulted: false }))) }

/** Still loading. */
export const Loading: Story = { beforeEach: () => storyApi({ ...attentionRoutes(), 'GET /api/attention': NEVER }) }

/** The list could not be read. */
export const LoadError: Story = {
  beforeEach: () => storyApi({ ...attentionRoutes(), 'GET /api/attention': status(500, { title: 'The attention list timed out' }) }),
}

/** Phone. */
export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } } }

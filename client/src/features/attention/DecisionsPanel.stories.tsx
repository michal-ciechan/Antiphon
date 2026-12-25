import type { Meta, StoryObj } from '@storybook/react'
import { screen, userEvent, within } from 'storybook/test'
import { status } from '../../stories/support/stubApi'
import { inApp, storyApi } from '../agents/agentsSeed'
import { DecisionsPanel } from './DecisionsPanel'
import { attentionOf, attentionRoutes } from './attentionSeed'

/** The Orchestrator page's Decisions tab: the cards that wait for a person to decide. */
const meta: Meta<typeof DecisionsPanel> = {
  title: 'Attention/DecisionsPanel',
  component: DecisionsPanel,
  parameters: { layout: 'fullscreen' },
  decorators: [inApp],
  beforeEach: () => storyApi(attentionRoutes()),
}
export default meta

type Story = StoryObj<typeof DecisionsPanel>

/** Two decisions, one of them a day old. */
export const Waiting: Story = {}

/** Recording a decision: it is written as the reason for moving the card to another column. */
export const Decide: Story = {
  play: async ({ canvasElement }) => {
    await userEvent.click((await within(canvasElement).findAllByRole('button', { name: /decide|decision/i }))[0])
    await screen.findByRole('dialog')
  },
}

/** Nothing to decide. */
export const Empty: Story = { beforeEach: () => storyApi(attentionRoutes(attentionOf([]))) }

/** The decisions could not be read. */
export const LoadError: Story = {
  beforeEach: () => storyApi({ ...attentionRoutes(), 'GET /api/attention': status(500, { title: 'The attention list timed out' }) }),
}

/** Phone. */
export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } } }

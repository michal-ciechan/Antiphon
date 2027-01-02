import type { Meta, StoryObj } from '@storybook/react'
import { userEvent, within } from 'storybook/test'
import { NEVER, status } from '../../stories/support/stubApi'
import { AgentsPage } from './AgentsPage'
import { DOCS, HELD, LEAD, NIGHTLY, WEBHOOKS, agentRoutes, inApp, storyApi } from './agentsSeed'

/** The Agents page (`/agents`): every agent as a card, and the picked one's detail below. */
const meta: Meta<typeof AgentsPage> = {
  title: 'Pages/Agents',
  component: AgentsPage,
  parameters: { layout: 'fullscreen', path: `/agents?agent=${LEAD.id}` },
  decorators: [inApp],
  beforeEach: () => storyApi(agentRoutes()),
}
export default meta

type Story = StoryObj<typeof AgentsPage>

/** Eight agents in every condition, with a working one picked: its badges, its queue and its files. */
export const WorkingAgent: Story = {}

/** A live agent between turns: nothing queued, nothing running. */
export const IdleAgent: Story = { parameters: { path: `/agents?agent=${WEBHOOKS.id}` } }

/** An always-on agent that keeps crashing, with its next restart counting down. */
export const FailedAgent: Story = { parameters: { path: `/agents?agent=${NIGHTLY.id}` } }

/** An agent whose conversation could not be resumed: a person has to choose how it comes back. */
export const NeedsARecoveryDecision: Story = { parameters: { path: `/agents?agent=${HELD.id}` } }

/** An agent nobody has started yet. */
export const NeverStarted: Story = { parameters: { path: `/agents?agent=${DOCS.id}` } }

/** The failed agent's incidents, newest first. */
export const Incidents: Story = {
  parameters: { path: `/agents?agent=${NIGHTLY.id}` },
  play: async ({ canvasElement }) => {
    await userEvent.click(await within(canvasElement).findByRole('button', { name: 'Incidents' }))
  },
}

/** The existing switch includes archived workers. The proposed badge distinguishes them from recently stopped workers. */
export const ArchivedWorkers: Story = {
  parameters: { path: '/agents?workers=all' },
  beforeEach: () => storyApi(agentRoutes([
    { ...DOCS, name: 'task-a1b2c3d4', status: 'Stopped', workerArchivedAt: '2026-10-01T00:00:00Z' },
    { ...WEBHOOKS, name: 'task-e5f6a7b8', status: 'Stopped', liveSession: null, working: false },
  ])),
}

/** No agents yet. */
export const Empty: Story = { parameters: { path: '/agents' }, beforeEach: () => storyApi(agentRoutes([])) }

/** The list has not answered yet. */
export const Loading: Story = {
  parameters: { path: '/agents' }, beforeEach: () => storyApi({ ...agentRoutes(), 'GET /api/agents': NEVER }),
}

/** The list could not be read. */
export const LoadError: Story = {
  parameters: { path: '/agents' },
  beforeEach: () => storyApi({ ...agentRoutes(), 'GET /api/agents': status(503, { title: 'The database is not reachable' }) }),
}

/** Phone: the working agent's detail sits below all eight cards. */
export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } } }

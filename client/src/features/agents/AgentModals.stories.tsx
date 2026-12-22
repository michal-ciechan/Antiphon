import type { Meta, StoryObj } from '@storybook/react'
import { screen, userEvent } from 'storybook/test'
import { AgentAddWorkModal } from './AgentAddWorkModal'
import { AgentCliModal } from './AgentCliModal'
import { AgentCreateModal } from './AgentCreateModal'
import { AgentSettingsModal } from './AgentSettingsModal'
import { DOCS, LEAD, LEDGER, agentRoutes, inApp, storyApi } from './agentsSeed'

const noop = () => {}

/** The four dialogs of the Agents page: New Agent, Agent Settings, the terminal, and Add work. */
const meta: Meta = {
  title: 'Agents/Dialogs',
  parameters: { layout: 'fullscreen' },
  decorators: [inApp],
  beforeEach: () => storyApi(agentRoutes()),
}
export default meta

type Story = StoryObj

/** New Agent as it opens, with the Orchestrator preset already picked. */
export const Create: Story = { render: () => <AgentCreateModal opened onClose={noop} /> }

/** New Agent on a phone. */
export const CreateOnPhone: Story = { ...Create, globals: { viewport: { value: 'iphone12' } } }

/** Settings of a running agent whose instructions have changed since it started. */
export const Settings: Story = {
  render: () => <AgentSettingsModal agent={LEDGER} opened onClose={noop} onDeleted={noop} />,
  beforeEach: () => storyApi(agentRoutes([{ ...LEDGER, bundlesOutOfDate: true }])),
}

/** The terminal of a working agent: what it is doing now, and a box to type into. */
export const Terminal: Story = { render: () => <AgentCliModal agent={LEAD} remoteControl opened onClose={noop} /> }

/** The terminal dialog's Transcript tab: the same work as readable turns. */
export const TerminalTranscript: Story = {
  ...Terminal,
  play: async () => {
    await userEvent.click(await screen.findByRole('tab', { name: 'Transcript' }))
  },
}

/** The terminal dialog when nothing is running: start the agent, or start it fresh. */
export const TerminalNotRunning: Story = { render: () => <AgentCliModal agent={DOCS} remoteControl={false} opened onClose={noop} /> }

/** Add work: a new card, queued on the agent, which starts at once. */
export const AddWork: Story = { render: () => <AgentAddWorkModal agent={LEAD} opened onClose={noop} /> }

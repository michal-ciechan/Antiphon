import type { Meta, StoryObj } from '@storybook/react'
import { userEvent, within } from 'storybook/test'
import { AgentSchedulesTab } from './AgentSchedulesTab'
import { LEAD, agentRoutes, inApp, storyApi } from './agentsSeed'

/** The terminal dialog's Schedules tab: prompts sent to this agent on a timer. */
const meta: Meta<typeof AgentSchedulesTab> = {
  title: 'Agents/AgentSchedulesTab',
  component: AgentSchedulesTab,
  args: { agentId: LEAD.id, agentName: LEAD.name },
  decorators: [inApp],
  beforeEach: () => storyApi(agentRoutes()),
}
export default meta

type Story = StoryObj<typeof AgentSchedulesTab>

/** Three schedules (one failing, one switched off) and the new-schedule form set to Daily. */
export const WithSchedules: Story = {
  play: async ({ canvasElement }) => userEvent.click(await within(canvasElement).findByText('Daily')),
}

/** No schedules yet. */
export const Empty: Story = { beforeEach: () => storyApi({ 'GET /api/schedules': { schedules: [] } }) }

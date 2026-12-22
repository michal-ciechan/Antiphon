import type { Meta, StoryObj } from '@storybook/react'
import { inApp, session, storyApi } from '../agents/agentsSeed'
import { AttentionInspectionDrawer } from './AttentionInspectionDrawer'
import { CENSUS_ROW, UNOWNED_ROW, attentionRoutes } from './attentionSeed'

/** What the attention list opens for a row that has no task and no agent. */
const meta: Meta<typeof AttentionInspectionDrawer> = {
  title: 'Attention/AttentionInspectionDrawer',
  component: AttentionInspectionDrawer,
  args: { items: [UNOWNED_ROW, CENSUS_ROW] },
  parameters: { layout: 'fullscreen' },
  decorators: [inApp],
  beforeEach: () => storyApi(attentionRoutes()),
}
export default meta

type Story = StoryObj<typeof AttentionInspectionDrawer>

/** A running session nothing owns, with its transcript. */
export const Session: Story = { parameters: { path: `/attention?session=${session(4).id}` } }

/** Leftover processes counted on one machine. */
export const LeftoverProcesses: Story = { parameters: { path: '/attention?census=census-1' } }

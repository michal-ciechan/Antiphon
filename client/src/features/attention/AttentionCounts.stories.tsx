import type { Meta, StoryObj } from '@storybook/react'
import { inApp, storyApi } from '../agents/agentsSeed'
import { AttentionGlance } from './AttentionGlance'
import { attentionRoutes } from './attentionSeed'

/** The three counts above the cockpit that lead to the attention list. */
const meta: Meta = {
  title: 'Attention/Counts',
  decorators: [inApp],
  beforeEach: () => storyApi(attentionRoutes()),
}
export default meta

/** Each shows nothing at all when its count is zero. */
export const Busy: StoryObj = { render: () => <AttentionGlance /> }

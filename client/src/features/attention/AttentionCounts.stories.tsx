import { Stack, Text } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import { inApp, storyApi } from '../agents/agentsSeed'
import { AttentionGlance } from './AttentionGlance'
import { DecisionsBadge } from './DecisionsBadge'
import { attentionRoutes } from './attentionSeed'

/** The two counts that lead to the attention list: the header's Decisions badge and Home's three chips. */
const meta: Meta = {
  title: 'Attention/Counts',
  decorators: [inApp],
  beforeEach: () => storyApi(attentionRoutes()),
}
export default meta

/** Both on the same afternoon. Each shows nothing at all when its count is zero. */
export const Busy: StoryObj = {
  render: () => (
    <Stack align="flex-start">
      <Text size="sm">In the header</Text>
      <DecisionsBadge />
      <Text size="sm">On Home</Text>
      <AttentionGlance />
    </Stack>
  ),
}

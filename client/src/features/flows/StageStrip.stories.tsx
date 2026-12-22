import { Stack, Text } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import { STRIPS } from './changeSeed'
import { StageStrip } from './StageStrip'

/** The strip a change carries everywhere (home, change page, review run, card): one chip per stage of its flow. */
const meta: Meta<typeof StageStrip> = { title: 'Flows/Stage strip', component: StageStrip, parameters: { layout: 'fullscreen' } }
export default meta

type Story = StoryObj<typeof StageStrip>

const all = (compact: boolean) => (
  <Stack gap="lg">
    {STRIPS.map(({ name, strip }) => (
      <Stack key={name} gap={4}>
        <Text size="xs" c="dimmed">
          {name}
        </Text>
        <StageStrip strip={strip} compact={compact} />
      </Stack>
    ))}
  </Stack>
)

/** Every state a stage can be in, as on the change page. */
export const EveryState: Story = { render: () => all(false) }

/** The same strips as list rows show them: smaller, without the flow. */
export const Compact: Story = { render: () => all(true) }

export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, render: () => all(false) }

import { Group, Stack, Text } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import type { ReactNode } from 'react'
import type { CardDto } from '../../api/boards'
import { NOW, inApp, storyApi } from '../agents/agentsSeed'
import { CardAxisBadges } from './CardAxisBadges'
import { ReviewChip } from './ReviewChip'
import { DECIDE, IMPORTED, RUNNING, STUCK } from './cardSeed'

/** The small badges on a card: how important, how urgent, when due, blocked, and "review" for an issue from outside. */
const meta: Meta = {
  title: 'Board/Card badges',
  decorators: [inApp],
  beforeEach: () => storyApi(),
}
export default meta

const Row = ({ name, children }: { name: string; children: ReactNode }) => (
  <Group>
    <Text size="sm" w={260}>{name}</Text>
    {children}
  </Group>
)
const axis = (name: string, card: CardDto) => <Row name={name}><CardAxisBadges card={card} now={new Date(NOW)} /></Row>

/** The combinations a board shows. A card that is ordinary in every way has no badge. */
export const AllStates: StoryObj = {
  render: () => (
    <Stack>
      {axis('Important and due this week', DECIDE)}
      {axis('Important', RUNNING)}
      {axis('Blocked and overdue', STUCK)}
      {axis('Critical and urgent now', { ...DECIDE, importance: 'Critical', effectiveUrgency: 'Now', dueAt: null })}
      {axis('Ordinary', IMPORTED)}
      <Row name="Raised by somebody outside the team"><ReviewChip /></Row>
    </Stack>
  ),
}

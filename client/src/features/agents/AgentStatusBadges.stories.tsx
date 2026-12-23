import { Group, Table, Text } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import type { ReactNode } from 'react'
import { AgentActivityBadge } from './AgentActivityBadge'
import { SessionContextBadge } from './SessionContextBadge'
import { SessionWorkingBadge } from './SessionWorkingBadge'
import { DOCS, HELD, LEAD, NIGHTLY, PAYOUTS, SUSPENDED, WEBHOOKS, inApp, queueOf, session, storyApi } from './agentsSeed'
import { NEVER } from '../../stories/support/stubApi'

const WORKING = session(1).id
const IDLE = session(3).id

/** The three small badges that say what an agent or its session is doing, in every state they have. */
const meta: Meta = {
  title: 'Agents/Status badges',
  decorators: [inApp],
  beforeEach: () =>
    storyApi({
      [`GET /api/sessions/${WORKING}/messages`]: queueOf({ working: true }),
      [`GET /api/sessions/${IDLE}/messages`]: queueOf(),
      'GET /api/sessions/:id/messages': NEVER,
    }),
}
export default meta

function Row({ name, children }: { name: string; children: ReactNode }) {
  return (
    <Table.Tr>
      <Table.Td w={260}>
        <Text size="sm">{name}</Text>
      </Table.Td>
      <Table.Td>
        <Group gap="xs">{children}</Group>
      </Table.Td>
    </Table.Tr>
  )
}

/** Every state side by side. On the Agents page an idle agent shows no badge at all, so its row is empty there. */
export const AllStates: StoryObj = {
  render: () => (
    <Table maw={900} verticalSpacing="sm">
      <Table.Thead>
        <Table.Tr>
          <Table.Th>State</Table.Th>
          <Table.Th>Badge</Table.Th>
        </Table.Tr>
      </Table.Thead>
      <Table.Tbody>
        <Row name="Agent: mid-turn"><AgentActivityBadge agent={LEAD} showIdle /></Row>
        <Row name="Agent: live, between turns"><AgentActivityBadge agent={WEBHOOKS} showIdle /></Row>
        <Row name="Agent: waiting for a person"><AgentActivityBadge agent={PAYOUTS} showIdle /></Row>
        <Row name="Agent: failed"><AgentActivityBadge agent={NIGHTLY} showIdle /></Row>
        <Row name="Agent: disconnected"><AgentActivityBadge agent={HELD} showIdle /></Row>
        <Row name="Agent: stopped"><AgentActivityBadge agent={SUSPENDED} showIdle /></Row>
        <Row name="Agent: never started"><AgentActivityBadge agent={DOCS} showIdle /></Row>
        <Row name="Session: working"><SessionWorkingBadge sessionId={WORKING} /></Row>
        <Row name="Session: idle"><SessionWorkingBadge sessionId={IDLE} /></Row>
        <Row name="Session: not answered yet"><SessionWorkingBadge sessionId="unknown" /></Row>
        <Row name="Context: 41%, 83%, 94%">
          <SessionContextBadge fullness={0.41} state="Known" />
          <SessionContextBadge fullness={0.83} state="Known" />
          <SessionContextBadge fullness={0.94} state="Known" />
        </Row>
        <Row name="Context: no turns yet"><SessionContextBadge fullness={null} state="NoUsageYet" /></Row>
        <Row name="Context: compacted"><SessionContextBadge fullness={null} state="Compacted" /></Row>
        <Row name="Context: cleared"><SessionContextBadge fullness={null} state="Cleared" /></Row>
        <Row name="Context: not known"><SessionContextBadge fullness={null} /></Row>
      </Table.Tbody>
    </Table>
  ),
}

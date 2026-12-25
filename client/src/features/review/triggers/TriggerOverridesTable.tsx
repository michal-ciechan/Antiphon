import { UserAvatar } from '../../../shared/people/UserAvatar'
import { Stack, Table, Text, Title } from '@mantine/core'
import { PrRef } from '../../../shared/PrRef'
import type { TriggerOverride } from '../../../api/reviewEngine'
import { ruleOrigin, triggerDate } from './useTriggerPolicy'

export function TriggerOverridesTable({ overrides }: { overrides: TriggerOverride[] }) {
  return (
    <Stack gap="xs">
      <Title order={3}>Overrides</Title>
      {overrides.length === 0 ? <Text size="sm" c="dimmed">No recorded overrides.</Text> : (
        <Table.ScrollContainer minWidth={720}>
          <Table fz="sm" striped>
            <Table.Thead><Table.Tr>
              {['Scope', 'Fields', 'Rule', 'Actor', 'Reason', 'Recorded', 'Status']
                .map((heading) => <Table.Th key={heading}>{heading}</Table.Th>)}
            </Table.Tr></Table.Thead>
            <Table.Tbody>{overrides.map((override) => (
              <Table.Tr key={override.id}>
                <Table.Td>{override.pr == null
                  ? <>User <UserAvatar login={override.userLogin ?? ''} size="xs" /> · {override.repo}</>
                  : <>PR <PrRef repo={override.repo} number={override.pr} full dimmed={false} /></>}</Table.Td>
                <Table.Td>{override.fields.join(', ')}</Table.Td>
                <Table.Td>{ruleOrigin(override.rule)}</Table.Td>
                <Table.Td><UserAvatar login={override.actor} size="xs" /></Table.Td>
                <Table.Td>{override.reason}</Table.Td>
                <Table.Td>{triggerDate(override.createdAt)}</Table.Td>
                <Table.Td>{override.removedAt
                  ? `Removed ${triggerDate(override.removedAt)}${override.removedBy ? ` by ${override.removedBy}` : ''}`
                  : 'Active'}</Table.Td>
              </Table.Tr>
            ))}</Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      )}
    </Stack>
  )
}

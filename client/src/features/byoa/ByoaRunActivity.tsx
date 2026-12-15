import { Badge, Group, Paper, Table, Text } from '@mantine/core'
import { ByoaIcon } from './ByoaIcon'
import { useByoaRunActivity } from './useByoa'
import { UserAvatar } from '../../shared/people/UserAvatar'

/**
 * GitHub #113: what agents did on this review run with BYOA keys, newest first: who (the key's owner), which key, the
 * request, its status, and whether it was refused. Shown on the run's Timeline; renders nothing when no key touched
 * the run. `enabled` is false in the fake review API mode, which has no server to ask.
 */
export function ByoaRunActivity({ runId, enabled }: { runId: string; enabled: boolean }) {
  const activity = useByoaRunActivity(runId, enabled)
  const rows = activity.data ?? []
  if (!enabled || rows.length === 0) return null
  return (
    <Paper withBorder radius="md" p="xs" data-testid="byoa-run-activity">
      <Group gap={6} mb={6}>
        <ByoaIcon size={16} />
        <Text size="xs" fw={700} tt="uppercase" c="dimmed">
          Via BYOA
        </Text>
        <Text size="xs" c="dimmed">
          {rows.length} request{rows.length === 1 ? '' : 's'} made with BYOA keys
        </Text>
      </Group>
      <Table fz="xs" verticalSpacing={3}>
        <Table.Tbody>
          {rows.map((r) => (
            <Table.Tr key={r.id}>
              <Table.Td>{new Date(r.at).toLocaleString()}</Table.Td>
              <Table.Td>
                <UserAvatar login={r.ownerLogin} size="sm" />{' '}
                <Badge size="xs" variant="light" color="grape" radius="sm" tt="none">
                  via BYOA · {r.keyName}
                </Badge>
              </Table.Td>
              <Table.Td ff="monospace">
                {r.method} {r.path}
              </Table.Td>
              <Table.Td>
                <Text size="xs" c={r.outcome === 'allowed' && r.statusCode < 400 ? undefined : 'danger'}>
                  {r.statusCode}
                  {r.outcome !== 'allowed' ? ` · ${r.outcome.replace('_', ' ')}` : ''}
                </Text>
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
    </Paper>
  )
}

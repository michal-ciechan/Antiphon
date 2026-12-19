import { Alert, Badge, Group, Paper, Table, Text, Title } from '@mantine/core'
import { useQuery } from '@tanstack/react-query'
import { getApiErrorMessage } from '../../../api/client'
import { reviewStatsApi } from '../../../api/reviewStats'
import { PrRef } from '../../../shared/PrRef'

/**
 * GitHub #324: the last daily reconcile of the event-enrolled repositories' tracked pull requests: how many it read, which had drifted
 * from what events said, and what it did. Reading it never contacts GitHub.
 */
export function DailyReconcile() {
  const query = useQuery({ queryKey: ['reviewStats', 'reconcile'], queryFn: reviewStatsApi.reconcile, retry: false })
  const last = query.data?.last
  return (
    <Paper withBorder p="sm">
      <Title order={3} size="md" mb="xs">Daily reconcile</Title>
      {query.error && <Alert color="red">{getApiErrorMessage(query.error, 'Could not load the daily reconcile.')}</Alert>}
      {query.data && !last && <Text size="sm">No pass yet. The first runs a few minutes after startup, then once a day.</Text>}
      {last && (
        <>
          <Text size="sm" fw={600}>
            {new Date(last.startedAt).toLocaleString()} ({last.trigger}): read {last.checked} of {last.tracked} tracked pull
            requests · {last.drifted} drifted · {last.fixed} repaired · {last.recorded} recorded for the first time · {last.failed} failed
            {last.left > 0 ? ` · ${last.left} left for the next pass` : ''}
          </Text>
          {last.items.length === 0 ? <Text size="sm" c="dimmed">Nothing had drifted.</Text> : (
            <Table.ScrollContainer minWidth={640}>
              <Table aria-label="Drifted pull requests" fz="xs" mt="xs">
                <Table.Thead>
                  <Table.Tr>
                    {['Pull request', 'What drifted', 'Action'].map(label => <Table.Th key={label}>{label}</Table.Th>)}
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {last.items.map(item => (
                    <Table.Tr key={`${item.repo}#${item.pr}`}>
                      <Table.Td>
                        <PrRef repo={item.repo} number={item.pr} runId={item.runId} full />
                      </Table.Td>
                      <Table.Td>
                        <Group gap={4}>{item.drift.map(d => <Badge key={d} size="xs" variant="light" tt="none">{d}</Badge>)}</Group>
                      </Table.Td>
                      <Table.Td>{item.error ? `${item.action}: ${item.error}` : item.action}</Table.Td>
                    </Table.Tr>
                  ))}
                </Table.Tbody>
              </Table>
            </Table.ScrollContainer>
          )}
        </>
      )}
    </Paper>
  )
}

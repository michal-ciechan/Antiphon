import { Alert, Anchor, Badge, Button, Group, Loader, Paper, Stack, Table, Text, Title } from '@mantine/core'
import { useQuery } from '@tanstack/react-query'
import { Link, useSearchParams } from 'react-router'
import { getApiErrorMessage } from '../../../api/client'
import { reviewStatsApi, type CodeHostCall, type CodeHostCallGroup } from '../../../api/reviewStats'
import { DailyReconcile } from './DailyReconcile'

/** A read of this server's measurements. Refreshing or narrowing the view never contacts GitHub. */
export function CodeHostStats() {
  const [params, setParams] = useSearchParams()
  const endpoint = params.get('endpoint')
  const caller = params.get('caller')
  const before = params.get('before')
  const query = useQuery({
    queryKey: ['reviewStats', 'code-host', endpoint, caller, before],
    queryFn: () => reviewStatsApi.codeHost(endpoint, caller, before),
    retry: false,
    gcTime: 0,
  })
  const report = query.error ? undefined : query.data

  function select(key: 'endpoint' | 'caller' | 'before', value: string | null) {
    const next = new URLSearchParams(params)
    next.delete('before')
    if (value) next.set(key, value)
    else next.delete(key)
    setParams(next)
  }

  return (
    <Stack gap="md" p="md">
      <Group justify="space-between">
        <Stack gap={2}>
          <Title order={2}>Code host calls</Title>
          <Text size="sm" c="dimmed">GitHub HTTP calls on this server. History resets on restart.</Text>
        </Stack>
        <Button size="xs" variant="default" loading={query.isFetching}
          onClick={() => before ? select('before', null) : void query.refetch()}>Refresh report</Button>
      </Group>
      {endpoint || caller ? (
        <Group gap="xs">
          {endpoint && <Badge variant="light" tt="none">{endpoint}</Badge>}
          {caller && <Badge variant="light" tt="none">{caller}</Badge>}
          <Button size="compact-xs" variant="subtle" onClick={() => setParams({})}>Clear filters</Button>
        </Group>
      ) : null}
      {query.isLoading && <Loader />}
      {query.error && <Alert color="red">{getApiErrorMessage(query.error, 'Could not load code host calls.')}</Alert>}
      {report && (report.retained === 0 ? <Alert color="gray">No GitHub calls recorded since startup.</Alert> : (
        <>
          <Stack gap={2}>
            <Text size="sm" fw={600}>
              Showing {report.matched} matches · retained {report.retained} of {report.observed} calls
            </Text>
            <Text size="xs" c="dimmed">
              {report.oldestAt && new Date(report.oldestAt).toLocaleString()} – {report.newestAt && new Date(report.newestAt).toLocaleString()}
            </Text>
          </Stack>
          {report.matched === 0 ? <Alert color="gray">No retained calls match these filters.</Alert> : (
            <>
              <Text size="sm">Sorted by total time. Select an endpoint or caller to filter both tables and the call history.</Text>
              <Breakdown dimension="Endpoint" rows={report.byEndpoint} filter={key => select('endpoint', key)} />
              <Breakdown dimension="Caller" rows={report.byCaller} filter={key => select('caller', key)} />
              <RecentCalls calls={report.recent} />
            </>
          )}
          <Group gap="xs" justify="flex-end">
            {before && <Button size="xs" variant="default" onClick={() => select('before', null)}>Latest calls</Button>}
            {report.nextBefore != null && (
              <Button size="xs" onClick={() => select('before', String(report.nextBefore))}>Older calls</Button>
            )}
          </Group>
        </>
      ))}
      <DailyReconcile />
    </Stack>
  )
}

const ms = (value: number) => value > 0 && value < 0.01 ? '<0.01' : String(Number(value.toFixed(2)))

function Breakdown({ dimension, rows, filter }: {
  dimension: 'Endpoint' | 'Caller'
  rows: CodeHostCallGroup[]
  filter: (key: string) => void
}) {
  const title = 'By ' + dimension.toLowerCase()
  return (
    <Paper withBorder p="sm">
      <Title order={3} size="md" mb="xs">{title}</Title>
      <Table.ScrollContainer minWidth={760}>
        <Table aria-label={title} highlightOnHover style={{ fontVariantNumeric: 'tabular-nums' }}>
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{dimension}</Table.Th>
              {['Calls', 'Total ms', 'p50 ms', 'p95 ms', 'Max ms', 'Sent B', 'Received B'].map(label =>
                <Table.Th key={label} ta="right" style={{ whiteSpace: 'nowrap' }}>{label}</Table.Th>)}
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {rows.map(row => (
              <Table.Tr key={row.key}>
                <Table.Td>
                  <Anchor component="button" size="sm" ta="left" style={{ overflowWrap: 'anywhere' }}
                    onClick={() => filter(row.key)}>{row.key}</Anchor>
                </Table.Td>
                <Table.Td ta="right">{row.count}</Table.Td>
                <Table.Td ta="right">{ms(row.totalMs)}</Table.Td>
                <Table.Td ta="right">{ms(row.p50Ms)}</Table.Td>
                <Table.Td ta="right">{ms(row.p95Ms)}</Table.Td>
                <Table.Td ta="right">{ms(row.maxMs)}</Table.Td>
                <Table.Td ta="right">{row.requestBytes}</Table.Td>
                <Table.Td ta="right">{row.responseBytes}</Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      </Table.ScrollContainer>
    </Paper>
  )
}

function RecentCalls({ calls }: { calls: CodeHostCall[] }) {
  return (
    <Paper withBorder p="sm">
      <Title order={3} size="md" mb="xs">Recent calls</Title>
      {calls.length === 0 ? <Text size="sm">No older calls remain in this window.</Text> : (
        <Table.ScrollContainer minWidth={1100}>
          <Table aria-label="Recent calls" highlightOnHover fz="xs">
            <Table.Thead>
              <Table.Tr>
                {['Completed', 'Endpoint', 'Caller', 'Status', 'Time ms', 'Sent B', 'Received B', 'Run', 'Event', 'Delivery'].map(label =>
                  <Table.Th key={label}>{label}</Table.Th>)}
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {calls.map(c => (
                <Table.Tr key={c.sequence}>
                  <Table.Td><time dateTime={c.at}>{new Date(c.at).toLocaleString()}</time></Table.Td>
                  <Table.Td style={{ overflowWrap: 'anywhere' }}>{c.endpoint}</Table.Td>
                  <Table.Td>{c.caller}</Table.Td>
                  <Table.Td>{c.status}</Table.Td>
                  <Table.Td>{ms(c.durationMs)}</Table.Td>
                  <Table.Td>{c.requestBytes}</Table.Td>
                  <Table.Td>{c.responseBytes}</Table.Td>
                  <Table.Td style={{ overflowWrap: 'anywhere' }}>
                    {c.runId ? <Anchor component={Link} size="xs" to={'/reviews/' + c.runId}>{c.runId}</Anchor> : '—'}
                  </Table.Td>
                  <Table.Td>{c.eventType ?? '—'}</Table.Td>
                  <Table.Td style={{ overflowWrap: 'anywhere' }}>{c.deliveryId ?? '—'}</Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      )}
    </Paper>
  )
}

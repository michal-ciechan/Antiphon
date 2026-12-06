import { Alert, Badge, Code, Group, Stack, Table, Text, TextInput, Tooltip } from '@mantine/core'
import { useQuery } from '@tanstack/react-query'
import { useState } from 'react'
import { getApiErrorMessage } from '../../../api/client'
import { reviewPolicyApi, type PolicyJson } from '../../../api/reviewPolicy'
import { currentReviewApiMode } from '../reviewApi'

const SOURCE_COLORS: Record<string, string> = {
  default: 'gray',
  instance: 'blue',
  org: 'grape',
  team: 'violet',
  graph: 'cyan',
  repo: 'teal',
  run: 'orange',
}

function show(value: PolicyJson | undefined) {
  return value === undefined || value === null ? 'unset' : typeof value === 'string' ? value : JSON.stringify(value)
}

/**
 * GitHub #160: the run's effective review policy (`GET /api/review-runs/{id}/policy`): every value with the layer it came
 * from (default, instance, org, team, graph, repo, run), the layers considered with their revisions, and any layer left out.
 */
export function PolicyTab({ runId }: { runId: string }) {
  const live = currentReviewApiMode() === 'http'
  const policy = useQuery({ queryKey: ['reviewRunPolicy', runId], queryFn: () => reviewPolicyApi.runPolicy(runId), enabled: live, retry: false })
  const [filter, setFilter] = useState('')

  if (!live) return <Text size="sm" c="dimmed">The effective policy is read from the live API.</Text>
  if (policy.error) return <Alert color="red" title="Could not load the run's policy">{getApiErrorMessage(policy.error, 'Could not load the policy.')}</Alert>
  if (!policy.data) return <Text size="sm" c="dimmed">Loading the policy…</Text>

  const data = policy.data
  const needle = filter.trim().toLowerCase()
  const values = data.values.filter((v) => !needle || v.path.toLowerCase().includes(needle) || v.source.includes(needle))
  return (
    <Stack gap="sm" data-testid="run-policy">
      <Group gap="xs" wrap="wrap">
        <Text size="sm">
          <strong>Policy</strong> {data.source}
        </Text>
        <Tooltip label={data.hash}>
          <Code>{data.hash.slice(0, 12)}</Code>
        </Tooltip>
        {!data.stamped && <Badge color="yellow" size="sm">Not stamped</Badge>}
      </Group>
      <Group gap={6} wrap="wrap">
        {data.layers.map((layer) => (
          <Badge
            key={`${layer.layer}:${layer.key}`}
            size="sm"
            variant={layer.applied ? 'light' : 'outline'}
            color={layer.applied ? SOURCE_COLORS[layer.layer] ?? 'gray' : 'red'}
          >
            {layer.detail ?? `${layer.layer} ${layer.key}`}
            {layer.applied ? '' : ' (left out)'}
          </Badge>
        ))}
      </Group>
      {data.warnings.map((warning) => (
        <Alert key={warning} color="yellow" p="xs">
          {warning}
        </Alert>
      ))}
      <TextInput size="xs" placeholder="Filter by path or layer" value={filter} onChange={(e) => setFilter(e.currentTarget.value)} />
      <Table striped withTableBorder fz="xs">
        <Table.Thead>
          <Table.Tr>
            <Table.Th>Setting</Table.Th>
            <Table.Th>Value</Table.Th>
            <Table.Th>Source</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {values.map((v) => (
            <Table.Tr key={v.path} data-testid={`policy-value-${v.path}`}>
              <Table.Td>
                <Code>{v.path}</Code>
              </Table.Td>
              <Table.Td style={{ wordBreak: 'break-word' }}>{show(v.value)}</Table.Td>
              <Table.Td>
                <Badge size="xs" variant="light" color={SOURCE_COLORS[v.source] ?? 'gray'}>
                  {v.source}
                </Badge>
                {v.detail && (
                  <Text span size="xs" c="dimmed" ml={4}>
                    {v.detail}
                  </Text>
                )}
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
    </Stack>
  )
}

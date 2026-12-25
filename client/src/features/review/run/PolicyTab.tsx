import { Alert, Badge, Code, Group, Stack, Text, TextInput, Tooltip } from '@mantine/core'
import { useQuery } from '@tanstack/react-query'
import { useState } from 'react'
import { getApiErrorMessage } from '../../../api/client'
import { reviewPolicyApi } from '../../../api/reviewPolicy'
import { currentReviewApiMode } from '../reviewApi'
import { LayerLabelText } from './LayerLabelText'
import { PolicyValuesTable } from './PolicyValuesTable'
import { RiskTierPanel } from './RiskTierPanel'
import { SOURCE_COLORS } from './policySource'

/**
 * GitHub #160: the run's effective review policy (`GET /api/review-runs/{id}/policy`): every value with the layer it came
 * from (default, instance, org, team, graph, repo, run), the layers considered with their revisions, and any layer left out.
 * GitHub #197: a named `policyPaths` entry shows its name, reason and ref on its layer and next to each value it set.
 * GitHub #196: the run's risk tier (its reason, the files that put the change in it, what its policy did) heads the tab.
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
  const values = data.values.filter(
    (v) => !needle || v.path.toLowerCase().includes(needle) || v.source.includes(needle) || (v.label?.name ?? '').toLowerCase().includes(needle),
  )
  // GitHub #196: the risk tier's own layer is shown by RiskTierPanel, with its files and effect.
  const labelled = data.layers.filter((l) => l.layer !== 'tier' && l.label && (l.label.name || l.label.reason || l.label.ref))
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
      <RiskTierPanel tier={data.riskTier} />
      <Group gap={6} wrap="wrap">
        {data.layers.map((layer) => (
          <Tooltip key={`${layer.layer}:${layer.key}`} label={layer.label?.reason ?? ''} disabled={!layer.label?.reason}>
            <Badge size="sm" variant={layer.applied ? 'light' : 'outline'} color={layer.applied ? SOURCE_COLORS[layer.layer] ?? 'gray' : 'red'}>
              {layer.detail ?? `${layer.layer} ${layer.key}`}
              {layer.applied ? '' : ' (left out)'}
            </Badge>
          </Tooltip>
        ))}
      </Group>
      {labelled.length > 0 && (
        <Stack gap={2} data-testid="policy-layer-labels">
          {labelled.map((layer) => (
            <Text key={`label:${layer.layer}:${layer.key}`} size="xs">
              <Badge size="xs" variant={layer.applied ? 'light' : 'outline'} color={layer.applied ? SOURCE_COLORS[layer.layer] ?? 'gray' : 'red'}>
                {layer.applied ? 'applied' : 'left out'}
              </Badge>
              <LayerLabelText label={layer.label} />
            </Text>
          ))}
        </Stack>
      )}
      {data.warnings.map((warning) => (
        <Alert key={warning} color="yellow" p="xs">
          {warning}
        </Alert>
      ))}
      <TextInput size="xs" placeholder="Filter by path or layer" value={filter} onChange={(e) => setFilter(e.currentTarget.value)} />
      <PolicyValuesTable values={values} />
    </Stack>
  )
}

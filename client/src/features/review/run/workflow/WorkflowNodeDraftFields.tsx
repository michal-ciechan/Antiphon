import { NativeSelect, NumberInput, Stack, Switch, TagsInput, Text, Textarea, TextInput } from '@mantine/core'
import { useId } from 'react'
import type { WorkflowGraphDto, WorkflowNodeDto, WorkflowNodePolicyDto } from '../../../../api/reviewEngine'

const PUBLISH_PRODUCERS = [
  { run: 'CollateFindings', kind: 'Join', label: 'Collate findings', required: true },
  { run: 'VerifyFindings', kind: 'Completion', label: 'Verify findings', required: true },
  { run: 'Categorise', kind: 'Decision', label: 'Categorise', required: false },
  { run: 'SelectChecks', kind: 'Decision', label: 'Select checks', required: false },
] as const

function stringValue(value: unknown): string {
  return typeof value === 'string' ? value : ''
}

function isTimeoutSeconds(value: unknown): value is number {
  return typeof value === 'number' && Number.isSafeInteger(value) && value > 0
}

export function WorkflowNodeDraftFields({ node, graph, policy, onChange }: {
  node: WorkflowNodeDto
  graph: WorkflowGraphDto
  policy?: WorkflowNodePolicyDto
  onChange: (node: WorkflowNodeDto) => void
}) {
  function setParameter(key: string, value: unknown) {
    const params = { ...node.params }
    if (value === undefined) delete params[key]
    else params[key] = value
    onChange({ ...node, params })
  }

  const failure = policy?.onFailure
  const timeout = node.params.timeout
  const fallback = stringValue(node.params.fallback)
  const routeLabels = graph.edges.filter((edge) => edge.from === node.id)
    .flatMap((edge) => edge.label?.split('|').map((label) => label.trim()).filter(Boolean) ?? [])
  const labels = [...new Set([
    ...routeLabels,
    ...(fallback ? [fallback] : []),
  ])]
  const outputs = Array.isArray(node.params.outputs)
    ? node.params.outputs.filter((output): output is string => typeof output === 'string')
    : typeof node.params.outputs === 'string' ? [node.params.outputs] : []

  return (
    <Stack gap="xs">
      <Textarea
        label="Description"
        value={node.description ?? ''}
        onChange={(event) => onChange({ ...node, description: event.currentTarget.value || null })}
        autosize
        maxRows={6}
      />
      {policy?.chain && (
        <TextInput
          label="Chain"
          description="Leave blank to use the step default."
          value={stringValue(node.params.chain)}
          onChange={(event) => setParameter('chain', event.currentTarget.value || undefined)}
        />
      )}
      {node.run && failure && (
        <>
          <NativeSelect
            label="On failure"
            description={failure.source === 'InstanceOverride' ? `Instance override: ${failure.value}` : undefined}
            value={stringValue(node.params.onFailure)}
            data={[
              { value: '', label: 'Step default' },
              { value: 'stop', label: 'Stop' },
              { value: 'continue', label: 'Continue' },
            ]}
            onChange={(event) => setParameter('onFailure', event.currentTarget.value || undefined)}
          />
          {labels.length > 0 && (
            <NativeSelect
              label="Fallback route"
              description="Used when the step fails and the run continues."
              value={fallback}
              data={[{ value: '', label: 'Unlabelled route' }, ...labels]}
              onChange={(event) => setParameter('fallback', event.currentTarget.value || undefined)}
            />
          )}
          <TagsInput
            label="Output declarations"
            description="Enter a label and press Enter to add it."
            value={outputs}
            onChange={(values) => setParameter('outputs', values.length ? values : undefined)}
          />
        </>
      )}
      {node.kind === 'Code' && node.run === 'Publish' && (
        <PublishInputs node={node} nodes={graph.nodes} onChange={(inputs) => setParameter('inputs', inputs)} />
      )}
      {node.kind === 'Completion' && node.run === 'VerifyFindings' && (
        <NumberInput
          label="Timeout (seconds)"
          description="Draft only. Runtime deadlines require server support."
          allowDecimal={false}
          allowNegative={false}
          allowLeadingZeros={false}
          clampBehavior="strict"
          min={1}
          max={Number.MAX_SAFE_INTEGER}
          value={isTimeoutSeconds(timeout) ? timeout : ''}
          onChange={(value) => {
            if (value === '') setParameter('timeout', undefined)
            else if (isTimeoutSeconds(value)) setParameter('timeout', value)
          }}
        />
      )}
      {node.kind === 'Wait' && typeof timeout === 'string' && (
        <Text size="xs" c="dimmed">Legacy wait timeout ({timeout}) is informational. This step waits for a configured event.</Text>
      )}
    </Stack>
  )
}

function PublishInputs({ node, nodes, onChange }: {
  node: WorkflowNodeDto
  nodes: WorkflowNodeDto[]
  onChange: (inputs: unknown[] | undefined) => void
}) {
  const declared = Object.hasOwn(node.params, 'inputs')
  const inputs: unknown[] = Array.isArray(node.params.inputs) ? node.params.inputs : []
  const children = new Set(nodes.filter((candidate) => candidate.kind === 'FanOut').map((candidate) => candidate.params.node))
  const labelId = useId()
  const descriptionId = useId()

  return (
    <>
      <Switch
        label={<span id={labelId}>Declare Publish inputs</span>}
        aria-labelledby={labelId}
        description={<span id={descriptionId}>Leave off to use the workflow's default input lookup.</span>}
        aria-describedby={descriptionId}
        checked={declared}
        onChange={(event) => onChange(event.currentTarget.checked ? [] : undefined)}
      />
      {declared && PUBLISH_PRODUCERS.map(({ run, kind, label, required }) => {
        const ids = nodes.filter((candidate) => candidate.run === run && candidate.kind === kind && !children.has(candidate.id))
          .map((candidate) => candidate.id)
        const selected = ids.find((id) => inputs.includes(id)) ?? ''
        return (
          <NativeSelect
            key={run}
            label={label}
            required={required}
            data={[{ value: '', label: required ? 'Select a producer' : 'None' }, ...ids]}
            value={selected}
            onChange={(event) => {
              const value = event.currentTarget.value
              const remaining = inputs.filter((id) => typeof id !== 'string' || !ids.includes(id))
              onChange(value ? [...remaining, value] : remaining)
            }}
          />
        )
      })}
    </>
  )
}

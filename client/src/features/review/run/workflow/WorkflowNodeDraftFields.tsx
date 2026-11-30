import { NativeSelect, Stack, TagsInput, Textarea, TextInput } from '@mantine/core'
import type { WorkflowEdgeDto, WorkflowNodeDto, WorkflowNodePolicyDto } from '../../../../api/reviewEngine'

function stringValue(value: unknown): string {
  return typeof value === 'string' ? value : ''
}

export function WorkflowNodeDraftFields({ node, edges, policy, onChange }: {
  node: WorkflowNodeDto
  edges: WorkflowEdgeDto[]
  policy?: WorkflowNodePolicyDto
  onChange: (node: WorkflowNodeDto) => void
}) {
  function setParameter(key: string, value: string | string[]) {
    const params = { ...node.params }
    if (value.length) params[key] = value
    else delete params[key]
    onChange({ ...node, params })
  }

  const failure = policy?.onFailure
  const fallback = stringValue(node.params.fallback)
  const routeLabels = edges.filter((edge) => edge.from === node.id)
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
          onChange={(event) => setParameter('chain', event.currentTarget.value)}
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
            onChange={(event) => setParameter('onFailure', event.currentTarget.value)}
          />
          {labels.length > 0 && (
            <NativeSelect
              label="Fallback route"
              description="Used when the step fails and the run continues."
              value={fallback}
              data={[{ value: '', label: 'Unlabelled route' }, ...labels]}
              onChange={(event) => setParameter('fallback', event.currentTarget.value)}
            />
          )}
          <TagsInput
            label="Output declarations"
            description="Enter a label and press Enter to add it."
            value={outputs}
            onChange={(values) => setParameter('outputs', values)}
          />
        </>
      )}
    </Stack>
  )
}

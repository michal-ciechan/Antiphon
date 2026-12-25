import { Button, Fieldset, Group, NativeSelect, Stack, Text, TextInput } from '@mantine/core'
import { useState } from 'react'
import type { WorkflowEdgeDto, WorkflowGraphDto, WorkflowNodeDto } from '../../../../api/reviewEngine'
import { useWorkflowSteps } from '../../useReview'
import { MAX_EDGES, addEdge, removeEdge, updateEdge, type DraftEdit } from './workflowDraft'

const UNLABELLED = { value: '', label: 'Unlabelled' }
const WHOLE_NUMBER = /^[1-9]\d*$/

const list = (value: unknown) => (Array.isArray(value) ? value : value === undefined ? [] : [value]).filter((item): item is string => typeof item === 'string')

/** The outcomes `node` routes on: its step's outputs and `outputs`, a gate's decisions (approve when optional), a wait's events. */
function outcomesOf(node: WorkflowNodeDto, stepOutputs: readonly string[]): string[] {
  if (node.kind === 'Gate') return [...new Set([...list(node.params.decisions), ...(String(node.params.optional) === 'true' ? ['approve'] : [])])]
  if (node.kind === 'Wait') return [...new Set(list(node.params.on))]
  return [...new Set([...stepOutputs, ...list(node.params.outputs)])]
}

/** Unlabelled, the source's outcomes, and a label it already has that is not one of them (such as `moved | behind`). */
const labelOptions = (outcomes: string[], current: string | null) =>
  [UNLABELLED, ...outcomes, ...(current && !outcomes.includes(current) ? [current] : [])]

/**
 * GH-62 S3 D-10: the selected draft step's outgoing routes, each with its target, label, iteration
 * limit and the overflow gate that opens over the limit, plus Add route. Edge order is not editable;
 * a new route is appended. The server validator still judges the result (D-2).
 */
export function WorkflowRouteFields({ graph, nodeId, onChange }: {
  graph: WorkflowGraphDto
  nodeId: string
  onChange: (graph: WorkflowGraphDto) => void
}) {
  const catalogue = useWorkflowSteps()
  const [error, setError] = useState<string | null>(null)
  const node = graph.nodes.find((candidate) => candidate.id === nodeId)
  if (!node) return null
  const outcomes = outcomesOf(node, catalogue.data?.steps.find((step) => step.run === node.run)?.outputs ?? [])
  const children = new Set(graph.nodes.flatMap((candidate) => (candidate.kind === 'FanOut' ? list(candidate.params.node) : [])))
  const targets = graph.nodes.filter((candidate) => !children.has(candidate.id)).map((candidate) => candidate.id)
  const gates = graph.nodes.filter((candidate) => candidate.kind === 'Gate').map((candidate) => candidate.id)
  const routes = graph.edges.flatMap((edge, index) => (edge.from === nodeId ? [{ edge, index }] : []))

  function apply(edit: DraftEdit) {
    if (!edit.ok) return setError(edit.error)
    setError(null)
    onChange(edit.graph)
  }

  return (
    <Stack gap="xs">
      <Fieldset legend="Routes" variant="unstyled">
        <Stack gap={6}>
          {routes.length === 0 && <Text size="xs" c="dimmed">No route leaves this step.</Text>}
          {routes.map(({ edge, index }, at) => (
            <RouteRow
              key={index}
              n={at + 1}
              edge={edge}
              targets={targets}
              labels={labelOptions(outcomes, edge.label)}
              gates={gates}
              onPatch={(patch) => apply(updateEdge(graph, index, patch))}
              onRemove={() => apply(removeEdge(graph, index))}
            />
          ))}
        </Stack>
      </Fieldset>
      {error && <Text size="xs" c="danger.4" role="alert">{error}</Text>}
      <AddRouteForm
        targets={targets}
        labels={labelOptions(outcomes, null)}
        full={graph.edges.length >= MAX_EDGES}
        onAdd={(to, label) => apply(addEdge(graph, { from: nodeId, to, label, maxIterations: null, overflow: null }))}
      />
    </Stack>
  )
}

function RouteRow({ n, edge, targets, labels, gates, onPatch, onRemove }: {
  n: number
  edge: WorkflowEdgeDto
  targets: string[]
  labels: (string | { value: string; label: string })[]
  gates: string[]
  onPatch: (patch: Partial<Pick<WorkflowEdgeDto, 'to' | 'label' | 'maxIterations' | 'overflow'>>) => void
  onRemove: () => void
}) {
  /** the typed limit while it is not a whole number of at least 1 */
  const [typed, setTyped] = useState<string | null>(null)

  function changeLimit(text: string) {
    if (text !== '' && !WHOLE_NUMBER.test(text)) return setTyped(text)
    setTyped(null)
    // no limit, no overflow gate: the validator refuses a gate without a limit
    onPatch(text === '' ? { maxIterations: null, overflow: null } : { maxIterations: Number(text) })
  }

  return (
    <Fieldset legend={`Route ${n}`} p={6}>
      <Stack gap={4}>
        <Group gap={6} grow>
          <NativeSelect size="xs" label="Target" value={edge.to} data={[...new Set([...targets, edge.to])]} onChange={(event) => onPatch({ to: event.currentTarget.value })} />
          <NativeSelect size="xs" label="Label" value={edge.label ?? ''} data={labels} onChange={(event) => onPatch({ label: event.currentTarget.value || null })} />
        </Group>
        <Group gap={6} grow align="flex-start">
          <TextInput
            size="xs"
            label="Iteration limit"
            inputMode="numeric"
            placeholder="None"
            value={typed ?? edge.maxIterations?.toString() ?? ''}
            error={typed !== null && 'A whole number of at least 1, or blank.'}
            onChange={(event) => changeLimit(event.currentTarget.value.trim())}
          />
          {edge.maxIterations != null && (
            <NativeSelect
              size="xs"
              label="Overflow gate"
              value={edge.overflow ?? ''}
              data={[{ value: '', label: 'No gate' }, ...new Set([...gates, ...(edge.overflow ? [edge.overflow] : [])])]}
              onChange={(event) => onPatch({ overflow: event.currentTarget.value || null })}
            />
          )}
        </Group>
        <Group justify="flex-end">
          <Button size="compact-xs" variant="subtle" color="danger" onClick={onRemove}>Remove route</Button>
        </Group>
      </Stack>
    </Fieldset>
  )
}

function AddRouteForm({ targets, labels, full, onAdd }: {
  targets: string[]
  labels: (string | { value: string; label: string })[]
  full: boolean
  onAdd: (to: string, label: string | null) => void
}) {
  const [to, setTo] = useState('')
  const [label, setLabel] = useState('')
  return (
    <Fieldset legend="Add route" variant="unstyled">
      <Stack gap={6}>
        {full && <Text size="xs" c="warning.4">A workflow has at most {MAX_EDGES} routes.</Text>}
        <Group gap={6} grow>
          <NativeSelect size="xs" label="Target" value={to} data={[{ value: '', label: 'Choose a step' }, ...targets]} onChange={(event) => setTo(event.currentTarget.value)} />
          <NativeSelect size="xs" label="Label" value={label} data={labels} onChange={(event) => setLabel(event.currentTarget.value)} />
        </Group>
        <Group justify="flex-end">
          <Button size="compact-xs" disabled={!to || full} onClick={() => {
            onAdd(to, label || null)
            setTo('')
            setLabel('')
          }}>Add route</Button>
        </Group>
      </Stack>
    </Fieldset>
  )
}

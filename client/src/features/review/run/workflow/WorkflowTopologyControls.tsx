import { Button, Checkbox, Fieldset, Group, NativeSelect, Stack, Text, TextInput } from '@mantine/core'
import { useState } from 'react'
import type { WorkflowGraphDto, WorkflowNodeDto } from '../../../../api/reviewEngine'
import { useWorkflowSteps } from '../../useReview'
import { MAX_NODES, addNode, entryNodeId, moveNode, newNodeId, nodeIdError, removeNode, type DraftEdit } from './workflowDraft'

/**
 * GH-62 S3 D-8: a draft may add any registered Code, Decision or Completion step except the entry
 * (`Intake`) and the join (`CollateFindings`, which needs a fan-out), plus a Gate or a Wait.
 */
const CREATABLE_KINDS = new Set<string>(['Code', 'Decision', 'Completion'])
const NOT_CREATABLE = new Set(['Intake', 'CollateFindings'])
const NO_SECTION = ''

const sectionOf = (graph: WorkflowGraphDto, id: string) => graph.sections.find((section) => section.nodeIds.includes(id))?.id ?? null
const sectionOptions = (graph: WorkflowGraphDto) => [
  ...graph.sections.map((section) => ({ value: section.id, label: section.title })),
  { value: NO_SECTION, label: 'No section' },
]

/**
 * The selected draft step's topology edits (D-9, D-11): delete it after a confirm naming the routes
 * that go with it, move it up or down within its section or into another, and add a step beside it.
 * `onChange` receives the edited graph and the step to select afterwards.
 */
export function WorkflowTopologyControls({ graph, nodeId, onChange }: {
  graph: WorkflowGraphDto
  nodeId: string
  onChange: (graph: WorkflowGraphDto, select: string | null) => void
}) {
  const [error, setError] = useState<string | null>(null)
  const home = sectionOf(graph, nodeId)
  const entry = nodeId === entryNodeId(graph)

  function apply(edit: DraftEdit, select: string | null) {
    if (!edit.ok) return setError(edit.error)
    setError(null)
    onChange(edit.graph, select)
  }

  function remove() {
    const routes = graph.edges
      .filter((edge) => edge.from === nodeId || edge.to === nodeId)
      .map((edge) => `${edge.from} → ${edge.to}${edge.label ? ` (${edge.label})` : ''}`)
    const removes = routes.length === 0 ? 'It has no routes.' : `Its ${routes.length === 1 ? 'route goes' : `${routes.length} routes go`} too: ${routes.join(', ')}.`
    if (window.confirm(`Delete step ${nodeId}? ${removes}`)) apply(removeNode(graph, nodeId), null)
  }

  return (
    <Stack gap="xs">
      <Group gap={6} wrap="wrap">
        <Button size="compact-xs" variant="default" onClick={() => apply(moveNode(graph, nodeId, 'up'), nodeId)}>Move up</Button>
        <Button size="compact-xs" variant="default" onClick={() => apply(moveNode(graph, nodeId, 'down'), nodeId)}>Move down</Button>
        <Button size="compact-xs" variant="light" color="danger" disabled={entry} onClick={remove}>Delete step</Button>
      </Group>
      {entry && <Text size="xs" c="dimmed">The entry step cannot be deleted.</Text>}
      <NativeSelect
        size="xs"
        label="Move to section"
        value={home ?? NO_SECTION}
        data={sectionOptions(graph)}
        onChange={(event) => apply(moveNode(graph, nodeId, { section: event.currentTarget.value || null }), nodeId)}
      />
      {error && <Text size="xs" c="danger.4" role="alert">{error}</Text>}
      <AddStepForm graph={graph} section={home} onAdd={(node, section) => apply(addNode(graph, node, section), node.id)} />
    </Stack>
  )
}

function AddStepForm({ graph, section, onAdd }: {
  graph: WorkflowGraphDto
  section: string | null
  onAdd: (node: WorkflowNodeDto, section: string | null) => void
}) {
  const catalogue = useWorkflowSteps()
  const [choice, setChoice] = useState('')
  /** null while the suggested id is in use */
  const [typedId, setTypedId] = useState<string | null>(null)
  const [target, setTarget] = useState(section ?? NO_SECTION)
  const [decisions, setDecisions] = useState<string[] | null>(null)
  const [events, setEvents] = useState<string[]>([])

  const data = catalogue.data
  const steps = (data?.steps ?? []).filter((step) => CREATABLE_KINDS.has(step.kind) && !NOT_CREATABLE.has(step.run))
  const step = steps.find((candidate) => candidate.run === choice)
  const id = typedId ?? (choice ? newNodeId(graph, choice) : '')
  const gateDecisions = decisions ?? data?.gateDecisions ?? []
  const idError = choice ? nodeIdError(graph, id) : null
  const full = graph.nodes.length >= MAX_NODES
  const ready = !!data && !full && !idError && (choice === 'Gate' ? gateDecisions.length > 0 : choice === 'Wait' ? events.length > 0 : choice === 'Prompt' || !!step)

  function add() {
    const base = { id, description: null }
    const node: WorkflowNodeDto = choice === 'Gate'
      ? { ...base, kind: 'Gate', run: null, params: { queue: 'owning-team', decisions: gateDecisions } }
      : choice === 'Wait'
        ? { ...base, kind: 'Wait', run: null, params: { on: events } }
        : choice === 'Prompt'
          // GH-63: a Prompt starts with the one summary field Publish reads; its text is written in the inspector.
          ? { ...base, kind: 'Prompt', run: null, params: { onFailure: 'continue', outputSchema: { summary: 'string' }, prompt: '' } }
          : { ...base, kind: step!.kind, run: step!.run, params: {} }
    onAdd(node, target || null)
    setChoice('')
    setTypedId(null)
  }

  return (
    <Fieldset legend="Add step" variant="unstyled">
      <Stack gap={6}>
        {catalogue.isError && (
          <Group gap={6}>
            <Text size="xs" c="warning.4">Step catalogue unavailable; steps cannot be added.</Text>
            <Button size="compact-xs" variant="subtle" onClick={() => void catalogue.refetch()}>Retry</Button>
          </Group>
        )}
        {full && <Text size="xs" c="warning.4">A workflow has at most {MAX_NODES} steps.</Text>}
        <NativeSelect
          size="xs"
          label="Step"
          value={choice}
          disabled={!data}
          onChange={(event) => {
            setChoice(event.currentTarget.value)
            setTypedId(null)
          }}
          data={[
            { value: '', label: data ? 'Choose a step' : 'Loading steps…' },
            ...steps.map((candidate) => ({ value: candidate.run, label: `${candidate.run} (${candidate.kind})` })),
            { value: 'Gate', label: 'Gate (a human decides)' },
            { value: 'Wait', label: 'Wait (for code-host events)' },
            { value: 'Prompt', label: 'Prompt (a model writes text)' },
          ]}
        />
        {choice === 'Gate' && (
          <Checkbox.Group label="Gate decisions" value={gateDecisions} onChange={setDecisions}>
            <Group gap="xs" mt={4}>{data?.gateDecisions.map((value) => <Checkbox key={value} size="xs" value={value} label={value} />)}</Group>
          </Checkbox.Group>
        )}
        {choice === 'Wait' && (
          <Checkbox.Group label="Wait events" value={events} onChange={setEvents}>
            <Group gap="xs" mt={4}>{data?.waitEvents.map((value) => <Checkbox key={value} size="xs" value={value} label={value} />)}</Group>
          </Checkbox.Group>
        )}
        <TextInput
          size="xs"
          label="Step id"
          description="Fixed once added; to rename, add a new step and delete this one."
          value={id}
          disabled={!choice}
          error={idError}
          onChange={(event) => setTypedId(event.currentTarget.value)}
        />
        <NativeSelect size="xs" label="Section" value={target} data={sectionOptions(graph)} onChange={(event) => setTarget(event.currentTarget.value)} />
        <Group justify="flex-end">
          <Button size="compact-xs" disabled={!ready} onClick={add}>Add step</Button>
        </Group>
      </Stack>
    </Fieldset>
  )
}

import { Alert, Button, Group, Modal, NativeSelect, Stack, TagsInput, Text, Textarea, TextInput } from '@mantine/core'
import { useEffect, useRef, useState } from 'react'
import { getApiErrorMessage } from '../../../../api/client'
import type { WorkflowGraphDto, WorkflowNodeDto, WorkflowNodePolicyDto } from '../../../../api/reviewEngine'
import { useValidateWorkflow } from '../../useReview'
import { ValidationPanel } from './NodeSidePanel'

const VALIDATION_DELAY_MS = 350

function stringParam(value: unknown): string {
  return typeof value === 'string' ? value : ''
}

function outputLabels(value: unknown): string[] {
  if (Array.isArray(value)) return value.filter((item): item is string => typeof item === 'string')
  return typeof value === 'string' ? [value] : []
}

function DraftNodeFields({ node, policy, onChange }: {
  node: WorkflowNodeDto
  policy?: WorkflowNodePolicyDto
  onChange: (node: WorkflowNodeDto) => void
}) {
  const setParam = (name: string, value: string | string[]) => {
    const params = { ...node.params }
    if (value.length === 0) delete params[name]
    else params[name] = value
    onChange({ ...node, params })
  }

  return (
    <>
      <Textarea
        label="Description"
        value={node.description ?? ''}
        onChange={(event) => onChange({ ...node, description: event.currentTarget.value || null })}
        autosize
        minRows={2}
      />
      {policy?.chain && (
        <TextInput
          label="Model chain"
          placeholder={policy.chain.source === 'StepDefault' ? policy.chain.value : undefined}
          value={stringParam(node.params.chain)}
          onChange={(event) => setParam('chain', event.currentTarget.value)}
        />
      )}
      {node.run && (
        <>
          <NativeSelect
            label="On failure"
            description={policy?.onFailure?.source === 'InstanceOverride' ? `Instance override · ${policy.onFailure.value}` : undefined}
            value={stringParam(node.params.onFailure)}
            data={[
              { value: '', label: 'Use default' },
              { value: 'stop', label: 'Stop' },
              { value: 'continue', label: 'Continue' },
            ]}
            onChange={(event) => setParam('onFailure', event.currentTarget.value)}
          />
          <TextInput
            label="Fallback output"
            value={stringParam(node.params.fallback)}
            onChange={(event) => setParam('fallback', event.currentTarget.value)}
          />
          <TagsInput
            label="Output labels"
            description="Press Enter to add a label."
            value={outputLabels(node.params.outputs)}
            onChange={(labels) => setParam('outputs', labels)}
          />
        </>
      )}
    </>
  )
}

export function WorkflowDraftEditor({ graph, initialNodeId, policy, onClose }: {
  graph: WorkflowGraphDto
  initialNodeId: string
  policy?: readonly WorkflowNodePolicyDto[]
  onClose: () => void
}) {
  const [draft, setDraft] = useState(graph)
  const [originalNodes] = useState(() => JSON.stringify(graph.nodes))
  const [nodeId, setNodeId] = useState(initialNodeId)
  const [confirmDiscard, setConfirmDiscard] = useState(false)
  const nodePicker = useRef<HTMLSelectElement>(null)
  const { mutate, variables, data, error, isPending } = useValidateWorkflow()
  const currentValidation = variables === draft
  const dirty = JSON.stringify(draft.nodes) !== originalNodes
  const node = draft.nodes.find((item) => item.id === nodeId)
  const nodeIds = new Set(draft.nodes.map((item) => item.id))

  useEffect(() => {
    if (!dirty || currentValidation) return
    const timer = window.setTimeout(() => mutate(draft), VALIDATION_DELAY_MS)
    return () => window.clearTimeout(timer)
  }, [currentValidation, dirty, draft, mutate])

  useEffect(() => {
    if (!dirty) return
    const warnOnUnload = (event: BeforeUnloadEvent) => event.preventDefault()
    window.addEventListener('beforeunload', warnOnUnload)
    return () => window.removeEventListener('beforeunload', warnOnUnload)
  }, [dirty])

  const requestClose = () => {
    if (dirty) setConfirmDiscard(true)
    else onClose()
  }

  return (
    <Modal opened title="Edit workflow" onClose={requestClose} closeOnClickOutside={false} withCloseButton={false}>
      <Stack gap="sm">
        <Text size="sm" c="dimmed">Local draft of {draft.name}. Closing the editor discards the draft.</Text>
        <NativeSelect
          ref={nodePicker}
          label="Step"
          value={nodeId}
          data={[...nodeIds]}
          onChange={(event) => setNodeId(event.currentTarget.value)}
        />
        {node && (
          <DraftNodeFields
            key={node.id}
            node={node}
            policy={policy?.find((item) => item.nodeId === node.id)}
            onChange={(updated) => setDraft((previous) => ({
              ...previous,
              nodes: previous.nodes.map((item) => item.id === updated.id ? updated : item),
            }))}
          />
        )}
        {currentValidation && data && (
          <ValidationPanel result={data} nodeIds={nodeIds} onFocus={(_, id) => {
            setNodeId(id)
            nodePicker.current?.focus()
          }} />
        )}
        {currentValidation && error && (
          <Alert color="danger">{getApiErrorMessage(error, 'Draft validation failed.')}</Alert>
        )}
        <Group justify="end">
          <Button variant="default" onClick={requestClose}>Close draft</Button>
          <Button variant="light" loading={currentValidation && isPending} onClick={() => mutate(draft)}>Validate draft</Button>
        </Group>
        {confirmDiscard && (
          <Alert color="warning" title="Discard your changes?">
            <Group justify="end">
              <Button size="xs" variant="default" onClick={() => setConfirmDiscard(false)}>Keep editing</Button>
              <Button size="xs" color="danger" onClick={onClose}>Discard draft</Button>
            </Group>
          </Alert>
        )}
      </Stack>
    </Modal>
  )
}

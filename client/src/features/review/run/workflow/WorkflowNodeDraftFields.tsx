import { Checkbox, Group, NativeSelect, NumberInput, Stack, Switch, TagsInput, Text, Textarea, TextInput } from '@mantine/core'
import { useId } from 'react'
import type { WorkflowDiagnosticDto, WorkflowGraphDto, WorkflowNodeDto, WorkflowNodePolicyDto } from '../../../../api/reviewEngine'

const PUBLISH_PRODUCERS = [
  { run: 'CollateFindings', kind: 'Join', label: 'Collate findings', required: true },
  { run: 'VerifyFindings', kind: 'Completion', label: 'Verify findings', required: true },
  { run: 'Categorise', kind: 'Decision', label: 'Categorise', required: false },
  { run: 'SelectChecks', kind: 'Decision', label: 'Select checks', required: false },
] as const

/** GH-63 Prompt limits, as the server's `ReviewPromptSteps` and `ReviewPromptContext` enforce them. */
export const PROMPT_TIMEOUT_MAX_SECONDS = 600
const PROMPT_CONTEXT = [
  { value: 'diff', label: 'Diff (base to head)' },
  { value: 'findings', label: 'Findings above the bar' },
] as const
const SUMMARY_SLOTS = '{{defaultBody}}, {{findings}}, {{verification}}, {{belowBar}}, {{blastRadius}}, {{categories}}, {{categorisation}}, {{selectedChecks}}, {{composedText}}, {{cost.byStage}}, {{cost.byModel}}, {{decisions.escalations}}, {{reviewers.callouts}}; inline: {{run.title}}, {{round}}, {{cost.total}}, {{cost.actual}}, {{cost.estimated}}, {{tokens.input}}, {{calls}}, {{models}}, {{duration.work}}, {{duration.waited}}, {{duration.sinceStart}}, {{reviewers.activity}}, {{reviewers.turns}}, {{runLink}} and more'

function stringList(value: unknown): string[] {
  return Array.isArray(value) ? value.filter((item): item is string => typeof item === 'string') : []
}

function stringValue(value: unknown): string {
  return typeof value === 'string' ? value : ''
}

function isTimeoutSeconds(value: unknown): value is number {
  return typeof value === 'number' && Number.isSafeInteger(value) && value > 0
}

export function WorkflowNodeDraftFields({ node, graph, policy, diagnostics, onChange }: {
  node: WorkflowNodeDto
  graph: WorkflowGraphDto
  policy?: WorkflowNodePolicyDto
  /** The draft's latest validation; an error that names one of this step's fields shows on that control. */
  diagnostics?: readonly WorkflowDiagnosticDto[]
  onChange: (node: WorkflowNodeDto) => void
}) {
  const fieldError = (field: string) => diagnostics
    ?.filter((diagnostic) => diagnostic.severity === 'Error' && diagnostic.field === field && diagnostic.nodeIds.includes(node.id))
    .map((diagnostic) => diagnostic.message).join(' ') || undefined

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
      {(node.run || node.kind === 'Prompt') && failure && (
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
          {node.run && (
            <TagsInput
              label="Output declarations"
              description="Enter a label and press Enter to add it."
              value={outputs}
              onChange={(values) => setParameter('outputs', values.length ? values : undefined)}
            />
          )}
        </>
      )}
      {node.kind === 'Prompt' && <PromptFields node={node} graph={graph} fieldError={fieldError} setParameter={setParameter} />}
      {node.kind === 'Code' && node.run === 'Publish' && (
        <>
          <PublishInputs node={node} nodes={graph.nodes} onChange={(inputs) => setParameter('inputs', inputs)} />
          <Textarea
            label="Summary template"
            description={`Leave blank to post the default body. Slots: ${SUMMARY_SLOTS}.`}
            value={stringValue(node.params.summaryTemplate)}
            onChange={(event) => setParameter('summaryTemplate', event.currentTarget.value || undefined)}
            error={fieldError('summaryTemplate')}
            autosize
            minRows={3}
            maxRows={12}
          />
        </>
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

/** GH-63 S3: a Prompt step's inputs, context, timeout, output fields and prompt text. */
function PromptFields({ node, graph, fieldError, setParameter }: {
  node: WorkflowNodeDto
  graph: WorkflowGraphDto
  fieldError: (field: string) => string | undefined
  setParameter: (key: string, value: unknown) => void
}) {
  const schema = node.params.outputSchema
  const types: Record<string, unknown> = schema && typeof schema === 'object' && !Array.isArray(schema) ? schema as Record<string, unknown> : {}
  const timeout = node.params.timeout
  return (
    <>
      <TagsInput
        label="Prompt inputs"
        description="Earlier steps whose output the prompt reads, in order (at most 8)."
        data={graph.nodes.filter((candidate) => candidate.id !== node.id).map((candidate) => candidate.id)}
        value={stringList(node.params.inputs)}
        onChange={(values) => setParameter('inputs', values.length ? values : undefined)}
        error={fieldError('inputs')}
      />
      <Checkbox.Group
        label="Prompt context"
        value={stringList(node.params.context)}
        onChange={(values) => setParameter('context', values.length ? PROMPT_CONTEXT.map((key) => key.value).filter((key) => values.includes(key)) : undefined)}
        error={fieldError('context')}
      >
        <Group gap="xs" mt={4}>{PROMPT_CONTEXT.map((key) => <Checkbox key={key.value} size="xs" value={key.value} label={key.label} />)}</Group>
      </Checkbox.Group>
      <NumberInput
        label="Timeout (seconds)"
        description={`1 to ${PROMPT_TIMEOUT_MAX_SECONDS}; blank uses 120.`}
        allowDecimal={false}
        allowNegative={false}
        allowLeadingZeros={false}
        clampBehavior="strict"
        min={1}
        max={PROMPT_TIMEOUT_MAX_SECONDS}
        value={isTimeoutSeconds(timeout) ? timeout : ''}
        onChange={(value) => {
          if (value === '') setParameter('timeout', undefined)
          else if (isTimeoutSeconds(value)) setParameter('timeout', value)
        }}
        error={fieldError('timeout')}
      />
      <TagsInput
        label="Output fields"
        description="Each is a string the model must return; Publish reads summary."
        value={Object.keys(types)}
        onChange={(values) => setParameter('outputSchema', values.length
          ? Object.fromEntries(values.map((field) => [field, types[field] ?? 'string']))
          : undefined)}
        error={fieldError('outputSchema')}
      />
      <Textarea
        label="Prompt"
        description="Refer to evidence as {{input.<step id>}}, {{context.diff}} or {{context.findings}}."
        value={stringValue(node.params.prompt)}
        onChange={(event) => setParameter('prompt', event.currentTarget.value)}
        error={fieldError('prompt')}
        autosize
        minRows={4}
        maxRows={14}
      />
    </>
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
  const prompts = nodes.filter((candidate) => candidate.kind === 'Prompt').map((candidate) => candidate.id)
  const isPrompt = (input: unknown) => typeof input === 'string' && prompts.some((id) => input === id || input.startsWith(id + '.'))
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
      {declared && prompts.length > 0 && (
        <NativeSelect
          label="Model-written overview"
          description="A Prompt step whose summary field is posted, labelled as model-written."
          data={[{ value: '', label: 'None' }, ...prompts]}
          value={prompts.find((id) => inputs.includes(id)) ?? ''}
          onChange={(event) => {
            const value = event.currentTarget.value
            const remaining = inputs.filter((input) => !isPrompt(input))
            onChange(value ? [...remaining, value] : remaining)
          }}
        />
      )}
    </>
  )
}

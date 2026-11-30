import type { DiagnosticSeverity, NodeKind, WorkflowDiagnosticDto, WorkflowGraphDto, WorkflowNodeDto, WorkflowNodePolicyDto, WorkflowStepCatalogueDto, WorkflowValidationDto } from '../../../api/reviewEngine'

const STEPS: Record<string, NodeKind> = {
  Intake: 'Code', Delta: 'Code', SimpleChange: 'Code', Categorise: 'Decision', SelectChecks: 'Decision', GroupChecks: 'Code',
  BuildPacks: 'Code', CollateFindings: 'Join', VerifyFindings: 'Completion', Publish: 'Code', RouteAfterRound: 'Code',
  NeedsHumanApproval: 'Code', BotApprove: 'Code', RecordBaseDrift: 'Code', CheckBaseMoved: 'Code',
  BaseDriftCheck: 'Decision', UpdateBranch: 'Code', Merge: 'Code',
}
const STEP_OUTPUTS: Readonly<Record<string, readonly string[]>> = {
  Delta: ['incremental', 'full'],
  SimpleChange: ['simple', 'normal'],
  Categorise: ['feature', 'bugfix', 'refactor', 'test', 'docs', 'infra', 'dependency'],
  RouteAfterRound: ['bot-round-limit', 'findings', 'clean'],
  NeedsHumanApproval: ['yes', 'no'],
  CheckBaseMoved: ['unchanged', 'moved', 'behind'],
  BaseDriftCheck: ['affected', 'unaffected'],
  UpdateBranch: ['approved', 'open'],
}
const DECISION_STEPS = new Set(['Delta', 'Categorise', 'SelectChecks', 'BaseDriftCheck'])
const REQUIRED_STEPS: Readonly<Record<string, readonly string[]>> = {
  GroupChecks: ['SelectChecks'], BuildPacks: ['GroupChecks'], VerifyFindings: ['CollateFindings'], Publish: ['CollateFindings'],
}

/** The fake `GET /api/review-workflows/steps`, from the mirror's registry (GH-62 S3 D-6). */
export const FAKE_STEP_CATALOGUE: WorkflowStepCatalogueDto = {
  steps: Object.entries(STEPS).map(([run, kind]) => ({
    run,
    kind,
    outputs: [...(STEP_OUTPUTS[run] ?? [])],
    chain: run === 'VerifyFindings' ? { family: 'Completion', default: 'completions-cheap' }
      : DECISION_STEPS.has(run) ? { family: 'Decision', default: 'decisions-default' } : null,
    acceptsInputs: run === 'Publish',
    requiredSteps: [...(REQUIRED_STEPS[run] ?? [])],
  })),
  gateDecisions: ['approve', 'another-round', 'close'],
  waitEvents: ['push', 'merge', 'close', 'base-moved', 'recheck', 'update-requested'],
}
const CONTROL_KINDS = new Set<NodeKind>(['Gate', 'Wait', 'FanOut'])
const KINDS = new Set<NodeKind>([...Object.values(STEPS), ...CONTROL_KINDS, 'Agent', 'Prompt'])
const NODE_ID = /^[A-Za-z][A-Za-z0-9_-]*$/
/** Publish may name one field of a Prompt's output as `<prompt id>.<field>` (GH-63). */
const PUBLISH_INPUT = /^[A-Za-z][A-Za-z0-9_-]*(\.[A-Za-z][A-Za-z0-9_-]*)?$/
/** GH-63: `ReviewWorkflowValidator.ValidatePromptNode` and the limits it reads. */
const PROMPT_FIELDS = new Set(['inputs', 'chain', 'onFailure', 'fallback', 'outputSchema', 'prompt', 'context', 'timeout'])
const PROMPT_CONTEXT = ['diff', 'findings']
const PROMPT_MAX_CHARS = 8 * 1024
const PROMPT_MAX_INPUTS = 8
const PROMPT_MAX_TIMEOUT = 600
const SCHEMA_FIELD = /^[A-Za-z][A-Za-z0-9_-]{0,63}$/
/** `ReviewWorkflowRouting.TerminalStatus`: these outcomes end the run and need no route. */
const TERMINAL_OUTCOMES = new Set(['merge', 'close'])

const listParam = (value: unknown) => (Array.isArray(value) ? value : value === undefined || value === null ? [] : [value])
  .filter((item): item is string => typeof item === 'string')
/** `ReviewDecideSteps.GateOutcomes`: the decisions, plus approve for an optional or merge gate. */
const gateOutcomes = (node: WorkflowNodeDto) => [...listParam(node.params.decisions),
  ...(String(node.params.optional).toLowerCase() === 'true' || String(node.params.gateKind).toLowerCase() === 'mergegate' ? ['approve'] : [])]
const edgeLabels = (label: string | null) => label?.split('|').map((part) => part.trim()).filter(Boolean) ?? []

/** The outcomes `node` must route (`ReviewStepContract.Outcomes`); null is the unlabelled outcome. */
function requiredOutcomes(node: WorkflowNodeDto): (string | null)[] {
  if (node.kind === 'Gate') return gateOutcomes(node).filter((outcome) => outcome === 'approve')
  if (node.kind === 'Wait') return listParam(node.params.on)
  if (node.kind === 'FanOut' || node.kind === 'Prompt') return [null]
  if (!node.run || !Object.hasOwn(STEPS, node.run) || STEPS[node.run] !== node.kind) return []
  return STEP_OUTPUTS[node.run]?.length ? [...STEP_OUTPUTS[node.run]] : [null]
}

export function fakeWorkflowNodePolicy(node: WorkflowNodeDto): WorkflowNodePolicyDto {
  const step = node.kind === 'Prompt' ? 'Prompt' : node.run && STEPS[node.run] === node.kind ? node.run : null
  const chainDefault = step === 'VerifyFindings' || step === 'Prompt' ? 'completions-cheap' : step && DECISION_STEPS.has(step) ? 'decisions-default' : null
  const authored = typeof node.params.chain === 'string' ? node.params.chain : null
  const chain = authored === '' && (step === 'Categorise' || step === 'SelectChecks') ? null : authored
  return {
    nodeId: node.id,
    onFailure: step ? {
      value: node.params.onFailure === 'continue' ? 'continue' : 'stop',
      source: typeof node.params.onFailure === 'string' ? 'WorkflowRevision' : 'StepDefault',
    } : null,
    gatesOff: node.kind === 'Gate' ? { value: false, source: 'StepDefault' } : null,
    chain: chainDefault ? { value: chain ?? chainDefault, source: chain === null ? 'StepDefault' : 'WorkflowRevision' } : null,
  }
}

/**
 * The fake's POST /api/review-workflows/validate. It applies the design's cycle rule (§3.2): every
 * cycle must contain a Gate or Wait node, or be closed by an edge with `maxIterations`. A missing
 * description or an empty section is a warning. Instance-specific execution policy comes from the HTTP API.
 * The topology rules (GH-62 S3 T4) use the server validator's codes; required step order, input
 * availability and failure routes stay server-only (D-2).
 */
export function validateWorkflowGraph(graph: WorkflowGraphDto): WorkflowValidationDto {
  const diagnostics: WorkflowDiagnosticDto[] = []
  const add = (severity: DiagnosticSeverity, code: string, message: string, nodeIds: string[], edge: WorkflowDiagnosticDto['edge'] = null, field?: string) =>
    diagnostics.push({ severity, code, message, nodeIds, edge, ...(field ? { field } : {}) })
  const ids = new Set<string>()
  const children = new Set(graph.nodes.flatMap((node) =>
    node.kind === 'FanOut' && typeof node.params.node === 'string' ? [node.params.node] : [],
  ))
  const entry = graph.nodes.find((n) => n.run === 'Intake') ?? graph.nodes[0]
  if (!entry || children.has(entry.id)) add('Error', 'missing-entry', 'A workflow needs an entry node that can run on its own.', [])
  for (const n of graph.nodes) {
    if (!NODE_ID.test(n.id)) add('Error', 'invalid-node-id', 'Use a letter followed by letters, digits, dashes or underscores for a node ID.', [n.id])
    if (ids.has(n.id)) add('Error', 'duplicate-node', `Node "${n.id}" is defined twice.`, [n.id])
    ids.add(n.id)
    if (!KINDS.has(n.kind)) add('Error', 'invalid-kind', 'Unknown kind for ' + n.id + '.', [n.id])
    else if (CONTROL_KINDS.has(n.kind) || n.kind === 'Prompt') {
      if (n.run !== null) add('Error', 'kind-mismatch', 'This kind handles its own execution.', [n.id])
      if (n.kind === 'Prompt') validatePrompt(graph, n, add)
    } else if (!(n.kind === 'Agent' && n.run === null && children.has(n.id))) {
      const kind = n.run && Object.hasOwn(STEPS, n.run) ? STEPS[n.run] : null
      if (!kind) add('Error', 'unknown-step', 'Unknown step for ' + n.id + '.', [n.id])
      else if (kind !== n.kind) add('Error', 'kind-mismatch', 'This step requires kind ' + kind + '.', [n.id])
    }
    if (n.run && Object.hasOwn(STEPS, n.run)) {
      const outputs = Array.isArray(n.params.outputs) ? n.params.outputs : n.params.outputs === undefined ? [] : [n.params.outputs]
      for (const output of new Set(outputs)) {
        if (typeof output !== 'string' || (!(STEP_OUTPUTS[n.run] ?? []).includes(output) && output !== n.params.fallback))
          add('Error', 'unsupported-output', 'The registered step cannot emit ' + String(output) + '.', [n.id])
      }
    }
    if ('inputs' in n.params) {
      const pattern = n.run === 'Publish' ? PUBLISH_INPUT : NODE_ID
      if (!Array.isArray(n.params.inputs) || n.params.inputs.some((id) => typeof id !== 'string' || !pattern.test(id)))
        add('Error', 'invalid-input', 'Inputs must be an array of node IDs.', [n.id])
      else if (n.run !== 'Publish' && n.kind !== 'Prompt') add('Error', 'unsupported-input', 'This step does not support declared inputs.', [n.id])
    }
    if (!children.has(n.id)) {
      const outgoing = graph.edges.filter((e) => e.from === n.id).map((e) => edgeLabels(e.label))
      for (const outcome of new Set(requiredOutcomes(n))) {
        const routed = (outcome !== null && (TERMINAL_OUTCOMES.has(outcome) || outgoing.some((labels) => labels.includes(outcome))))
          || outgoing.some((labels) => labels.length === 0)
        if (!routed) add('Error', 'missing-successor', `Node '${n.id}' needs a route for '${outcome ?? 'the unlabelled outcome'}'.`, [n.id])
      }
    }
    if (!n.description?.trim()) add('Warning', 'missing-description', `Node "${n.id}" has no description.`, [n.id])
  }
  const routes = new Map<string, Set<string>>()
  const nodeById = new Map(graph.nodes.map((n) => [n.id, n]))
  for (const [index, e] of graph.edges.entries()) {
    const edge = { from: e.from, to: e.to, index }
    const missing = [e.from, e.to].filter((id) => !ids.has(id))
    if (missing.length > 0) add('Error', 'unknown-node', 'Unknown edge endpoint ' + missing.join(', ') + '.', missing, edge)
    if (children.has(e.from) || children.has(e.to) || (e.overflow && children.has(e.overflow)))
      add('Error', 'child-only', 'Fan-out children can only run through their parent fan-out.', [e.from, e.to], edge)
    const used = routes.get(e.from) ?? new Set<string>()
    routes.set(e.from, used)
    const labels = edgeLabels(e.label)
    for (const label of new Set(labels.length ? labels : [''])) {
      if (used.has(label)) add('Error', 'ambiguous-route', 'More than one route for ' + (label || 'the default outcome') + '.', [e.from, e.to], edge)
      used.add(label)
    }
    const source = nodeById.get(e.from)
    const allowed = !source ? [] : source.kind === 'Gate' ? gateOutcomes(source) : source.kind === 'Wait' ? listParam(source.params.on) : listParam(source.params.outputs)
    for (const label of allowed.length > 0 ? labels : []) {
      if (!allowed.includes(label)) add('Error', 'unknown-output', `Edge ${e.from}[${label}] -> ${e.to}: '${e.from}' has no output '${label}'.`, [e.from], edge)
    }
    const overflow = e.overflow ? nodeById.get(e.overflow) : undefined
    if (e.maxIterations != null) {
      if (!Number.isInteger(e.maxIterations) || e.maxIterations < 1)
        add('Error', 'max-iterations', `Edge ${e.from} -> ${e.to} maxIterations must be at least 1.`, [e.from, e.to], edge)
      if (!e.overflow) add('Error', 'missing-overflow', `Edge ${e.from} -> ${e.to} has maxIterations but no overflow gate to open over the limit (D-2).`, [e.from, e.to], edge)
      else if (!overflow) add('Error', 'unknown-node', `Edge ${e.from} -> ${e.to} overflows to unknown node '${e.overflow}'.`, [e.overflow], edge)
      else if (overflow.kind !== 'Gate')
        add('Error', 'overflow-not-gate', `Edge ${e.from} -> ${e.to} overflows to '${e.overflow}', which is a ${overflow.kind === 'FanOut' ? 'fan-out' : overflow.kind.toLowerCase()} node, not a gate (D-2).`, [e.overflow], edge)
    } else if (e.overflow) {
      add('Error', 'max-iterations', `Edge ${e.from} -> ${e.to} names an overflow gate but no maxIterations.`, [e.from, e.to], edge)
    }
  }
  const sectionOf = new Map<string, string>()
  for (const s of graph.sections) {
    if (s.nodeIds.length === 0) add('Warning', 'empty-section', `Section "${s.title}" has no steps.`, [])
    for (const id of s.nodeIds) {
      const prior = sectionOf.get(id)
      if (!ids.has(id)) add('Error', 'unknown-node', `Section '${s.id}' lists unknown node '${id}'.`, [id])
      else if (prior && prior !== s.id) add('Error', 'section-overlap', `Node '${id}' is in sections '${prior}' and '${s.id}'; a node is in at most one.`, [id])
      else sectionOf.set(id, s.id)
    }
  }

  // A cycle breaks the rule only if it survives removing every Gate/Wait node and every bounded edge.
  const breaker = new Set(graph.nodes.filter((n) => n.kind === 'Gate' || n.kind === 'Wait').map((n) => n.id))
  const adj = new Map<string, string[]>()
  for (const e of graph.edges) {
    if (e.maxIterations !== null || breaker.has(e.from) || breaker.has(e.to) || !ids.has(e.from) || !ids.has(e.to)) continue
    adj.set(e.from, [...(adj.get(e.from) ?? []), e.to])
  }
  for (const scc of stronglyConnected([...ids].filter((id) => !breaker.has(id)), adj)) {
    const selfLoop = scc.length === 1 && (adj.get(scc[0]) ?? []).includes(scc[0])
    if (scc.length > 1 || selfLoop)
      add('Error', 'unbounded-cycle', `Cycle through ${scc.join(' → ')} has no gate or wait node and no maxIterations on its closing edge.`, scc)
  }

  return { valid: diagnostics.every((d) => d.severity !== 'Error'), diagnostics }
}

type AddDiagnostic = (severity: DiagnosticSeverity, code: string, message: string, nodeIds: string[], edge?: WorkflowDiagnosticDto['edge'], field?: string) => void

/** Port of `ReviewWorkflowValidator.ValidatePromptNode` (GH-63 S3): the same codes and fields; chain and producer availability stay server-only. */
function validatePrompt(graph: WorkflowGraphDto, n: WorkflowNodeDto, add: AddDiagnostic) {
  for (const field of Object.keys(n.params).filter((key) => !PROMPT_FIELDS.has(key)))
    add('Error', 'invalid-parameter', `Prompt '${n.id}' does not support '${field}'.`, [n.id], null, field)
  const timeout = n.params.timeout
  if (timeout !== undefined && !(typeof timeout === 'number' && Number.isInteger(timeout) && timeout >= 1 && timeout <= PROMPT_MAX_TIMEOUT))
    add('Error', 'invalid-parameter', `Prompt '${n.id}' needs a timeout of whole seconds from 1 to ${PROMPT_MAX_TIMEOUT}.`, [n.id], null, 'timeout')
  const rawContext = n.params.context
  const context = listParam(rawContext)
  if ((rawContext !== undefined && (!Array.isArray(rawContext) || rawContext.some((key) => typeof key !== 'string')))
    || context.some((key) => !PROMPT_CONTEXT.includes(key)) || new Set(context).size !== context.length)
    add('Error', 'invalid-parameter', `Prompt '${n.id}' context must list distinct keys from: ${PROMPT_CONTEXT.join(', ')}.`, [n.id], null, 'context')
  else if (context.includes('findings') && !(graph.nodes.some((node) => node.run === 'CollateFindings') && graph.nodes.some((node) => node.run === 'VerifyFindings')))
    add('Error', 'invalid-parameter', `Prompt '${n.id}' context 'findings' needs collate and verify nodes in the workflow.`, [n.id], null, 'context')
  const schema = n.params.outputSchema
  const fields = schema && typeof schema === 'object' && !Array.isArray(schema) ? Object.entries(schema) : []
  const prompt = n.params.prompt
  if (fields.length < 1 || fields.length > 8 || fields.some(([name, type]) => !SCHEMA_FIELD.test(name) || type !== 'string')
    || typeof prompt !== 'string' || !prompt.trim() || prompt.length > PROMPT_MAX_CHARS) {
    add('Error', 'invalid-parameter', `Prompt '${n.id}' needs prompt text up to ${PROMPT_MAX_CHARS} characters and an outputSchema of 1 to 8 string fields.`, [n.id])
    return
  }
  const inputs = listParam(n.params.inputs)
  if (inputs.length > PROMPT_MAX_INPUTS) add('Error', 'invalid-input', `Prompt '${n.id}' declares more than ${PROMPT_MAX_INPUTS} inputs.`, [n.id], null, 'inputs')
  if (inputs.includes(n.id)) add('Error', 'invalid-input', `Prompt '${n.id}' cannot read its own output.`, [n.id], null, 'inputs')
  for (const [, token] of prompt.matchAll(/\{\{([^{}]*)\}\}/g)) {
    const declared = (token.startsWith('input.') && inputs.includes(token.slice('input.'.length)))
      || (token.startsWith('context.') && context.includes(token.slice('context.'.length)))
    if (!declared) add('Error', 'invalid-parameter', `Prompt '${n.id}' references '{{${token}}}', which is not a declared input or context.`, [n.id], null, 'prompt')
  }
}

/** Tarjan's algorithm. */
function stronglyConnected(nodes: string[], adj: Map<string, string[]>): string[][] {
  let index = 0
  const idx = new Map<string, number>()
  const low = new Map<string, number>()
  const onStack = new Set<string>()
  const stack: string[] = []
  const out: string[][] = []
  const visit = (v: string) => {
    idx.set(v, index)
    low.set(v, index)
    index++
    stack.push(v)
    onStack.add(v)
    for (const w of adj.get(v) ?? []) {
      if (!idx.has(w)) {
        visit(w)
        low.set(v, Math.min(low.get(v)!, low.get(w)!))
      } else if (onStack.has(w)) {
        low.set(v, Math.min(low.get(v)!, idx.get(w)!))
      }
    }
    if (low.get(v) === idx.get(v)) {
      const scc: string[] = []
      let w: string
      do {
        w = stack.pop()!
        onStack.delete(w)
        scc.push(w)
      } while (w !== v)
      out.push(scc.reverse())
    }
  }
  for (const v of nodes) if (!idx.has(v)) visit(v)
  return out
}

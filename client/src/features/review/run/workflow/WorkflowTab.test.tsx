import { createElement, useEffect, type ComponentProps, type ComponentType } from 'react'
import { HttpResponse, http } from 'msw'
import { Link, Route, Routes, useParams } from 'react-router'
import { afterEach, beforeEach, expect, test, vi } from 'vitest'
import { act, pasteInto, renderWithProviders, screen, settleQueries, userEvent, waitFor, within } from '../../../../test/utils'
import { server } from '../../../../test/mocks/server'
import { reviewEngineKeys, type ReviewRunDetailDto, type WorkflowGraphDto, type WorkflowPolicyDto, type WorkflowValidationDto } from '../../../../api/reviewEngine'
import { createSeed } from '../../fake/seed'
import { validateWorkflowGraph } from '../../fake/validateWorkflow'
import { DEFAULT_WORKFLOW } from '../../fake/workflowSeed'
import { forceReviewApiMode } from '../../reviewApi'
import { useReviewUiStore } from '../../useReviewUiStore'
import { RunActivity } from '../../components/RunActivity'
import { WorkflowRevisions } from './WorkflowRevisions'
import { WorkflowTab } from './WorkflowTab'

const { fitView } = vi.hoisted(() => ({ fitView: vi.fn(async () => true) }))

vi.mock('@xyflow/react', async (importOriginal) => {
  const original = await importOriginal<typeof import('@xyflow/react')>()
  type CanvasProps = ComponentProps<typeof original.ReactFlow>
  function Canvas({ nodes, edges, nodeTypes, onInit, onNodeClick }: CanvasProps) {
    useEffect(() => {
      onInit?.({ fitView } as unknown as import('@xyflow/react').ReactFlowInstance)
    }, [onInit])
    return (
      <div>
        {nodes?.map((node) => {
          const View = nodeTypes?.[node.type ?? ''] as ComponentType<{ data: unknown }> | undefined
          return (
            <div key={node.id} data-testid={'graph-node-' + node.id}>
              {View && createElement(View, { data: node.data })}
              {node.type === 'step' && (
                <button type="button" onClick={(event) => onNodeClick?.(event, node)}>Select {node.id}</button>
              )}
            </div>
          )
        })}
        {edges?.map((edge) => (
          <span key={edge.id} data-testid="graph-edge">{edge.label ?? String(edge.data?.label ?? '')}</span>
        ))}
      </div>
    )
  }

  return { ...original, ReactFlow: Canvas, Background: () => null, Controls: () => null, Handle: () => null }
})

const now = Date.parse('2026-11-27T12:00:00Z')
const graph = {
  ...DEFAULT_WORKFLOW,
  nodes: DEFAULT_WORKFLOW.nodes.map((node) => node.id === 'human-approve'
    ? { ...node, params: { ...node.params, optional: true } }
    : node),
}
const [first, second] = createSeed(now).runs.map((run) => ({ ...run, workflowRevisionId: graph.revisionId }))

/** The `GET /api/review-workflows/steps` shape (GH-62 S3 D-6); a few registered steps are enough here. */
const STEP_CATALOGUE = {
  steps: [
    { run: 'Intake', kind: 'Code', outputs: [], chain: null, acceptsInputs: false, requiredSteps: [] },
    { run: 'CollateFindings', kind: 'Join', outputs: [], chain: null, acceptsInputs: false, requiredSteps: [] },
    { run: 'NeedsHumanApproval', kind: 'Code', outputs: ['yes', 'no'], chain: null, acceptsInputs: false, requiredSteps: [] },
    { run: 'RecordBaseDrift', kind: 'Code', outputs: [], chain: null, acceptsInputs: false, requiredSteps: [] },
    { run: 'BaseDriftCheck', kind: 'Decision', outputs: ['affected', 'unaffected'], chain: { family: 'Decision', default: 'decisions-default' }, acceptsInputs: false, requiredSteps: [] },
  ],
  gateDecisions: ['approve', 'another-round', 'close'],
  waitEvents: ['push', 'merge', 'close', 'base-moved', 'recheck', 'update-requested'],
}

function deferred<T>() {
  let resolve!: (value: T) => void
  const promise = new Promise<T>((settle) => { resolve = settle })
  return { promise, resolve }
}

function policy(run: ReviewRunDetailDto, gatesOff: boolean): WorkflowPolicyDto {
  return {
    runId: run.id,
    revisionId: graph.revisionId,
    name: graph.name,
    hash: graph.hash,
    nodes: [
      {
        nodeId: 'human-approve',
        onFailure: null,
        chain: null,
        gatesOff: { value: gatesOff, source: gatesOff ? 'RepoRule' : 'StepDefault' },
      },
      {
        nodeId: 'delta',
        onFailure: { value: 'stop', source: 'InstanceOverride' },
        chain: { value: 'decisions-default', source: 'StepDefault' },
        gatesOff: null,
      },
    ],
  }
}

function workflowRoute(run: ReviewRunDetailDto) {
  return '/reviews/' + run.id + '?tab=workflow'
}

function FixtureRoute({ runs }: { runs: ReviewRunDetailDto[] }) {
  const { runId } = useParams()
  const run = runs.find((candidate) => candidate.id === runId)!
  const other = runs.find((candidate) => candidate.id !== run.id)
  return (
    <>
      {other && <Link to={workflowRoute(other)}>Open other run</Link>}
      <RunActivity run={run} now={now} />
      <WorkflowTab run={run} now={now} />
    </>
  )
}

function renderWorkflow(...runs: ReviewRunDetailDto[]) {
  window.history.replaceState(null, '', workflowRoute(runs[0]))
  return renderWithProviders(
    <Routes>
      <Route path="/reviews/:runId" element={<FixtureRoute runs={runs} />} />
    </Routes>,
  )
}

async function selectGate(user: ReturnType<typeof userEvent.setup>) {
  await user.click(screen.getByRole('button', { name: 'Select human-approve' }))
}

beforeEach(() => {
  forceReviewApiMode('http')
  useReviewUiStore.setState({ sectionCollapse: {} })
  fitView.mockClear()
  server.use(
    http.get('/api/review-workflows/revisions/' + graph.revisionId, () => HttpResponse.json(graph)),
    http.get('/api/review-runs/:id/workflow-policy', ({ params }) =>
      HttpResponse.json(policy(params.id === first.id ? first : second, false))),
    http.get('/api/review-workflows/steps', () => HttpResponse.json(STEP_CATALOGUE)),
    http.get('/api/review-me', () => HttpResponse.json({ login: 'asmith', displayName: null, teams: [], maySaveInstanceWorkflow: true })),
  )
})

afterEach(() => {
  forceReviewApiMode(null)
  useReviewUiStore.setState({ sectionCollapse: {}, workflowDrafts: {} })
})

/** One entry of the toolbar's Change menu. */
async function change(user: ReturnType<typeof userEvent.setup>, item: string) {
  await user.click(screen.getByRole('button', { name: 'Change' }))
  await user.click(await screen.findByRole('menuitem', { name: item }))
  // The menu holds the keyboard focus until it is gone, and would take what is typed next.
  await waitFor(() => expect(screen.queryByRole('menu')).not.toBeInTheDocument())
}

/** The Change menu names the pinned workflow, with its whole hash on hover. */
async function showsHash(user: ReturnType<typeof userEvent.setup>) {
  await user.click(screen.getByRole('button', { name: 'Change' }))
  expect(await screen.findByTitle(graph.hash)).toHaveTextContent('pr-review · 9c41e2b07d3a')
  await user.click(screen.getByRole('button', { name: 'Change' }))
}

test('shows working reviewers on a parked fan-out and distinguishes capacity, people and events', async () => {
  const iteration = Math.max(...first.iterations.map((row) => row.iteration))
  const base = first.nodes[0]
  const startedAt = new Date(now - 25_000).toISOString()
  const run: ReviewRunDetailDto = {
    ...first,
    status: 'Queued',
    activeExecutions: [{ nodeId: 'reviewer', itemKey: 'security', startedAt }],
    nodes: [
      { ...base, iteration, id: 'fan', nodeId: 'review', kind: 'FanOut', status: 'Waiting', itemKey: null },
      { ...base, iteration, id: 'working', nodeId: 'reviewer', kind: 'Agent', status: 'Running', itemKey: 'security', reviewerTaskId: 'reviewer-task-1',
        startedAt, completedAt: null, model: 'sonnet', inputTokens: 100, outputTokens: 25 },
      { ...base, iteration, id: 'queued', nodeId: 'reviewer', kind: 'Agent', status: 'Pending', itemKey: 'correctness',
        startedAt: null, completedAt: null, model: null, inputTokens: 0, outputTokens: 0 },
      { ...base, iteration, id: 'gate', nodeId: 'human-approve', kind: 'Gate', status: 'Waiting', itemKey: null },
      { ...base, iteration, id: 'wait', nodeId: 'await-fixes', kind: 'Wait', status: 'Waiting', itemKey: null },
    ],
  }
  renderWorkflow(run)

  const fan = within(await screen.findByTestId('graph-node-review'))
  expect(screen.getByText('Now running')).toBeInTheDocument()
  expect(screen.getByText('Waiting for reviewer results')).toBeInTheDocument()
  expect(screen.getByText('25s').closest('time')).toHaveAttribute('datetime', startedAt)
  expect(fan.getByText('running')).toBeInTheDocument()
  expect(fan.getByText('1/2 working · 25s')).toBeInTheDocument()
  expect(fan.getByLabelText('security · running · 25s · 125 tokens · sonnet')).toBeInTheDocument()
  expect(fan.getByLabelText(/correctness · queued/)).toBeInTheDocument()
  expect(within(screen.getByTestId('graph-node-human-approve')).getByText('waiting on a person')).toBeInTheDocument()
  expect(within(screen.getByTestId('graph-node-await-fixes')).getByText('waiting on an event')).toBeInTheDocument()
  await userEvent.click(screen.getByRole('button', { name: 'Select reviewer' }))
  expect(await screen.findByRole('link', { name: 'Open reviewer task for security' }))
    .toHaveAttribute('href', '/orchestrator?tab=delegations&task=reviewer-task-1')
})

test('C2109_S1_diagnostic_focus', async () => {
  const edgeIndex = graph.edges.findIndex((edge) => edge.from === 'await-merge' && edge.to === 'base-drift')
  expect(edgeIndex).toBeGreaterThanOrEqual(0)
  const diagnostics: WorkflowValidationDto = {
    valid: false,
    diagnostics: [
      { severity: 'Error', code: 'unknown-chain', message: 'Choose a valid chain.', nodeIds: ['base-drift'], edge: null },
      { severity: 'Warning', code: 'edge-warning', message: 'Check this route.', nodeIds: [], edge: { from: 'await-merge', to: 'base-drift', index: edgeIndex } },
      { severity: 'Warning', code: 'graph-wide', message: 'Graph-wide note.', nodeIds: [], edge: null },
    ],
  }
  server.use(http.post('/api/review-workflows/validate', () => HttpResponse.json(diagnostics)))
  const { queryClient } = renderWorkflow(first)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  expect(screen.queryByTestId('graph-node-base-drift')).not.toBeInTheDocument()
  await change(user, 'Check it for mistakes')
  await settleQueries(queryClient)
  expect(screen.getByText(/Graph-wide note/)).toBeInTheDocument()

  screen.getByRole('button', { name: 'await-merge → base-drift' }).focus()
  await user.keyboard('{Enter}')
  await waitFor(() => expect(screen.getByRole('heading', { name: 'base-drift' })).toHaveFocus())
  expect(within(screen.getByTestId('graph-node-base-drift')).getByLabelText('1 error')).toBeVisible()
  expect(screen.getAllByTestId('graph-edge').filter((element) => element.textContent?.includes('1 warning'))).toHaveLength(1)
  await waitFor(() => expect(fitView).toHaveBeenCalledWith(expect.objectContaining({
    nodes: expect.arrayContaining([{ id: 'await-merge' }, { id: 'base-drift' }]),
  })))

  await user.click(screen.getByRole('button', { name: 'Sections' }))
  const toggle = await screen.findByRole('menuitem', { name: 'Fold Intake' })
  expect(screen.getByTestId('graph-node-intake')).toBeVisible()
  toggle.focus()
  await user.keyboard('{Enter}')
  expect(screen.queryByTestId('graph-node-intake')).not.toBeInTheDocument()
  await act(async () => {
    await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()))
  })
  expect(toggle).toHaveFocus()
  expect(toggle).toHaveAccessibleName('Open Intake')
})

test('C2109_S1_policy_identity', async () => {
  const firstStarted = deferred<void>()
  const lateFirst = deferred<WorkflowPolicyDto>()
  const secondStarted = deferred<void>()
  const secondPolicy = deferred<WorkflowPolicyDto>()
  let firstReads = 0
  server.use(http.get('/api/review-runs/:id/workflow-policy', async ({ params, request }) => {
    expect(new URL(request.url).searchParams.get('revisionId')).toBe(graph.revisionId)
    if (params.id === first.id) {
      if (firstReads++ === 0) return HttpResponse.json(policy(first, true))
      firstStarted.resolve()
      return HttpResponse.json(await lateFirst.promise)
    }
    secondStarted.resolve()
    return HttpResponse.json(await secondPolicy.promise)
  }))
  const { queryClient } = renderWorkflow(first, second)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  await selectGate(user)
  expect(screen.getByText('Gate · off · Repository rule')).toBeVisible()

  try {
    void queryClient.invalidateQueries({ queryKey: reviewEngineKeys.workflowPolicy(first.id, graph.revisionId) })
    await firstStarted.promise
    await user.click(screen.getByRole('link', { name: 'Open other run' }))
    await selectGate(user)
    expect(screen.getByText('Loading current server policy…')).toBeVisible()
    expect(screen.queryByText('Gate · off · Repository rule')).not.toBeInTheDocument()
    await secondStarted.promise
    await act(async () => secondPolicy.resolve(policy(second, false)))
    expect(await screen.findByText('Gate · on · Step default')).toBeVisible()
    await showsHash(user)
  } finally {
    secondPolicy.resolve(policy(second, false))
    lateFirst.resolve(policy(first, true))
    await settleQueries(queryClient)
  }

  expect(screen.getByText('Gate · on · Step default')).toBeVisible()
  expect(screen.queryByText('Gate · off · Repository rule')).not.toBeInTheDocument()
})

test('C2109_S1_no_policy_for_missing_revision', async () => {
  const missing = { ...second, workflowRevisionId: 'missing-revision' }
  const missingPolicyCalls = vi.fn()
  server.use(
    http.get('/api/review-workflows/revisions/missing-revision', () => new HttpResponse(null, { status: 404 })),
    http.get('/api/review-runs/' + missing.id + '/workflow-policy', () => {
      missingPolicyCalls()
      return HttpResponse.json(policy(missing, true))
    }),
  )
  const { queryClient } = renderWorkflow(first, missing)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  await selectGate(user)
  expect(screen.getByText('Gate · on · Step default')).toBeVisible()
  await user.click(screen.getByRole('link', { name: 'Open other run' }))
  await settleQueries(queryClient)
  expect(screen.getByText('Could not load the workflow')).toBeVisible()
  expect(screen.queryByText('Effective policy')).not.toBeInTheDocument()
  expect(missingPolicyCalls).not.toHaveBeenCalled()
})

// About 40 steps through the Change menu and fields, each re-rendering the graph. Typed key by key it took up to 28 s on
// loaded server2; with the description and chain pasted, 8.4 to 22.5 s at load 25 to 42 on 24 cores. 45 s is about twice
// the slowest.
test('C2109_S2_validates_only_the_current_workflow_draft', async () => {
  const initialRequest = deferred<WorkflowGraphDto>()
  const initialResponse = deferred<WorkflowValidationDto>()
  const editedRequest = deferred<WorkflowGraphDto>()
  const description = 'A draft description'
  const originalDelta = graph.nodes.find((node) => node.id === 'delta')!
  server.use(http.post('/api/review-workflows/validate', async ({ request }) => {
    const candidate = await request.json() as WorkflowGraphDto
    const delta = candidate.nodes.find((node) => node.id === 'delta')
    if (delta?.description === originalDelta.description && Object.keys(delta.params).length === 0) {
      initialRequest.resolve(candidate)
      return HttpResponse.json(await initialResponse.promise)
    }
    if (delta?.description !== description || delta.params.chain !== 'custom-chain') {
      return HttpResponse.json<WorkflowValidationDto>({ valid: true, diagnostics: [] })
    }
    editedRequest.resolve(candidate)
    return HttpResponse.json<WorkflowValidationDto>({
      valid: false,
      diagnostics: [{ severity: 'Error', code: 'unknown-chain', message: 'Choose a configured chain.', nodeIds: ['delta'], edge: null }],
    })
  }))
  const { queryClient } = renderWorkflow(first, second)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  await user.click(screen.getByRole('button', { name: 'Select delta' }))
  await change(user, 'Edit this workflow')
  await change(user, 'Check it for mistakes')

  try {
    expect(await initialRequest.promise).toEqual(graph)
    expect(screen.getByText('Instance override: stop')).toBeVisible()
    await user.selectOptions(screen.getByRole('combobox', { name: 'On failure' }), 'continue')
    await user.type(screen.getByRole('textbox', { name: 'Output declarations' }), 'full{Enter}')
    const notes = screen.getByRole('textbox', { name: 'Description' })
    await user.clear(notes)
    await user.paste(description)
    await pasteInto(screen.getByRole('textbox', { name: 'Chain' }), 'custom-chain')
    const submitted = await editedRequest.promise
    expect(submitted.nodes.find((node) => node.id === 'delta')).toMatchObject({
      description,
      params: { chain: 'custom-chain', onFailure: 'continue', outputs: ['full'] },
    })
    expect(submitted.edges).toEqual(graph.edges)
    expect(await screen.findByText(/Choose a configured chain/)).toBeVisible()
    expect(within(screen.getByTestId('graph-node-delta')).getByLabelText('1 error')).toBeVisible()

    initialResponse.resolve({ valid: true, diagnostics: [] })
    await waitFor(() => expect(queryClient.isMutating()).toBe(0))
    expect(screen.getByText(/Choose a configured chain/)).toBeVisible()
    await showsHash(user)

    await user.click(screen.getByRole('link', { name: 'Open other run' }))
    expect(screen.queryByRole('radiogroup', { name: 'Which graph' })).not.toBeInTheDocument()
    await user.click(screen.getByRole('link', { name: 'Open other run' }))
    await user.click(screen.getByRole('button', { name: 'Select delta' }))
    expect(screen.getByRole('textbox', { name: 'Description' })).toHaveValue(description)

    const confirm = vi.spyOn(window, 'confirm').mockReturnValueOnce(false).mockReturnValueOnce(true)
    try {
      await change(user, 'Discard your draft')
      expect(screen.getByRole('textbox', { name: 'Description' })).toHaveValue(description)
      await change(user, 'Discard your draft')
      expect(screen.queryByRole('textbox', { name: 'Description' })).not.toBeInTheDocument()
      expect(confirm).toHaveBeenCalledTimes(2)
    } finally {
      confirm.mockRestore()
    }
  } finally {
    initialResponse.resolve({ valid: true, diagnostics: [] })
  }
}, 45_000)

test('C2109_S2_edits_typed_publish_inputs_and_restores_implicit_lookup', async () => {
  const submitted = vi.fn<(candidate: WorkflowGraphDto) => void>()
  server.use(http.post('/api/review-workflows/validate', async ({ request }) => {
    submitted(await request.json() as WorkflowGraphDto)
    return HttpResponse.json<WorkflowValidationDto>({ valid: true, diagnostics: [] })
  }))
  const { queryClient } = renderWorkflow(first)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  await user.click(screen.getByRole('button', { name: 'Select publish' }))
  await change(user, 'Edit this workflow')

  const declared = screen.queryByRole('switch', { name: 'Declare Publish inputs' })
  expect(declared).toBeInTheDocument()
  expect(declared).not.toBeChecked()
  await user.click(declared!)
  const collate = screen.getByRole('combobox', { name: 'Collate findings' })
  expect(within(collate).getAllByRole('option').map((option) => option.getAttribute('value'))).toEqual(['', 'collate'])
  await user.selectOptions(collate, 'collate')
  await user.selectOptions(screen.getByRole('combobox', { name: 'Verify findings' }), 'verify')
  await user.selectOptions(screen.getByRole('combobox', { name: 'Select checks' }), 'select')
  await change(user, 'Check it for mistakes')
  await waitFor(() => expect(submitted.mock.lastCall?.[0].nodes.find((node) => node.id === 'publish')?.params.inputs)
    .toEqual(['collate', 'verify', 'select']))

  await user.click(declared!)
  await waitFor(() => expect(submitted.mock.lastCall?.[0].nodes.find((node) => node.id === 'publish')?.params)
    .not.toHaveProperty('inputs'))
  expect(graph.nodes.find((node) => node.id === 'publish')?.params).not.toHaveProperty('inputs')
})

test('C2109_S2_edits_numeric_work_timeout_and_preserves_legacy_wait_value', async () => {
  const submitted = vi.fn<(candidate: WorkflowGraphDto) => void>()
  server.use(http.post('/api/review-workflows/validate', async ({ request }) => {
    submitted(await request.json() as WorkflowGraphDto)
    return HttpResponse.json<WorkflowValidationDto>({ valid: true, diagnostics: [] })
  }))
  const { queryClient } = renderWorkflow(first)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  await user.click(screen.getByRole('button', { name: 'Select verify' }))
  await change(user, 'Edit this workflow')

  const timeout = screen.queryByRole('textbox', { name: 'Timeout (seconds)' })
  expect(timeout).toBeInTheDocument()
  await user.type(timeout!, '45')
  await change(user, 'Check it for mistakes')
  await waitFor(() => expect(submitted.mock.lastCall?.[0].nodes.find((node) => node.id === 'verify')?.params.timeout)
    .toBe(45))

  await user.clear(timeout!)
  await user.click(screen.getByRole('button', { name: 'Select publish' }))
  expect(screen.queryByRole('textbox', { name: 'Timeout (seconds)' })).not.toBeInTheDocument()
  await user.click(screen.getByRole('button', { name: 'Select await-fixes' }))
  expect(screen.getByText(/Legacy wait timeout \(14d\) is informational/)).toBeVisible()
  expect(screen.queryByRole('textbox', { name: 'Timeout (seconds)' })).not.toBeInTheDocument()
  await change(user, 'Check it for mistakes')
  await waitFor(() => {
    const nodes = submitted.mock.lastCall?.[0].nodes
    expect(nodes?.find((node) => node.id === 'verify')?.params).not.toHaveProperty('timeout')
    expect(nodes?.find((node) => node.id === 'await-fixes')?.params.timeout).toBe('14d')
  })
})

test('C2109_S2_compares_the_local_draft_with_the_pinned_workflow', async () => {
  server.use(http.post('/api/review-workflows/validate', () =>
    HttpResponse.json<WorkflowValidationDto>({ valid: true, diagnostics: [] })))
  const { queryClient } = renderWorkflow(first)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  await change(user, 'Edit this workflow')

  await change(user, 'Compare with this review')
  const comparison = within(screen.getByRole('region', { name: 'Draft comparison' }))
  expect(comparison.getByText('No changes from the pinned workflow.')).toBeVisible()
  await user.click(comparison.getByText('Pinned workflow · pr-review · 9c41e2b07d3a'))
  expect(comparison.getByText('Revision ID ' + graph.revisionId)).toBeVisible()
  expect(comparison.getByText('Hash ' + graph.hash)).toBeVisible()

  await user.click(screen.getByRole('button', { name: 'Select delta' }))
  const originalDelta = graph.nodes.find((node) => node.id === 'delta')!
  const description = screen.getByRole('textbox', { name: 'Description' })
  await user.clear(description)
  await user.paste('Draft-only description')
  await user.selectOptions(screen.getByRole('combobox', { name: 'On failure' }), 'continue')
  const descriptionChange = within(comparison.getByRole('group', { name: 'delta · Description' }))
  expect(descriptionChange.getByText(originalDelta.description!)).toBeVisible()
  expect(descriptionChange.getByText('Draft-only description')).toBeVisible()
  const failureChange = within(comparison.getByRole('group', { name: 'delta · onFailure' }))
  expect(failureChange.getByText('Unset')).toBeVisible()
  expect(failureChange.getByText('"continue"')).toBeVisible()

  await user.click(screen.getByRole('button', { name: 'Full screen' }))
  const fullscreen = within(await screen.findByTestId('review-workflow-fullscreen'))
  expect(within(fullscreen.getByRole('region', { name: 'Draft comparison' })).getByText('Draft-only description')).toBeVisible()
  expect(fullscreen.getByTestId('graph-node-delta')).toBeVisible()
})

const repoRun = { ...first, subject: { ...first.subject, repositoryKey: 'github|42' } }
const savedId = '7a1d0f6e-0000-4000-8000-000000000001'

function summary(id: string, name: string, createdAt: string) {
  return { id, hash: 'sha256:' + id.replace(/-/g, '').padEnd(64, '0'), name, scope: 'Repository', repositoryKey: 'github|42', note: name + ' note', authorLogin: 'asmith', createdAt }
}

async function openSaveForm(user: ReturnType<typeof userEvent.setup>) {
  await change(user, 'Edit this workflow')
  await change(user, 'Saved versions')
  await user.type(screen.getByRole('textbox', { name: 'Revision name' }), 'Stricter drift')
  await user.type(screen.getByRole('textbox', { name: 'Revision note' }), 'Raise the drift limit')
}

test('C2109_S2_save_revision', async () => {
  let saved: Record<string, unknown> | null = null
  server.use(
    http.get('/api/review-workflows/revisions', () => HttpResponse.json({ items: [], total: 0 })),
    http.post('/api/review-workflows/revisions', async ({ request }) => {
      saved = await request.json() as Record<string, unknown>
      return HttpResponse.json(summary(savedId, 'Stricter drift', '2026-11-30T10:00:00Z'), { status: 201 })
    }),
  )
  const { queryClient } = renderWorkflow(repoRun)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  await openSaveForm(user)
  expect(screen.getByRole('radio', { name: 'This repository' })).toBeChecked()
  await user.click(screen.getByRole('button', { name: 'Save revision' }))
  await settleQueries(queryClient)

  expect(saved).toMatchObject({ scope: 'Repository', repositoryKey: 'github|42', name: 'Stricter drift', note: 'Raise the drift limit', graph: { name: graph.name } })
  const status = screen.getByRole('status')
  expect(status).toHaveTextContent('Saved revision ' + savedId)
  expect(status).toHaveTextContent('New runs use it; existing runs keep their pinned revision.')
})

test('GH62_D5_instance_scope_is_disabled_for_a_viewer_off_the_allow_list', async () => {
  server.use(
    http.get('/api/review-me', () => HttpResponse.json({ login: 'mallory', displayName: null, teams: [], maySaveInstanceWorkflow: false })),
    http.get('/api/review-workflows/revisions', () => HttpResponse.json({ items: [], total: 0 })),
  )
  const { queryClient } = renderWorkflow(repoRun)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  await openSaveForm(user)
  await settleQueries(queryClient)

  expect(screen.getByRole('radio', { name: 'All repositories' })).toBeDisabled()
  expect(screen.getByRole('radio', { name: 'This repository' })).toBeEnabled()
  expect(screen.getByText(/operator allow-list \(Review:WorkflowEditors\)/)).toBeVisible()
})

test('GH62_save_sends_its_base_and_a_conflict_offers_save_anyway', async () => {
  const newest = summary('7a1d0f6e-0000-4000-8000-000000000009', 'Someone else', '2026-11-30T09:00:00Z')
  const posted: Record<string, unknown>[] = []
  server.use(
    http.get('/api/review-workflows/revisions', () => HttpResponse.json({ items: [newest], total: 1 })),
    http.post('/api/review-workflows/revisions', async ({ request }) => {
      const body = await request.json() as Record<string, unknown>
      posted.push(body)
      return body.force
        ? HttpResponse.json(summary(savedId, 'Stricter drift', '2026-11-30T10:00:00Z'), { status: 201 })
        : HttpResponse.json({ title: 'The workflow at this scope changed since you started editing.', status: 409, code: 'workflow_save_conflict' }, { status: 409 })
    }),
  )
  const { queryClient } = renderWorkflow(repoRun)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  await openSaveForm(user)
  await settleQueries(queryClient)
  await user.click(screen.getByRole('button', { name: 'Save revision' }))
  await settleQueries(queryClient)

  expect(posted[0]).toMatchObject({ scope: 'Repository', baseRevisionId: newest.id })
  expect(posted[0].force).toBeUndefined()
  expect(screen.queryByRole('status')).not.toBeInTheDocument()
  await user.click(screen.getByRole('button', { name: 'Save anyway' }))
  await settleQueries(queryClient)

  expect(posted[1]).toMatchObject({ baseRevisionId: newest.id, force: true })
  expect(screen.getByRole('status')).toHaveTextContent('Saved revision ' + savedId)
})

test('GH62_S4_next_round_save_sends_the_run_and_no_base', async () => {
  const newest = summary('7a1d0f6e-0000-4000-8000-000000000009', 'Someone else', '2026-11-30T09:00:00Z')
  const posted: Record<string, unknown>[] = []
  server.use(
    http.get('/api/review-workflows/revisions', () => HttpResponse.json({ items: [newest], total: 1 })),
    http.post('/api/review-workflows/revisions', async ({ request }) => {
      posted.push(await request.json() as Record<string, unknown>)
      return HttpResponse.json({ ...summary(savedId, 'Stricter drift', '2026-11-30T10:00:00Z'), scope: 'NextRound' }, { status: 201 })
    }),
  )
  const { queryClient } = renderWorkflow(repoRun)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  await openSaveForm(user)
  await settleQueries(queryClient)
  const nextRound = screen.getByRole('radio', { name: "This run's next round" })
  expect(nextRound).toBeEnabled()
  await user.click(nextRound)
  expect(screen.getByTestId('workflow-next-round-note')).toHaveTextContent('Saved for this run only')
  await user.click(screen.getByRole('button', { name: 'Save revision' }))
  await settleQueries(queryClient)

  expect(posted).toHaveLength(1)
  expect(posted[0]).toMatchObject({ scope: 'NextRound', runId: repoRun.id, name: 'Stricter drift', note: 'Raise the drift limit' })
  expect(posted[0]).not.toHaveProperty('baseRevisionId')
  expect(posted[0]).not.toHaveProperty('repositoryKey')
})

test('GH62_S4_next_round_scope_is_disabled_without_a_run', async () => {
  server.use(http.get('/api/review-workflows/revisions', () => HttpResponse.json({ items: [], total: 0 })))
  const { queryClient } = renderWithProviders(
    <WorkflowRevisions repositoryKey="github|42" runId={null} draft={graph} nodeIds={new Set(graph.nodes.map((node) => node.id))}
      onFocus={() => {}} onOpen={() => null} onCompare={() => null} />,
  )
  await settleQueries(queryClient)

  expect(screen.getByRole('radio', { name: "This run's next round" })).toBeDisabled()
  expect(screen.getByRole('radio', { name: 'This repository' })).toBeEnabled()
})

test('C2109_S2_save_refused_shows_diagnostics', async () => {
  server.use(
    http.get('/api/review-workflows/revisions', () => HttpResponse.json({ items: [], total: 0 })),
    http.post('/api/review-workflows/revisions', () => HttpResponse.json({
      error: 'workflow_invalid',
      validation: { valid: false, diagnostics: [{ severity: 'Error', code: 'workflow_topology_change', message: 'Edit node configuration only.', nodeIds: ['intake'], edge: null }] },
    }, { status: 422 })),
  )
  const { queryClient } = renderWorkflow(repoRun)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  await openSaveForm(user)
  await user.click(screen.getByRole('button', { name: 'Save revision' }))
  await settleQueries(queryClient)

  expect(screen.getByText(/Edit node configuration only\./)).toBeVisible()
  expect(screen.queryByRole('status')).not.toBeInTheDocument()
  expect(screen.queryByText(/New runs use it/)).not.toBeInTheDocument()
})

test('C2109_S2_revisions_list', async () => {
  const newer = summary('7a1d0f6e-0000-4000-8000-000000000003', 'Newest', '2026-11-30T11:00:00Z')
  const older = summary('7a1d0f6e-0000-4000-8000-000000000002', 'Older', '2026-11-29T11:00:00Z')
  const pages: string[] = []
  const revised = {
    ...graph,
    revisionId: newer.id,
    hash: newer.hash,
    nodes: graph.nodes.map((node) => node.id === 'base-drift' ? { ...node, description: 'Saved drift check' } : node),
  }
  server.use(
    http.get('/api/review-workflows/revisions', ({ request }) => {
      const search = new URL(request.url).searchParams
      pages.push([search.get('scope'), search.get('repositoryKey'), search.get('page')].join(' '))
      return HttpResponse.json(search.get('page') === '1' ? { items: [newer, older], total: 25 } : { items: [], total: 25 })
    }),
    http.get('/api/review-workflows/revisions/' + newer.id, () => HttpResponse.json(revised)),
  )
  const { queryClient } = renderWorkflow(repoRun)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  await change(user, 'Saved versions')
  await settleQueries(queryClient)

  const items = screen.getAllByRole('listitem').filter((item) => item.closest('[aria-label="Saved revisions"]'))
  expect(items.map((item) => within(item).getByRole('heading').textContent)).toEqual(['Newest', 'Older'])
  expect(items[0]).toHaveTextContent('Newest note')
  expect(items[0]).toHaveTextContent('asmith')
  expect(items[0]).toHaveTextContent(newer.hash.slice(7, 19))
  expect(pages).toEqual(['Repository github|42 1'])

  await user.click(within(items[0]).getByRole('button', { name: 'Open as draft' }))
  await settleQueries(queryClient)
  await change(user, 'Compare with this review')
  expect(within(screen.getByRole('region', { name: 'Draft comparison' })).getByRole('group', { name: 'base-drift · Description' })).toHaveTextContent('Saved drift check')

  await user.click(screen.getByRole('button', { name: 'Next' }))
  await settleQueries(queryClient)
  expect(pages).toEqual(['Repository github|42 1', 'Repository github|42 2'])
})

test('GH62_S3_opens_and_compares_a_revision_with_different_steps', async () => {
  const revision = summary('7a1d0f6e-0000-4000-8000-000000000004', 'New steps', '2026-11-30T12:00:00Z')
  const route = (from: string, to: string) => ({ from, to, label: null, maxIterations: null, isBackEdge: false })
  const topology: WorkflowGraphDto = {
    ...graph,
    revisionId: revision.id,
    hash: revision.hash,
    sections: graph.sections.map((section) => ({
      ...section,
      nodeIds: [...section.nodeIds.filter((id) => id !== 'record-drift'), ...(section.id === 'review' ? ['note-publish'] : [])],
    })),
    nodes: [
      ...graph.nodes.filter((node) => node.id !== 'record-drift'),
      { id: 'note-publish', kind: 'Code', run: 'RecordBaseDrift', description: 'Notes the publish.', params: {} },
    ],
    edges: [
      ...graph.edges.filter((edge) => edge.from !== 'record-drift' && edge.to !== 'record-drift' && !(edge.from === 'publish' && edge.to === 'route')),
      route('publish', 'note-publish'),
      route('note-publish', 'route'),
    ],
  }
  server.use(
    http.get('/api/review-workflows/revisions', () => HttpResponse.json({ items: [revision], total: 1 })),
    http.get('/api/review-workflows/revisions/' + revision.id, () => HttpResponse.json(topology)),
    http.post('/api/review-workflows/validate', () => HttpResponse.json<WorkflowValidationDto>({ valid: true, diagnostics: [] })),
  )
  const { queryClient } = renderWorkflow(repoRun)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  await change(user, 'Edit this workflow')
  await change(user, 'Saved versions')
  await settleQueries(queryClient)
  const item = within(screen.getByRole('list', { name: 'Saved revisions' })).getByRole('listitem')

  // the saved revision is the base and the unchanged draft (the pinned graph) is compared with it
  await user.click(within(item).getByRole('button', { name: 'Compare with draft' }))
  await settleQueries(queryClient)
  expect(screen.queryByText(/different steps/)).not.toBeInTheDocument()
  let comparison = within(screen.getByRole('region', { name: 'Draft comparison' }))
  expect(within(comparison.getByRole('list', { name: 'Steps added' })).getByText(/^record-drift/)).toBeVisible()
  expect(within(comparison.getByRole('list', { name: 'Steps removed' })).getByText(/^note-publish/)).toBeVisible()

  await user.click(within(item).getByRole('button', { name: 'Open as draft' }))
  await settleQueries(queryClient)
  expect(screen.queryByText(/different steps/)).not.toBeInTheDocument()
  expect(screen.getByText('not saved')).toBeVisible()
  await change(user, 'Compare with this review')
  comparison = within(screen.getByRole('region', { name: 'Draft comparison' }))
  expect(within(comparison.getByRole('list', { name: 'Steps added' })).getByText(/^note-publish/)).toBeVisible()
  expect(within(comparison.getByRole('list', { name: 'Steps removed' })).getByText(/^record-drift/)).toBeVisible()
  const added = within(comparison.getByRole('list', { name: 'Routes added' }))
  expect(added.getByText(/^publish → note-publish/)).toBeVisible()
  expect(added.getByText(/^note-publish → route/)).toBeVisible()
  const removed = within(comparison.getByRole('list', { name: 'Routes removed' }))
  expect(removed.getByText(/^publish → route/)).toBeVisible()
  expect(removed.getByText(/^record-drift → await-fixes/)).toBeVisible()
})

/** Serves the fake mirror's validation and records each validated draft. */
function validateWithMirror() {
  const submitted = vi.fn<(candidate: WorkflowGraphDto) => void>()
  server.use(http.post('/api/review-workflows/validate', async ({ request }) => {
    const candidate = await request.json() as WorkflowGraphDto
    submitted(candidate)
    return HttpResponse.json(validateWorkflowGraph(candidate))
  }))
  return submitted
}

async function editStep(user: ReturnType<typeof userEvent.setup>, id: string) {
  await user.click(screen.getByRole('button', { name: 'Select ' + id }))
  await change(user, 'Edit this workflow')
}

test('GH62_S3_adds_a_catalogue_step_and_the_draft_view_shows_it', async () => {
  const submitted = validateWithMirror()
  const { queryClient } = renderWorkflow(first)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  await editStep(user, 'route')
  await settleQueries(queryClient)

  const form = within(screen.getByRole('group', { name: 'Add step' }))
  const step = form.getByRole('combobox', { name: 'Step' })
  const offered = within(step).getAllByRole('option').map((option) => option.getAttribute('value'))
  expect(offered).toEqual(expect.arrayContaining(['NeedsHumanApproval', 'RecordBaseDrift', 'BaseDriftCheck', 'Gate', 'Wait']))
  expect(offered).not.toContain('Intake')
  expect(offered).not.toContain('CollateFindings')
  await user.selectOptions(step, 'NeedsHumanApproval')
  const id = form.getByRole('textbox', { name: 'Step id' })
  expect(id).toHaveValue('needs-human-approval-2')
  expect(form.getByRole('combobox', { name: 'Section' })).toHaveValue('decide')
  await user.clear(id)
  await user.type(id, 'route')
  expect(form.getByText('Step id route is already used.')).toBeVisible()
  expect(form.getByRole('button', { name: 'Add step' })).toBeDisabled()
  await user.clear(id)
  await user.type(id, 'second-approval')
  await user.click(form.getByRole('button', { name: 'Add step' }))

  expect(screen.getByTestId('graph-node-second-approval')).toBeInTheDocument()
  expect(screen.getByRole('radio', { name: 'Your draft' })).toBeChecked()
  expect(screen.getByText('not saved')).toBeVisible()
  await waitFor(() => {
    const candidate = submitted.mock.lastCall?.[0]
    expect(candidate?.nodes.find((node) => node.id === 'second-approval')).toMatchObject({ kind: 'Code', run: 'NeedsHumanApproval' })
    expect(candidate?.sections.find((section) => section.id === 'decide')?.nodeIds).toContain('second-approval')
  })
})

test('GH62_S3_deletes_a_step_after_confirm_and_its_routes_go', async () => {
  const submitted = validateWithMirror()
  const { queryClient } = renderWorkflow(first)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  await editStep(user, 'record-drift')
  await settleQueries(queryClient)

  const confirm = vi.spyOn(window, 'confirm').mockReturnValueOnce(false).mockReturnValueOnce(true)
  try {
    await user.click(screen.getByRole('button', { name: 'Delete step' }))
    expect(confirm).toHaveBeenCalledTimes(1)
    expect(confirm.mock.lastCall?.[0]).toContain('await-fixes → record-drift')
    expect(confirm.mock.lastCall?.[0]).toContain('record-drift → await-fixes')
    expect(screen.getByTestId('graph-node-record-drift')).toBeInTheDocument()
    expect(screen.queryByText('not saved')).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Delete step' }))
    expect(confirm).toHaveBeenCalledTimes(2)
  } finally {
    confirm.mockRestore()
  }
  expect(screen.queryByTestId('graph-node-record-drift')).not.toBeInTheDocument()
  expect(screen.getByRole('radio', { name: 'Your draft' })).toBeChecked()
  await waitFor(() => {
    const candidate = submitted.mock.lastCall?.[0]
    expect(candidate?.nodes.some((node) => node.id === 'record-drift')).toBe(false)
    expect(candidate?.edges.filter((edge) => edge.from === 'record-drift' || edge.to === 'record-drift')).toEqual([])
    expect(candidate?.edges).toHaveLength(graph.edges.length - 2)
  })
})

test('GH62_S3_entry_step_cannot_be_deleted', async () => {
  validateWithMirror()
  const { queryClient } = renderWorkflow(first)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  await editStep(user, 'intake')
  await settleQueries(queryClient)

  expect(screen.getByRole('button', { name: 'Delete step' })).toBeDisabled()
  expect(screen.getByText('The entry step cannot be deleted.')).toBeVisible()
  expect(screen.getByTestId('graph-node-intake')).toBeInTheDocument()
})

test('GH62_S3_draft_view_hides_the_run_overlay_and_pinned_view_keeps_it', async () => {
  validateWithMirror()
  const { queryClient } = renderWorkflow(first)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  const intake = () => within(screen.getByTestId('graph-node-intake'))
  expect(intake().queryByText('not reached')).not.toBeInTheDocument()
  await change(user, 'Edit this workflow')

  // a draft with the pinned topology opens on the run overlay
  expect(screen.getByRole('radio', { name: 'This review' })).toBeChecked()
  expect(intake().queryByText('not reached')).not.toBeInTheDocument()
  await user.click(screen.getByRole('radio', { name: 'Your draft' }))
  expect(intake().getByText('not reached')).toBeVisible()
  expect(screen.getByRole('radio', { name: 'Your draft' })).toBeChecked()

  await user.click(screen.getByRole('radio', { name: 'This review' }))
  expect(intake().queryByText('not reached')).not.toBeInTheDocument()
  expect(screen.getByRole('radio', { name: 'This review' })).toBeChecked()
})

test('GH62_S3_moves_a_step_to_another_section', async () => {
  const submitted = validateWithMirror()
  const { queryClient } = renderWorkflow(first)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  await editStep(user, 'bot-approve')
  await settleQueries(queryClient)

  await user.click(screen.getByRole('button', { name: 'Move up' }))
  await waitFor(() => expect(submitted.mock.lastCall?.[0].sections.find((section) => section.id === 'decide')?.nodeIds)
    .toEqual(['route', 'await-fixes', 'record-drift', 'bot-approve', 'needs-human-approval', 'human-approve', 'human-review']))

  const move = screen.getByRole('combobox', { name: 'Move to section' })
  expect(move).toHaveValue('decide')
  await user.selectOptions(move, 'branch')
  expect(move).toHaveValue('branch')
  expect(screen.getByRole('radio', { name: 'Your draft' })).toBeChecked()
  await waitFor(() => {
    const sections = submitted.mock.lastCall?.[0].sections
    expect(sections?.find((section) => section.id === 'decide')?.nodeIds).not.toContain('bot-approve')
    expect(sections?.find((section) => section.id === 'branch')?.nodeIds).toEqual(['base-moved', 'base-drift', 'update-branch', 'await-merge', 'bot-approve'])
  })
})

/** The selected step's outgoing route `n` (1-based) in the draft inspector (GH-62 S3 D-10). */
const route = (n: number) => within(screen.getByRole('group', { name: 'Route ' + n }))
const options = (select: HTMLElement) => within(select).getAllByRole('option').map((option) => option.getAttribute('value'))
const routesFrom = (candidate: WorkflowGraphDto | undefined, id: string) => candidate?.edges
  .filter((edge) => edge.from === id)
  .map((edge) => ({ to: edge.to, label: edge.label, maxIterations: edge.maxIterations, overflow: edge.overflow ?? null }))

test('GH62_S3_adds_relabels_rewires_and_removes_a_route_from_the_inspector', async () => {
  const submitted = validateWithMirror()
  const { queryClient } = renderWorkflow(first)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  await editStep(user, 'needs-human-approval')
  await settleQueries(queryClient)

  expect(route(1).getByRole('combobox', { name: 'Target' })).toHaveValue('bot-approve')
  expect(route(2).getByRole('combobox', { name: 'Target' })).toHaveValue('human-approve')
  expect(options(route(1).getByRole('combobox', { name: 'Label' }))).toEqual(['', 'yes', 'no'])
  expect(options(route(1).getByRole('combobox', { name: 'Target' }))).not.toContain('reviewer')

  await user.selectOptions(route(1).getByRole('combobox', { name: 'Target' }), 'human-review')
  await waitFor(() => expect(routesFrom(submitted.mock.lastCall?.[0], 'needs-human-approval')).toEqual([
    { to: 'human-review', label: 'no', maxIterations: null, overflow: null },
    { to: 'human-approve', label: 'yes', maxIterations: null, overflow: null },
  ]))
  expect(screen.getByRole('radio', { name: 'Your draft' })).toBeChecked()

  await user.selectOptions(route(1).getByRole('combobox', { name: 'Label' }), '')
  const add = within(screen.getByRole('group', { name: 'Add route' }))
  expect(add.getByRole('button', { name: 'Add route' })).toBeDisabled()
  await user.selectOptions(add.getByRole('combobox', { name: 'Target' }), 'bot-approve')
  await user.selectOptions(add.getByRole('combobox', { name: 'Label' }), 'no')
  await user.click(add.getByRole('button', { name: 'Add route' }))
  await user.click(route(1).getByRole('button', { name: 'Remove route' }))

  expect(route(2).getByRole('combobox', { name: 'Target' })).toHaveValue('bot-approve')
  await waitFor(() => expect(routesFrom(submitted.mock.lastCall?.[0], 'needs-human-approval')).toEqual([
    { to: 'human-approve', label: 'yes', maxIterations: null, overflow: null },
    { to: 'bot-approve', label: 'no', maxIterations: null, overflow: null },
  ]))
  await waitFor(() => expect(screen.getByText('valid')).toBeVisible())
})

test('a limited back edge accepts an optional overflow gate', async () => {
  const submitted = validateWithMirror()
  const { queryClient } = renderWorkflow(first)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  await editStep(user, 'record-drift')
  await settleQueries(queryClient)

  expect(route(1).getByRole('combobox', { name: 'Target' })).toHaveValue('await-fixes')
  expect(route(1).queryByRole('combobox', { name: 'Overflow gate' })).not.toBeInTheDocument()
  await user.type(route(1).getByRole('textbox', { name: 'Iteration limit' }), '3')
  const gate = route(1).getByRole('combobox', { name: 'Overflow gate' })
  expect(options(gate)).toEqual(['', 'human-approve', 'human-review'])
  await user.selectOptions(gate, 'human-review')
  await waitFor(() => expect(routesFrom(submitted.mock.lastCall?.[0], 'record-drift')).toEqual([
    { to: 'await-fixes', label: null, maxIterations: 3, overflow: 'human-review' },
  ]))
  await waitFor(() => expect(screen.getByText('valid')).toBeVisible())

  await user.selectOptions(route(1).getByRole('combobox', { name: 'Overflow gate' }), '')
  await waitFor(() => expect(screen.getByText('valid')).toBeVisible())
  expect(routesFrom(submitted.mock.lastCall?.[0], 'record-drift')).toEqual([{ to: 'await-fixes', label: null, maxIterations: 3, overflow: null }])
})

test('GH62_S3_removing_a_required_route_shows_missing_successor', async () => {
  const submitted = validateWithMirror()
  const { queryClient } = renderWorkflow(first)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  // base-drift is in the branch-maintenance section, folded by default
  await user.click(screen.getByRole('button', { name: 'Sections' }))
  await user.click(await screen.findByRole('menuitem', { name: 'Open all' }))
  await editStep(user, 'base-drift')
  await settleQueries(queryClient)

  expect(route(1).getByRole('combobox', { name: 'Label' })).toHaveValue('unaffected')
  await user.click(route(1).getByRole('button', { name: 'Remove route' }))
  await waitFor(() => expect(screen.getByText('missing-successor')).toBeVisible())
  expect(screen.getByText(/Node 'base-drift' needs a route for 'unaffected'\./)).toBeVisible()
  expect(routesFrom(submitted.mock.lastCall?.[0], 'base-drift')).toEqual([{ to: 'intake', label: 'affected', maxIterations: 10, overflow: null }])
})

// Each step re-renders the whole tab: with the Publish template in the same test it took 18.4 to 19.7 s at load 27 to 37.
test('C2110 S3 adds a Prompt step and saves its fields into the draft', async () => {
  const submitted = validateWithMirror()
  const { queryClient } = renderWorkflow(first)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  await editStep(user, 'verify')
  await settleQueries(queryClient)

  const form = within(screen.getByRole('group', { name: 'Add step' }))
  await user.selectOptions(form.getByRole('combobox', { name: 'Step' }), 'Prompt')
  const id = form.getByRole('textbox', { name: 'Step id' })
  await user.clear(id)
  await user.paste('compose-summary')
  await user.click(form.getByRole('button', { name: 'Add step' }))
  expect(screen.getByTestId('graph-node-compose-summary')).toBeInTheDocument()

  await user.type(screen.getByRole('textbox', { name: 'Prompt inputs' }), 'verify{Enter}')
  await user.click(screen.getByRole('checkbox', { name: 'Diff (base to head)' }))
  await user.type(screen.getByRole('textbox', { name: 'Timeout (seconds)' }), '45')
  await user.click(screen.getByRole('textbox', { name: 'Prompt' }))
  await user.paste('Summarise {{input.verify}} and {{context.findings}}.')
  await change(user, 'Check it for mistakes')
  // the mirror's token check names the prompt field, so the error sits on that control
  await waitFor(() => expect(screen.getByRole('textbox', { name: 'Prompt' })).toHaveAttribute('aria-invalid', 'true'))

  await user.click(screen.getByRole('checkbox', { name: 'Findings above the bar' }))
  await change(user, 'Check it for mistakes')
  await waitFor(() => expect(submitted.mock.lastCall?.[0].nodes.find((node) => node.id === 'compose-summary')).toMatchObject({
    kind: 'Prompt',
    run: null,
    params: {
      onFailure: 'continue',
      outputSchema: { summary: 'string' },
      prompt: 'Summarise {{input.verify}} and {{context.findings}}.',
      inputs: ['verify'],
      context: ['diff', 'findings'],
      timeout: 45,
    },
  }))
  await waitFor(() => expect(screen.getByRole('textbox', { name: 'Prompt' })).not.toHaveAttribute('aria-invalid', 'true'))
})

test('C2110 S3 saves the Publish template and a Prompt step as its model-written overview into the draft', async () => {
  // the pinned workflow already has the Prompt step the test above adds
  const composeSummary = {
    id: 'compose-summary', kind: 'Prompt' as const, run: null, description: null,
    params: { onFailure: 'continue', outputSchema: { summary: 'string' }, prompt: 'Summarise {{input.verify}}.', inputs: ['verify'] },
  }
  const withPrompt: WorkflowGraphDto = {
    ...graph,
    nodes: [...graph.nodes, composeSummary],
    sections: graph.sections.map((section) => section.id === 'review' ? { ...section, nodeIds: [...section.nodeIds, composeSummary.id] } : section),
  }
  server.use(http.get('/api/review-workflows/revisions/' + graph.revisionId, () => HttpResponse.json(withPrompt)))
  const submitted = validateWithMirror()
  const { queryClient } = renderWorkflow(first)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  await editStep(user, 'publish')

  await user.click(screen.getByRole('switch', { name: 'Declare Publish inputs' }))
  await user.selectOptions(screen.getByRole('combobox', { name: 'Model-written overview' }), 'compose-summary')
  await user.click(screen.getByRole('textbox', { name: 'Summary template' }))
  await user.paste('{{defaultBody}}\n\n{{composedText}}')
  await change(user, 'Check it for mistakes')
  await waitFor(() => expect(submitted.mock.lastCall?.[0].nodes.find((node) => node.id === 'publish')?.params).toMatchObject({
    inputs: ['compose-summary'],
    summaryTemplate: '{{defaultBody}}\n\n{{composedText}}',
  }))
  expect(withPrompt.nodes.find((node) => node.id === 'publish')?.params).not.toHaveProperty('summaryTemplate')
})

test('every section that ran, the shown iteration and the selected step offer a zip of their executions', async () => {
  const user = userEvent.setup()
  renderWorkflow(first)
  const iteration = Math.max(...first.nodes.map((node) => node.iteration))

  await user.click(await screen.findByRole('button', { name: 'Download section Intake (6 steps)' }))
  expect(await screen.findByRole('link', { name: 'Download zip' })).toHaveAttribute('href',
    `/api/review-runs/${first.id}/artifacts.zip?node=intake&node=delta&node=categorise&node=select&node=group&node=packs`)
  await user.keyboard('{Escape}')

  await user.click(screen.getByTestId('review-workflow-download-iteration'))
  expect(await screen.findByRole('link', { name: 'Download zip' }))
    .toHaveAttribute('href', `/api/review-runs/${first.id}/artifacts.zip?iteration=${iteration}`)
  await user.keyboard('{Escape}')

  await user.click(screen.getByRole('button', { name: 'Select categorise' }))
  await user.click(await screen.findByTestId('review-node-download'))
  expect(await screen.findByRole('link', { name: 'Download zip' }))
    .toHaveAttribute('href', `/api/review-runs/${first.id}/artifacts.zip?node=categorise`)
})

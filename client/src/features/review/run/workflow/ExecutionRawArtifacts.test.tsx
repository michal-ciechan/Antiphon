import { MantineProvider } from '@mantine/core'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { render, screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterAll, afterEach, describe, expect, it, vi } from 'vitest'
import type { ExecutionArtifactPart, ExecutionArtifactsDto, NodeExecutionDto, WorkflowNodeDto } from '../../../../api/reviewEngine'
import { fakeReviewApi, forceReviewApiMode } from '../../reviewApi'
import { NodeSidePanel } from './NodeSidePanel'

const reviewer: WorkflowNodeDto = { id: 'review', kind: 'Agent', run: 'Review', description: 'Review each group.', params: {} }
const categorise: WorkflowNodeDto = { id: 'categorise', kind: 'Decision', run: 'Categorise', description: 'Categorise the change.', params: {} }

function execution(def: WorkflowNodeDto, overrides: Partial<NodeExecutionDto> = {}): NodeExecutionDto {
  return {
    id: `${def.id}-execution`,
    nodeId: def.id,
    iteration: 1,
    kind: def.kind,
    status: 'Succeeded',
    itemKey: null,
    outcome: null,
    provider: null,
    model: null,
    transport: null,
    inputTokens: 0,
    outputTokens: 0,
    costUsd: 0,
    startedAt: null,
    completedAt: null,
    summary: null,
    ...overrides,
  }
}

function renderPanel(def: WorkflowNodeDto, e: NodeExecutionDto) {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(
    <QueryClientProvider client={queryClient}>
      <MantineProvider forceColorScheme="dark">
        <NodeSidePanel def={def} runId="run-1" execs={[e]} iteration={1} now={0} policyPending={false} policyUnavailable={false} />
      </MantineProvider>
    </QueryClientProvider>,
  )
}

describe('Execution raw input and output (GH-61)', () => {
  const original = { list: fakeReviewApi.listExecutionArtifacts, page: fakeReviewApi.getExecutionArtifactPage }
  const list = vi.fn(async (_runId: string, executionId: string): Promise<ExecutionArtifactsDto> => ({
    executionId,
    kind: 'Agent',
    items: [
      { part: 'pack', attempt: null, taskId: null, available: true, reason: null },
      { part: 'input', attempt: 1, taskId: 'task-1', available: true, reason: null },
      { part: 'output', attempt: 1, taskId: 'task-1', available: true, reason: null },
    ],
  }))
  const page = vi.fn(async (_runId: string, _executionId: string, part: ExecutionArtifactPart) => ({
    text: part === 'input' ? 'the reviewer brief' : part === 'output' ? 'the reviewer answer' : 'the context pack',
    nextOffset: null,
  }))
  forceReviewApiMode('fake')
  fakeReviewApi.listExecutionArtifacts = list
  fakeReviewApi.getExecutionArtifactPage = page
  afterEach(() => {
    list.mockClear()
    page.mockClear()
  })
  afterAll(() => {
    fakeReviewApi.listExecutionArtifacts = original.list
    fakeReviewApi.getExecutionArtifactPage = original.page
    forceReviewApiMode(null)
  })

  it('opens the raw input and output of a reviewer execution', async () => {
    renderPanel(reviewer, execution(reviewer, { itemKey: 'security', transport: 'Seat' }))

    expect(screen.queryByRole('button', { name: 'Show raw input and output' })).toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Show raw input and output' }))
    await userEvent.click(await screen.findByRole('tab', { name: 'Raw parts' }))
    expect(list).toHaveBeenCalledWith('run-1', 'review-execution')
    await userEvent.click(await screen.findByRole('button', { name: 'Open input, attempt 1' }))
    const raw = await screen.findByRole('region', { name: 'input, attempt 1' })
    expect(within(raw).getByText('the reviewer brief')).toBeInTheDocument()
    expect(page).toHaveBeenLastCalledWith('run-1', 'review-execution', 'input', 1, 0)
    await userEvent.click(screen.getByRole('button', { name: 'Open output, attempt 1' }))
    const answer = await screen.findByRole('region', { name: 'output, attempt 1' })
    expect(within(answer).getByText('the reviewer answer')).toBeInTheDocument()
    expect(page).toHaveBeenLastCalledWith('run-1', 'review-execution', 'output', 1, 0)
  })

  it('opens a partial transcript for a running one-shot reviewer attempt', async () => {
    const snapshot = '{"type":"antiphon_transcript_snapshot","status":"partial","eventOffset":1}'
    list.mockResolvedValueOnce({
      executionId: 'review-execution',
      kind: 'Agent',
      items: [{ part: 'transcript', attempt: 2, taskId: null, available: true, reason: null }],
    })
    page.mockResolvedValueOnce({ text: snapshot, nextOffset: null })
    renderPanel(reviewer, execution(reviewer, { status: 'Running', transport: 'OneShot' }))

    await userEvent.click(screen.getByRole('button', { name: 'Show raw input and output' }))
    await userEvent.click(await screen.findByRole('tab', { name: 'Raw parts' }))
    await userEvent.click(await screen.findByRole('button', { name: 'Open transcript, attempt 2' }))
    const transcript = await screen.findByRole('region', { name: 'transcript, attempt 2' })
    expect(within(transcript).getByText(snapshot)).toBeInTheDocument()
    expect(page).toHaveBeenLastCalledWith('run-1', 'review-execution', 'transcript', 2, 0)
  })

  it('opens a retained task range as an event timeline', async () => {
    const transcript = {
      part: 'transcript-range-test' as const, attempt: 1, taskId: 'task-1', status: 'partial',
      capturedAt: '2026-12-03T12:00:00Z', nativeConversationId: null, truncated: false,
    }
    const index = vi.spyOn(fakeReviewApi, 'listExecutionTranscripts').mockResolvedValue([transcript])
    const events = vi.spyOn(fakeReviewApi, 'getExecutionTranscriptEvents').mockResolvedValue({
      events: ['{"type":"response_item","payload":{"type":"function_call"}}'], nextOffset: null,
    })
    try {
      renderPanel(reviewer, execution(reviewer, { status: 'Running', itemKey: 'security', transport: 'Seat' }))
      await userEvent.click(screen.getByRole('button', { name: 'Show raw input and output' }))
      await userEvent.click(await screen.findByRole('tab', { name: 'Raw parts' }))
      await userEvent.click(screen.getByRole('button', { name: 'Show transcript timeline' }))
      await userEvent.click(await screen.findByRole('button', { name: 'Native transcript 1' }))
      expect(await screen.findByText('response_item · function_call')).toBeInTheDocument()
      expect(events).toHaveBeenCalledWith('run-1', 'review-execution', transcript, 0)
    } finally {
      index.mockRestore()
      events.mockRestore()
    }
  })

  it('opens retained decision input', async () => {
    list.mockResolvedValueOnce({
      executionId: 'categorise-execution',
      kind: 'Decision',
      items: [{ part: 'input', attempt: 1, taskId: null, available: true, reason: null }],
    })
    page.mockResolvedValueOnce({ text: 'the decision request', nextOffset: null })
    renderPanel(categorise, execution(categorise, { summary: 'feature' }))

    await userEvent.click(screen.getByRole('button', { name: 'Show raw input and output' }))
    await userEvent.click(await screen.findByRole('tab', { name: 'Raw parts' }))
    await userEvent.click(await screen.findByRole('button', { name: 'Open input, attempt 1' }))
    expect(await screen.findByText('the decision request')).toBeInTheDocument()
    expect(page).toHaveBeenLastCalledWith('run-1', 'categorise-execution', 'input', 1, 0)
  })
})

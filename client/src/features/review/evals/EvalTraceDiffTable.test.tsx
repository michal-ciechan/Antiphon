import { describe, expect, it } from 'vitest'
import type { ReviewTraceDiffNodeDto, ReviewTraceDiffSideDto, ReviewTraceRunDiffDto } from '../../../api/reviewEvals'
import { renderWithProviders, screen, within } from '../../../test/utils'
import { EvalTraceDiffTable } from './EvalTraceDiffTable'

function side(overrides: Partial<ReviewTraceDiffSideDto> = {}): ReviewTraceDiffSideDto {
  return {
    executionId: 'e1',
    spanId: '0123456789abcdef',
    status: 'Succeeded',
    outcome: null,
    provider: 'claude',
    model: 'claude-sonnet',
    inputTokens: 1000,
    outputTokens: 200,
    costUsd: 0.5,
    durationMs: 20_000,
    executions: 1,
    ...overrides,
  }
}

function row(overrides: Partial<ReviewTraceDiffNodeDto>): ReviewTraceDiffNodeDto {
  return {
    iteration: 1,
    nodeId: 'reviewer',
    itemKey: null,
    kind: 'Agent',
    change: 'Same',
    changed: [],
    run: side(),
    baseline: side(),
    inputTokensDelta: 0,
    outputTokensDelta: 0,
    costUsdDelta: 0,
    durationMsDelta: 0,
    ...overrides,
  }
}

const diff: ReviewTraceRunDiffDto = {
  runId: 'r1',
  baselineRunId: 'b1',
  nodes: [
    row({ nodeId: 'intake', kind: 'Code' }),
    row({
      itemKey: 'security',
      change: 'Changed',
      changed: ['model', 'costUsd'],
      run: side({ model: 'claude-opus', costUsd: 0.75 }),
      costUsdDelta: 0.25,
    }),
    row({ itemKey: 'perf', change: 'RunOnly', baseline: null, inputTokensDelta: null, outputTokensDelta: null, costUsdDelta: null, durationMsDelta: null }),
    row({ itemKey: 'style', change: 'BaselineOnly', run: null, inputTokensDelta: null, outputTokensDelta: null, costUsdDelta: null, durationMsDelta: null }),
  ],
  same: 1,
  changed: 1,
  runOnly: 1,
  baselineOnly: 1,
  inputTokensDelta: 0,
  outputTokensDelta: 0,
  costUsdDelta: 0.25,
}

function rowFor(label: string): HTMLElement {
  return screen.getByText(label).closest('tr') as HTMLElement
}

// GitHub #130: an eval case's run against its baseline run, node by node.
describe('EvalTraceDiffTable', () => {
  it('highlights only the changed cells and shows baseline → run with the delta', () => {
    renderWithProviders(<EvalTraceDiffTable diff={diff} />)
    const changed = rowFor('reviewer security')
    expect(changed).toHaveAttribute('data-change', 'Changed')

    const highlighted = changed.querySelectorAll('td[data-changed="true"]')
    expect(highlighted).toHaveLength(2) // Model and Cost
    expect(highlighted[0]).toHaveTextContent('claude / claude-sonnet → claude / claude-opus')
    expect(highlighted[1]).toHaveTextContent('50¢ → 75¢ (+25¢)')

    const same = rowFor('intake')
    expect(same.querySelectorAll('td[data-changed="true"]')).toHaveLength(0)
  })

  it('marks the nodes that ran in only one of the two runs', () => {
    renderWithProviders(<EvalTraceDiffTable diff={diff} />)
    const runOnly = rowFor('reviewer perf')
    expect(runOnly).toHaveAttribute('data-change', 'RunOnly')
    expect(within(runOnly).getByText('only in run')).toBeInTheDocument()

    const baselineOnly = rowFor('reviewer style')
    expect(baselineOnly).toHaveAttribute('data-change', 'BaselineOnly')
    expect(within(baselineOnly).getByText('only in baseline')).toBeInTheDocument()
    expect(screen.getByText(/1 changed · 1 only in run · 1 only in baseline · 1 same/)).toBeInTheDocument()
  })

  it('can hide the unchanged nodes', () => {
    renderWithProviders(<EvalTraceDiffTable diff={diff} showSame={false} />)
    expect(screen.queryByText('intake')).not.toBeInTheDocument()
    expect(screen.getByText('reviewer security')).toBeInTheDocument()
  })
})

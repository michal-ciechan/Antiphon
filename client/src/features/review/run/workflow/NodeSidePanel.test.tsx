import { MantineProvider } from '@mantine/core'
import { render, screen, within } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import type { NodeExecutionDto, WorkflowNodeDto } from '../../../../api/reviewEngine'
import { NodeSidePanel } from './NodeSidePanel'

const def: WorkflowNodeDto = { id: 'categorise', kind: 'Decision', run: 'Categorise', description: 'Categorise the change.', params: {} }

function execution(overrides: Partial<NodeExecutionDto> = {}): NodeExecutionDto {
  return {
    id: 'execution-1',
    nodeId: def.id,
    iteration: 1,
    kind: def.kind,
    status: 'Succeeded',
    itemKey: null,
    outcome: 'bugfix',
    provider: null,
    model: null,
    transport: null,
    inputTokens: 0,
    outputTokens: 0,
    costUsd: 0,
    startedAt: null,
    completedAt: null,
    summary: 'categorised',
    ...overrides,
  }
}

function renderPanel(...execs: NodeExecutionDto[]) {
  return render(
    <MantineProvider forceColorScheme="dark">
      <NodeSidePanel def={def} execs={execs} iteration={1} now={0} policyPending={false} policyUnavailable={false} />
    </MantineProvider>,
  )
}

describe('NodeSidePanel decision fields (GH-61)', () => {
  it('renders the change kind, six scores, categories and selected checks of a decision execution', () => {
    renderPanel(
      execution({
        decision: {
          changeKind: 'bugfix',
          scores: { reach: 2, externalContract: 4, data: 1, rollbackAtRelease: 3, reversalAfterMonths: 5, exposure: 2 },
          categories: ['bugfix', 'external-contract'],
          selectedChecks: null,
        },
      }),
      execution({
        id: 'execution-2',
        iteration: 2,
        summary: null,
        decision: { changeKind: null, scores: null, categories: null, selectedChecks: [{ id: 'sec-01', title: 'Validate input' }, { id: 'perf-02', title: null }] },
      }),
    )

    const [categorised, selected] = screen.getAllByRole('group', { name: 'Decision fields' })
    expect(within(categorised).getByText('bugfix', { selector: '[data-field="change-kind"]' })).toBeTruthy()
    const scores = within(categorised).getByRole('table', { name: 'Scores' })
    const cells = within(scores).getAllByRole('row').map((row) => row.textContent)
    expect(cells).toEqual(['Reach2', 'External contract4', 'Data1', 'Rollback at release3', 'Reversal after months5', 'Exposure2'])
    expect(within(within(categorised).getByRole('list', { name: 'Categories' })).getAllByRole('listitem').map((li) => li.textContent))
      .toEqual(['bugfix', 'external-contract'])
    expect(within(categorised).queryByRole('list', { name: 'Selected checks' })).toBeNull()

    expect(within(selected).queryByRole('table', { name: 'Scores' })).toBeNull()
    expect(within(within(selected).getByRole('list', { name: 'Selected checks' })).getAllByRole('listitem').map((li) => li.textContent))
      .toEqual(['sec-01 · Validate input', 'perf-02'])
  })

  it('renders nothing extra for executions without decision fields', () => {
    renderPanel(
      execution({ decision: null }),
      execution({ id: 'legacy', iteration: 2, summary: 'legacy summary' }),
      execution({ id: 'empty', iteration: 3, summary: null, decision: { changeKind: null, scores: null, categories: [], selectedChecks: [] } }),
    )

    expect(screen.queryAllByRole('group', { name: 'Decision fields' })).toHaveLength(0)
    expect(screen.queryByRole('table', { name: 'Scores' })).toBeNull()
    expect(screen.getByText('legacy summary')).toBeTruthy()
  })
})

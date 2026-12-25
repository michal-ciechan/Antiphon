import { describe, expect, it, vi } from 'vitest'
import type { ReviewEvalSummaryDto } from '../../../api/reviewEvals'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { renderWithProviders, screen, userEvent, within } from '../../../test/utils'
import { EvalCell } from '../runs/RunsTable'
import { EvalListTable } from './ReviewEvalsPage'

function summary(overrides: Partial<ReviewEvalSummaryDto>): ReviewEvalSummaryDto {
  return {
    evalId: 'aaaaaaaaaaaa', suite: 'core', variant: 'cheap', imported: false, source: null, startedAt: '2026-12-06T12:00:00Z', status: 'done',
    runs: 4, runsDone: 4, repeats: 2, costUsd: 0.42, passed: 1, failed: 1, recall: 0.5, noise: 3, ...overrides,
  }
}

describe('EvalListTable (GitHub #165)', () => {
  it('lists each eval with its suite, variant, status, cases done, cost and headline score', () => {
    renderWithProviders(
      <EvalListTable
        evals={[summary({}), summary({ evalId: 'bbbbbbbbbbbb', variant: 'engine-9', imported: true, source: 'replay engine 9', status: 'imported', runs: 1, runsDone: 1, repeats: 1, passed: null })]}
        selected={[]}
        onToggle={() => {}}
      />,
    )
    const [local, imported] = screen.getAllByTestId('eval-row')
    expect(within(local).getByRole('link', { name: 'aaaaaaaaaaaa' })).toHaveAttribute('href', '/reviews/evals/aaaaaaaaaaaa')
    expect(within(local).getByText('4/4 (×2)')).toBeInTheDocument()
    expect(within(local).getByText('1 passed · 1 failed · recall 50%')).toBeInTheDocument()
    expect(within(local).getByRole('link', { name: 'runs' })).toHaveAttribute('href', '/reviews?eval=aaaaaaaaaaaa')
    expect(within(imported).getByText('imported')).toBeInTheDocument()
    expect(within(imported).getByText('from replay engine 9')).toBeInTheDocument()
    expect(within(imported).queryByRole('link', { name: 'runs' })).not.toBeInTheDocument()
  })

  it('says how many cases changed since an eval ran (GitHub #206)', () => {
    renderWithProviders(
      <EvalListTable evals={[summary({ casesChanged: 2 }), summary({ evalId: 'bbbbbbbbbbbb', casesChanged: 0 })]} selected={[]} onToggle={() => {}} />,
    )
    const [changed, steady] = screen.getAllByTestId('eval-row')
    expect(within(changed).getByTestId('eval-row-cases-changed')).toHaveTextContent('2 cases changed since')
    expect(within(steady).queryByTestId('eval-row-cases-changed')).not.toBeInTheDocument()
  })

  it('picks evals for the comparison', async () => {
    const onToggle = vi.fn()
    renderWithProviders(<EvalListTable evals={[summary({})]} selected={[]} onToggle={onToggle} />)
    await userEvent.click(screen.getByRole('checkbox', { name: 'Compare aaaaaaaaaaaa' }))
    expect(onToggle).toHaveBeenCalledWith('aaaaaaaaaaaa')
  })
})

describe('EvalCell (GitHub #165)', () => {
  it("shows a case run's suite, case, variant and repeat, linking to its eval", () => {
    const run = { eval: { evalId: 'aaaaaaaaaaaa', suite: 'core', case: 'lease', variant: 'cheap', repeat: 2 } } as ReviewRunSummaryDto
    renderWithProviders(<EvalCell run={run} />)
    expect(screen.getByRole('link', { name: 'core/lease' })).toHaveAttribute('href', '/reviews/evals/aaaaaaaaaaaa')
    expect(screen.getByText('cheap · #2')).toBeInTheDocument()
  })
})

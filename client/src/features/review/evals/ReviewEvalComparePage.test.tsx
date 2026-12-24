import { describe, expect, it } from 'vitest'
import type { ReviewEvalComparisonDto, ReviewEvalStatDto, ReviewTraceDiffSideDto, ReviewTraceMultiDiffDto } from '../../../api/reviewEvals'
import { renderWithProviders, screen, userEvent, within } from '../../../test/utils'
import { EvalComparisonTable } from './ReviewEvalComparePage'
import { EvalTraceMultiDiffTable } from './EvalTraceMultiDiffTable'
import { fmtStat } from './evalFormat'
import { REPLY_COMPARISON } from './evalsSeed'
import { SuggestionContext } from '../../../shared/suggestions'

const stat = (mean: number | null, min: number | null = mean, max: number | null = mean, n = mean == null ? 0 : 1): ReviewEvalStatDto => ({ mean, min, max, n })

const comparison: ReviewEvalComparisonDto = {
  suite: 'core',
  columns: [
    {
      evalId: 'aaaaaaaaaaaa', label: 'cheap', variant: 'cheap', imported: false, source: null, runs: 2, repeats: 2, passed: 1, scored: 2,
      recall: stat(0.5, 0, 1, 2), mustNotPostFailures: stat(0.5, 0, 1, 2), noise: stat(1, 0, 2, 2), costUsd: stat(0.2, 0.1, 0.3, 2),
    },
    {
      evalId: 'bbbbbbbbbbbb', label: 'import engine 9', variant: null, imported: true, source: 'engine 9', runs: 1, repeats: 1, passed: 1, scored: 1,
      recall: stat(1), mustNotPostFailures: stat(0), noise: stat(0), costUsd: stat(0.5),
    },
  ],
  cases: [
    {
      case: 'lease',
      cells: [
        {
          evalId: 'aaaaaaaaaaaa', passed: 1, recall: stat(0.5, 0, 1, 2), mustNotPostFailures: stat(0.5, 0, 1, 2), noise: stat(1, 0, 2, 2), costUsd: stat(0.2, 0.1, 0.3, 2),
          runs: [
            { runId: 'r1', repeat: 1, state: 'scored', passed: true, recall: 1, mustNotPostFailures: 0, noise: 0, costUsd: 0.1 },
            { runId: 'r2', repeat: 2, state: 'scored', passed: false, recall: 0, mustNotPostFailures: 1, noise: 2, costUsd: 0.3 },
          ],
        },
        {
          evalId: 'bbbbbbbbbbbb', passed: 1, recall: stat(1), mustNotPostFailures: stat(0), noise: stat(0), costUsd: stat(0.5),
          runs: [{ runId: 'x1', repeat: 1, state: 'scored', passed: true, recall: 1, mustNotPostFailures: 0, noise: 0, costUsd: 0.5 }],
        },
      ],
      expectations: [
        {
          expectation: 'must find src/Lease.cs',
          outcomes: [
            {
              evalId: 'aaaaaaaaaaaa', passed: 1, total: 2,
              hits: [
                { runId: 'r1', repeat: 1, passed: true, detail: 'F1 major at src/Lease.cs:12', findingKey: 'F1' },
                { runId: 'r2', repeat: 2, passed: false, detail: 'no finding in that file', findingKey: null },
              ],
            },
            { evalId: 'bbbbbbbbbbbb', passed: 1, total: 1, hits: [{ runId: 'x1', repeat: 1, passed: true, detail: 'F4 major', findingKey: 'F4' }] },
          ],
        },
      ],
    },
  ],
}

describe('EvalComparisonTable (GitHub #165)', () => {
  it('formats a measure as the mean with the range when repeats differ', () => {
    expect(fmtStat(stat(0.5, 0, 1, 2), (v) => `${Math.round(v * 100)}%`)).toBe('50% (0%–100%)')
    expect(fmtStat(stat(1), (v) => `${v}`)).toBe('1')
    expect(fmtStat(stat(null), (v) => `${v}`)).toBe('—')
  })

  it('puts the variants in columns and each case in a row, with recall, must-not-post failures, noise and cost', () => {
    renderWithProviders(<EvalComparisonTable comparison={comparison} />)
    expect(screen.getByText('cheap')).toBeInTheDocument()
    expect(screen.getByText('import engine 9')).toBeInTheDocument()
    expect(screen.getByText('imported')).toBeInTheDocument()
    const row = screen.getAllByTestId('comparison-case-row')[0]
    expect(within(row).getByText('recall 50% (0%–100%)')).toBeInTheDocument()
    expect(within(row).getByText('must-not-post ✗ 0.5 (0–1)')).toBeInTheDocument()
    expect(within(row).getByText('1/2 passed')).toBeInTheDocument()
  })

  it('shows the CLI-vs-API A/B measures per variant: findings, missed must-finds and latency (GitHub #173)', () => {
    const ab: ReviewEvalComparisonDto = {
      ...comparison,
      columns: [
        { ...comparison.columns[0], label: 'cli', findings: stat(3), missedMustFinds: stat(0), latencySeconds: stat(240) },
        { ...comparison.columns[1], label: 'api', findings: stat(2, 1, 3, 2), missedMustFinds: stat(1), latencySeconds: stat(45) },
      ],
    }
    renderWithProviders(<EvalComparisonTable comparison={ab} />)
    const suite = screen.getByTestId('comparison-suite-row')
    const lines = within(suite).getAllByTestId('comparison-ab').map((e) => e.textContent)
    expect(lines).toEqual(['findings 3 · missed 0 · latency 4.0m', 'findings 2 (1–3) · missed 1 · latency 45s'])
  })

  it('shows each variant reviewer calls: turns, tool-loop calls and the uncached / written / read / output split (GitHub #173 follow-up)', () => {
    const reviewers = (calls: number, turns: number, toolLoop: number, uncached: number, written: number, read: number, out: number, cost: number) => ({
      calls: stat(calls), turns: stat(turns), toolCalls: stat(0), toolLoopCalls: stat(toolLoop), uncachedInputTokens: stat(uncached),
      cacheWriteTokens: stat(written), cacheReadTokens: stat(read), outputTokens: stat(out), costUsd: stat(cost),
    })
    const ab: ReviewEvalComparisonDto = {
      ...comparison,
      columns: [
        { ...comparison.columns[0], label: 'api single shot', reviewers: reviewers(3, 3, 0, 1200, 40000, 80000, 5000, 0.42) },
        { ...comparison.columns[1], label: 'api plan', reviewers: reviewers(3, 9, 2, 1500, 52000, 120000, 6100, 0.9) },
      ],
    }
    renderWithProviders(<EvalComparisonTable comparison={ab} />)
    const lines = screen.getAllByTestId('comparison-reviewers').map((e) => e.textContent)
    expect(lines).toEqual([
      'reviewers 3 · turns 3 · tool loop 0 · in 1.2k uncached, 40.0k written, 80.0k read · out 5.0k · 42¢',
      'reviewers 3 · turns 9 · tool loop 2 · in 1.5k uncached, 52.0k written, 120.0k read · out 6.1k · 90¢',
    ])
  })

  it('opens a case to each expectation with every run, the finding it matched and its transcript, but no links into an import', async () => {
    renderWithProviders(<EvalComparisonTable comparison={comparison} />)
    expect(screen.queryByTestId('comparison-expectation-row')).not.toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Expectations of lease' }))
    const expectation = screen.getByTestId('comparison-expectation-row')
    expect(within(expectation).getByText('must find src/Lease.cs')).toBeInTheDocument()
    expect(within(expectation).getByRole('link', { name: 'F1' })).toHaveAttribute('href', '/reviews/r1?finding=F1')
    expect(within(expectation).getAllByRole('link', { name: 'transcript' })[0]).toHaveAttribute('href', '/reviews/r1?tab=trace')
    expect(within(expectation).queryByRole('link', { name: 'F4' })).not.toBeInTheDocument()
    expect(within(expectation).getByText('F4')).toBeInTheDocument()
  })
})

function side(model: string, overrides: Partial<ReviewTraceDiffSideDto> = {}): ReviewTraceDiffSideDto {
  return {
    executionId: 'e', spanId: '0123456789abcdef', status: 'Succeeded', outcome: null, provider: 'claude', model,
    inputTokens: 1000, outputTokens: 100, costUsd: 0.5, durationMs: 1000, executions: 1, ...overrides,
  }
}

describe('EvalTraceMultiDiffTable (GitHub #165)', () => {
  const diff: ReviewTraceMultiDiffDto = {
    runIds: ['r1', 'r2', null],
    nodes: [
      { iteration: 1, nodeId: 'categorise', itemKey: null, kind: 'Decision', changed: [], sides: [side('haiku'), side('haiku'), null] },
      { iteration: 1, nodeId: 'review', itemKey: 'security', kind: 'Agent', changed: ['missing', 'model'], sides: [side('opus'), null, null] },
    ],
    same: 1,
    changed: 1,
    inputTokens: [2000, 1000, 0],
    outputTokens: [200, 100, 0],
    costUsd: [1, 0.5, 0],
  }

  it('shows one column per eval and marks the rows that differ', () => {
    renderWithProviders(<EvalTraceMultiDiffTable diff={diff} labels={['cheap', 'deep', 'import']} />)
    expect(screen.getByRole('columnheader', { name: 'deep' })).toBeInTheDocument()
    const differs = screen.getByText('review security').closest('tr') as HTMLElement
    expect(differs).toHaveAttribute('data-differs', 'true')
    expect(within(differs).getByText('missing, model')).toBeInTheDocument()
    expect(within(differs).getAllByText('—')).toHaveLength(2)
  })

  it('can hide the nodes every run agrees on', () => {
    renderWithProviders(<EvalTraceMultiDiffTable diff={diff} labels={['cheap', 'deep', 'import']} showSame={false} />)
    expect(screen.queryByText('categorise')).not.toBeInTheDocument()
    expect(screen.getByText('review security')).toBeInTheDocument()
  })
})

describe('reply cases (GitHub #387)', () => {
  const show = (on: string[]) => renderWithProviders(
    <SuggestionContext.Provider value={new Set(on)}><EvalComparisonTable comparison={REPLY_COMPARISON} /></SuggestionContext.Provider>)

  it('shows right answers, wrong closes, calibration and each mix-up per wording, without the measures of a review', () => {
    show(['evals-reply-intent'])
    const [baseline, worded] = within(screen.getByTestId('comparison-suite-row')).getAllByTestId('comparison-replies')
    expect(baseline).toHaveTextContent('replies 71% (66%–76%) right of 14')
    expect(baseline).toHaveTextContent('closes wrongly 2 (1–3) of 11')
    expect(baseline).toHaveTextContent('will_fix read as fixed ×5')
    expect(worded).toHaveTextContent('closes wrongly 0 of 11')
    expect(worded).not.toHaveTextContent('read as fixed')
    expect(screen.queryByText(/must-not-post/)).not.toBeInTheDocument()
  })

  it('stays as it was while the suggestion is off', () => {
    show([])
    expect(screen.queryByTestId('comparison-replies')).not.toBeInTheDocument()
    expect(screen.getAllByText(/must-not-post/).length).toBeGreaterThan(0)
  })
})

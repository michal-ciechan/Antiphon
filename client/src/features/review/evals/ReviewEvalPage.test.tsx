import { expect, test } from 'vitest'
import type { ReviewEvalCaseScoreDto, ReviewEvalScoreDto } from '../../../api/reviewEvals'
import { renderWithProviders, screen } from '../../../test/utils'
import { CaseScore, EvalSummary } from './ReviewEvalPage'

function caseScore(latencySeconds: number | null): ReviewEvalCaseScoreDto {
  return {
    case: 'bound',
    runId: 'run-1',
    state: 'scored',
    checks: [{ expectation: 'latency at most 30s', passed: false, detail: '45s' }],
    recall: null,
    noise: 0,
    costUsd: 0.12,
    savedUsd: 0,
    latencySeconds,
    passed: false,
  }
}

function summary(skipped: number): ReviewEvalScoreDto {
  return {
    evalId: 'eval123456789',
    suite: 'core',
    cases: [],
    passed: 0,
    failed: 0,
    pending: 0,
    skipped,
    recall: null,
    noise: 0,
    costUsd: 0,
    savedUsd: 0,
    baselineEvalId: null,
    diff: null,
  }
}

test('a recorded latency is shown on the case line', () => {
  const view = renderWithProviders(<CaseScore score={caseScore(45)} diff={undefined} />)
  expect(screen.getByTestId('eval-case-latency')).toHaveTextContent('latency 45s')
  view.unmount()
  renderWithProviders(<CaseScore score={caseScore(null)} diff={undefined} />)
  expect(screen.queryByTestId('eval-case-latency')).not.toBeInTheDocument()
})

test('a skipped tally appears only when cases were skipped', () => {
  const view = renderWithProviders(<EvalSummary score={summary(2)} />)
  expect(screen.getByTestId('eval-skipped-tally')).toHaveTextContent('2 skipped')
  view.unmount()
  renderWithProviders(<EvalSummary score={summary(0)} />)
  expect(screen.queryByTestId('eval-skipped-tally')).not.toBeInTheDocument()
})

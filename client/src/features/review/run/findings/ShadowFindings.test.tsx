import { expect, test } from 'vitest'
import { renderWithProviders, screen, userEvent } from '../../../../test/utils'
import { ShadowFindings } from './ShadowFindings'

const runId = '7f1c9a52-2100-4c3e-9d1a-2b3c4d5e6f70'

test('GH210_shadow_findings_show_apart_with_their_check_rows_and_never_counted_note', async () => {
  renderWithProviders(
    <ShadowFindings
      run={{
        id: runId,
        shadowFindings: [
          {
            iteration: 1, group: 'shadow-concurrency', checkId: 'LEARN-0001', severity: 'major', confidence: 0.9, filePath: 'src/Lease.cs',
            line: 13, inDiff: true, anchor: 'finally { _lock.Release(); }', title: 'The lock is released before the flush completes',
            body: 'The release runs while the flush is pending.', suggestion: null, note: null,
          },
        ],
        shadowChecks: [{ iteration: 1, group: 'shadow-concurrency', checkId: 'LEARN-0001', status: 'finding', detail: null }],
      }}
    />,
  )
  expect(screen.getByTestId('review-shadow-summary')).toHaveTextContent('1 finding from 1 shadow check · never posted, never counted toward approval or gates')
  await userEvent.click(screen.getByText('Shadow checks'))
  expect(screen.getByTestId('review-shadow-finding')).toHaveTextContent('src/Lease.cs:13 · iteration 1 · shadow-concurrency · major · reviewer 0.90')
  expect(screen.getByTestId('review-shadow-checks')).toHaveTextContent('LEARN-0001: finding (iteration 1)')
})

test('GH210_no_shadow_review_renders_nothing', () => {
  renderWithProviders(<ShadowFindings run={{ id: runId, shadowFindings: [], shadowChecks: [] }} />)
  expect(screen.queryByTestId('review-shadow-findings')).toBeNull()
})

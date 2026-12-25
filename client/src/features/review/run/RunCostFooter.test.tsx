import { describe, expect, it } from 'vitest'
import { renderWithProviders, screen, within } from '../../../test/utils'
import { createSeed } from '../fake/seed'
import { RunCostFooter } from './RunHeaderFacts'

/** GitHub #233: the run page shows the cost footer as the PR bodies lay it out: a headline, then a collapsed bullet per round. */

const now = Date.parse('2026-12-12T12:00:00Z')
const run = createSeed(now).runs[0]

describe('RunCostFooter', () => {
  it('shows the headline and the rounds, newest first, with the totals in a collapsed block', () => {
    renderWithProviders(
      <RunCostFooter
        run={{
          ...run,
          costFooter: {
            headline: 'Cost: &#36;1.10 (&#36;0.90 actual, &#36;0.20 estimated) · 3 rounds · 4 model calls · work 2m40s',
            rounds: [
              'Round 3 · &#36;0.10 · 1 model call · work 50s',
              'Round 2 · &#36;0.20 · 1 model call · prefix hit: security 15.1k/15.1k · work 50s',
              `Round 1 · &#36;0.80 · 2 model calls · work 1m00s\n  - design took 25 turns and 30 tool calls · [transcript](</reviews/${run.id}/executions/e1/transcript>)`,
            ],
            earlierRounds: null,
            totals: 'Run totals · &#36;0.90 actual · &#36;0.20 estimated · 4 model calls · models: claude&#45;x · 3h00m since start',
          },
        }}
      />,
    )

    const footer = screen.getByTestId('review-run-cost-footer')
    expect(within(footer).getByText(/^Cost: \$1\.10 \(\$0\.90 actual, \$0\.20 estimated\) · 3 rounds/)).toBeInTheDocument()
    const details = screen.getByTestId('review-run-cost-details')
    expect(details.tagName).toBe('DETAILS')
    expect(details.hasAttribute('open')).toBe(false)
    expect(within(details).getByText('Cost and cache details').tagName).toBe('SUMMARY')
    const items = Array.from(details.querySelectorAll(':scope > ul > li')).map((li) => li.firstChild?.textContent)
    expect(items).toEqual([
      'Round 3 · $0.10 · 1 model call · work 50s',
      'Round 2 · $0.20 · 1 model call · prefix hit: security 15.1k/15.1k · work 50s',
      'Round 1 · $0.80 · 2 model calls · work 1m00s',
      'Run totals · $0.90 actual · $0.20 estimated · 4 model calls · models: claude-x · 3h00m since start',
    ])
    expect(within(details).getByRole('link', { name: 'transcript' }).getAttribute('href')).toBe(`/reviews/${run.id}/executions/e1/transcript`)
  })

  it('shows nothing for a run without one', () => {
    renderWithProviders(<RunCostFooter run={{ ...run, costFooter: null }} />)

    expect(screen.queryByTestId('review-run-cost-footer')).toBeNull()
  })
})

import { describe, expect, it } from 'vitest'
import { renderWithProviders, screen } from '../../../test/utils'
import { TriggerText } from './PollingStrip'

// GitHub #100: the Kafka event source's state on the runs page strip.
describe('TriggerText', () => {
  it('shows the state, the last event and what is waiting', () => {
    const now = Date.parse('2026-12-01T12:00:00Z')
    renderWithProviders(
      <TriggerText
        now={now}
        t={{
          enabled: true, healthy: false, state: 'unhealthy', lastMessageAt: '2026-12-01T11:58:00Z', lastConsumeAt: '2026-12-01T11:59:59Z',
          lag: 12, lastError: null, decodeFailures: 0, partitionLag: { '0': 12 }, lastCatchUpAt: null, lastCatchUpReason: null,
          handled: { pull_request: 3 }, ignored: {}, failed: {}, pollingIntervalSeconds: 120,
          unrecognised: 3, fallbackPolls: 1, missed: 2, late: 4,
        }}
      />,
    )
    expect(screen.getByTestId('review-triggers-state').textContent).toMatch(/^events unhealthy · last .+ · 12 waiting · 3 unrecognised · 1 fallback polls · 2 missed · 4 late$/)
  })

  // GitHub #322: the refresh workers' backlog shows apart from the consumer's lag, and a backlog warns on a healthy consumer.
  it('shows refreshes waiting apart from the lag and warns on a backlog', () => {
    const now = Date.parse('2026-12-01T12:00:00Z')
    renderWithProviders(
      <TriggerText
        now={now}
        t={{
          enabled: true, healthy: true, state: 'healthy', lastMessageAt: '2026-12-01T11:59:58Z', lastConsumeAt: '2026-12-01T11:59:59Z',
          lag: 0, lastError: null, decodeFailures: 0, partitionLag: { '0': 0 }, lastCatchUpAt: null, lastCatchUpReason: null,
          handled: { push: 20 }, ignored: {}, failed: {}, pollingIntervalSeconds: 3600,
          unrecognised: 0, fallbackPolls: 0, missed: 0, late: 0,
          refresh: {
            limit: 4, perHostLimit: 4, running: 4, waiting: 8, lanes: 12, oldestWaitingSince: '2026-12-01T11:52:00Z', oldestWaitingSeconds: 480,
            backlogged: true, done: 30, failed: 1, retried: 2, coalesced: 57, p50Seconds: 12.5, p95Seconds: 73, utilisation: 1,
          },
        }}
      />,
    )
    const state = screen.getByTestId('review-triggers-state')
    expect(state.textContent).toMatch(/^events healthy · last .+ · 8 refreshes waiting since .+ · 0 unrecognised · 0 fallback polls · 0 missed · 0 late$/)
    expect(state.textContent).not.toMatch(/· \d+ waiting ·/)
  })
})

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
})

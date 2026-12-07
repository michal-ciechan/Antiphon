import { HttpResponse, http } from 'msw'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import type { RunPolicy } from '../../../api/reviewPolicy'
import { server } from '../../../test/mocks/server'
import { renderWithProviders, screen, userEvent, within } from '../../../test/utils'
import { forceReviewApiMode } from '../reviewApi'
import { PolicyTab } from './PolicyTab'

/** GitHub #160: the Policy tab lists every effective value with its source layer, the layers and any layer left out. */

const RUN = '22222222-2222-2222-2222-222222222222'

function runPolicy(overrides: Partial<RunPolicy> = {}): RunPolicy {
  return {
    runId: RUN,
    stamped: true,
    hash: 'abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789',
    source: 'instance + team acme/payments r2 + run',
    policy: {},
    values: [
      { path: 'post[round=1].minConfidence', value: 0.4, source: 'run', detail: 'run overrides' },
      { path: 'post[round=2].minConfidence', value: 0.65, source: 'default' },
      { path: 'humanRequiredCategories', value: ['auth', 'payments'], source: 'team', detail: 'team acme/payments r2' },
    ],
    layers: [
      { layer: 'default', key: 'built-in', applied: true },
      { layer: 'instance', key: 'instance', applied: true, detail: 'Review:Policy' },
      { layer: 'team', key: 'acme/payments', revision: 2, applied: true, detail: 'team acme/payments r2' },
      { layer: 'repo', key: 'acme/payments', applied: false, detail: 'repo .antiphon/review/policy.yaml@abc', note: 'left out' },
      { layer: 'run', key: 'overrides', applied: true, detail: 'run overrides' },
    ],
    warnings: ['repo .antiphon/review/policy.yaml@abc was left out: humanRequiredCategories may only add to the instance list'],
    ...overrides,
  }
}

describe('Policy tab', () => {
  beforeEach(() => forceReviewApiMode('http'))
  afterEach(() => forceReviewApiMode(null))

  it('shows each effective value with its source layer, the layers and the left-out warning', async () => {
    server.use(http.get(`/api/review-runs/${RUN}/policy`, () => HttpResponse.json(runPolicy())))
    renderWithProviders(<PolicyTab runId={RUN} />)

    const round1 = await screen.findByTestId('policy-value-post[round=1].minConfidence')
    expect(within(round1).getByText('0.4')).toBeInTheDocument()
    expect(within(round1).getByText('run')).toBeInTheDocument()
    expect(within(round1).getByText('run overrides')).toBeInTheDocument()
    expect(within(screen.getByTestId('policy-value-post[round=2].minConfidence')).getByText('default')).toBeInTheDocument()
    expect(within(screen.getByTestId('policy-value-humanRequiredCategories')).getByText('["auth","payments"]')).toBeInTheDocument()
    expect(screen.getByText('repo .antiphon/review/policy.yaml@abc (left out)')).toBeInTheDocument()
    expect(screen.getByText(/may only add to the instance list/)).toBeInTheDocument()
    expect(screen.getByText('abcdef012345')).toBeInTheDocument()

    await userEvent.type(screen.getByPlaceholderText('Filter by path or layer'), 'team')
    expect(screen.queryByTestId('policy-value-post[round=2].minConfidence')).not.toBeInTheDocument()
    expect(screen.getByTestId('policy-value-humanRequiredCategories')).toBeInTheDocument()
  })

  it('marks a run from before the stamp', async () => {
    server.use(http.get(`/api/review-runs/${RUN}/policy`, () => HttpResponse.json(runPolicy({ stamped: false, warnings: [] }))))
    renderWithProviders(<PolicyTab runId={RUN} />)

    expect(await screen.findByText('Not stamped')).toBeInTheDocument()
  })
})

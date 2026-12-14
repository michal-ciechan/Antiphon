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

  it('shows a named policyPaths entry with its reason and ref on its layer and next to each value it set (GitHub #197)', async () => {
    const label = { name: 'example-simulator (dev/non-prod only)', reason: 'Majors and Minors are advice', ref: 'https://wiki.example/sim' }
    const detail = "repo policyPaths[0] 'example-simulator (dev/non-prod only)' (Example.Simulator/**)"
    server.use(
      http.get(`/api/review-runs/${RUN}/policy`, () =>
        HttpResponse.json(
          runPolicy({
            values: [{ path: 'approval.blockAtLeast', value: 'blocker', source: 'repo', detail, label }],
            layers: [{ layer: 'repo', key: 'acme/payments:policyPaths[0]', applied: true, detail, label }],
            warnings: [],
          }),
        ),
      ),
    )
    renderWithProviders(<PolicyTab runId={RUN} />)

    const value = await screen.findByTestId('policy-value-label-approval.blockAtLeast')
    expect(within(value).getByText('example-simulator (dev/non-prod only)')).toBeInTheDocument()
    expect(value).toHaveTextContent('Majors and Minors are advice')
    expect(within(value).getByRole('link', { name: 'https://wiki.example/sim' })).toHaveAttribute('href', 'https://wiki.example/sim')
    const layers = screen.getByTestId('policy-layer-labels')
    expect(within(layers).getByText('applied')).toBeInTheDocument()
    expect(layers).toHaveTextContent('Majors and Minors are advice')
  })

  it('heads the tab with the risk tier, its reason, effect, files and a mixed change (GitHub #196)', async () => {
    const label = { name: 'low', reason: 'dev-only simulator, never deployed to production' }
    server.use(
      http.get(`/api/review-runs/${RUN}/policy`, () =>
        HttpResponse.json(
          runPolicy({
            values: [{ path: 'approval.blockAtLeast', value: 'blocker', source: 'tier', detail: "risk tier 'low'", label }],
            layers: [{ layer: 'tier', key: 'riskTier:low', applied: true, detail: "risk tier 'low'", label }],
            warnings: [],
            riskTier: {
              tier: 'low',
              rank: 10,
              label,
              decidedBy: 'paths',
              isDefault: false,
              defaultTier: 'standard',
              files: ['Simulator/Sim.cs', 'Simulator.Tests/SimTests.cs'],
              fileCount: 2,
              countedFiles: 2,
              mix: [],
              declarations: [{ match: ['Simulator/**'], tier: 'low', source: 'repo', detail: 'repo riskTiers[0] (Simulator/**)', rank: 10 }],
              guarded: true,
              applied: true,
              effect: 'Majors and below are advice',
            },
          }),
        ),
      ),
    )
    renderWithProviders(<PolicyTab runId={RUN} />)

    const tier = await screen.findByTestId('policy-risk-tier')
    expect(within(tier).getByText('risk tier low (applied)')).toBeInTheDocument()
    expect(within(tier).getByTestId('policy-risk-tier-reason')).toHaveTextContent('dev-only simulator, never deployed to production')
    expect(within(tier).getByText('Majors and below are advice')).toBeInTheDocument()
    expect(within(within(tier).getByTestId('policy-risk-tier-files')).getByText('Simulator.Tests/SimTests.cs')).toBeInTheDocument()
    expect(within(screen.getByTestId('policy-value-approval.blockAtLeast')).getByText('tier')).toBeInTheDocument()
  })

  it('names a tier by its canonical name and the alias that named it, with a none bar (GitHub #248, #249)', async () => {
    const label = { name: 'tooling', reason: 'Cat D: scripts and tooling, never deployed to production' }
    server.use(
      http.get(`/api/review-runs/${RUN}/policy`, () =>
        HttpResponse.json(
          runPolicy({
            values: [{ path: 'approval.blockAtLeast', value: 'none', source: 'tier', detail: "risk tier 'tooling'", label }],
            layers: [{ layer: 'tier', key: 'riskTier:tooling', applied: true, detail: "risk tier 'tooling'", label }],
            warnings: [],
            riskTier: {
              tier: 'tooling',
              rank: 5,
              label,
              decidedBy: 'paths',
              isDefault: false,
              defaultTier: 'standard',
              files: ['scripts/build.ps1'],
              fileCount: 1,
              countedFiles: 1,
              mix: [],
              namedAs: ['cat-d'],
              declarations: [{ match: ['scripts/**'], tier: 'tooling', alias: 'cat-d', source: 'repo', detail: 'repo riskTiers[0] (scripts/**)', rank: 5 }],
              guarded: true,
              applied: true,
              effect: 'no finding blocks approval (every finding is advice)',
            },
          }),
        ),
      ),
    )
    renderWithProviders(<PolicyTab runId={RUN} />)

    const tier = await screen.findByTestId('policy-risk-tier')
    expect(within(tier).getByText('risk tier tooling (alias cat-d) (applied)')).toBeInTheDocument()
    expect(within(tier).getByText('no finding blocks approval (every finding is advice)')).toBeInTheDocument()
    expect(tier).toHaveTextContent('Declared: tooling (as cat-d) ← repo riskTiers[0] (scripts/**)')
  })

  it('shows no risk tier when none was declared', async () => {
    server.use(http.get(`/api/review-runs/${RUN}/policy`, () => HttpResponse.json(runPolicy())))
    renderWithProviders(<PolicyTab runId={RUN} />)
    await screen.findByTestId('run-policy')
    expect(screen.queryByTestId('policy-risk-tier')).not.toBeInTheDocument()
  })

  it('marks a run from before the stamp', async () => {
    server.use(http.get(`/api/review-runs/${RUN}/policy`, () => HttpResponse.json(runPolicy({ stamped: false, warnings: [] }))))
    renderWithProviders(<PolicyTab runId={RUN} />)

    expect(await screen.findByText('Not stamped')).toBeInTheDocument()
  })
})

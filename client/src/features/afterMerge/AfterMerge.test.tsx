import { describe, expect, it } from 'vitest'
import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { Route, Routes } from 'react-router'
import { server } from '../../test/mocks/server'
import { renderWithProviders } from '../../test/utils'
import type { DeploymentDto, EnvironmentDto, ReleaseDto } from '../../api/afterMerge'
import { releaseName } from '../../api/afterMerge'
import { EnvironmentsPane } from './EnvironmentsPane'
import { environmentSummary } from './environmentVisuals'
import { ReleasePage } from './ReleasePage'

const SHA = 'b'.repeat(40)
const PREVIOUS = 'a'.repeat(40)

function deployment(overrides: Partial<DeploymentDto> = {}): DeploymentDto {
  return {
    id: 'd1', environmentId: 'e3', environment: 'production', repo: 'acme/widgets', sha: SHA, release: null, status: 'succeeded',
    deployer: 'antiphon', source: 'antiphon', startedBy: 'antiphon', url: null, logUrl: null, note: null, isRollback: false, rollbackOfId: null,
    createdAt: '2026-12-13T09:00:00Z', startedAt: '2026-12-13T09:00:00Z', finishedAt: '2026-12-13T09:02:00Z', log: null, ...overrides,
  }
}

function environment(overrides: Partial<EnvironmentDto> = {}): EnvironmentDto {
  return {
    id: 'e1', repo: 'acme/widgets', key: 'dev', label: 'dev', kind: 'deploy', deployer: 'ci', source: 'github', url: null, profile: null, checks: [],
    soakMinutes: 0, production: false, declared: true, gated: false, approvers: [], promoteChecks: [], proposesRollback: false, healthUrl: null,
    order: 0, current: null, latest: null, latestTest: null, health: null, pending: null, ...overrides,
  }
}

describe('GitHub #239: environments', () => {
  it('names a release by its tag or short SHA and sums up what an environment runs', () => {
    expect(releaseName(SHA, 'v1.2.0')).toBe('v1.2.0')
    expect(releaseName(SHA, null)).toBe('bbbbbbb')
    expect(environmentSummary(environment())).toBe('nothing deployed yet')
    expect(environmentSummary(environment({ latest: deployment({ status: 'running' }) }))).toBe('deploying bbbbbbb')
    const failedOverGood = environment({ latest: deployment({ status: 'failed' }), current: deployment({ sha: PREVIOUS, release: 'v1.0.0' }) })
    expect(environmentSummary(failedOverGood)).toBe('bbbbbbb failed; running v1.0.0')
    expect(environmentSummary(environment({ kind: 'lane', latestTest: { id: 't', environmentId: 'e2', repo: 'acme/widgets', name: 'e2e', sha: SHA,
      release: null, status: 'passed', passed: 1, failed: 0, skipped: 0, url: null, source: 'api', summary: null, startedAt: null, finishedAt: null,
      createdAt: '2026-12-13T09:00:00Z' } }))).toBe('e2e passed at bbbbbbb')
  })

  it('shows the repo environments in flow order with a waiting promotion', async () => {
    const current = deployment({ id: 'd0', sha: PREVIOUS, release: 'v1.0.0' })
    server.use(
      http.get('/api/environments', () =>
        HttpResponse.json({
          repo: null,
          repos: ['acme/widgets'],
          environments: [
            environment({ current: deployment({ id: 'd5', environment: 'dev' }), latest: deployment({ id: 'd5', environment: 'dev' }) }),
            environment({ id: 'e3', key: 'production', label: 'production', deployer: 'antiphon', production: true, gated: true, approvers: ['@lead'],
              order: 2, current, latest: current,
              pending: { id: 'p1', environmentId: 'e3', environment: 'production', fromEnvironmentId: 'e2', fromEnvironment: 'beta', repo: 'acme/widgets',
                sha: SHA, release: null, state: 'waiting', checks: [{ name: 'e2e', state: 'passed', testRunId: 't1', url: null }], soakUntil: null,
                soaked: true, ready: true, notReadyReason: null, approvers: ['@lead'], decidedBy: null, note: null, createdAt: '2026-12-13T09:00:00Z',
                decidedAt: null, deploymentId: null } }),
          ],
        })),
    )
    renderWithProviders(<EnvironmentsPane />)
    const prod = await screen.findByTestId('environment-production')
    expect(within(prod).getByText('v1.0.0')).toHaveAttribute('href', '/releases/d0')
    expect(within(prod).getByTestId('promotion-production')).toHaveTextContent('bbbbbbb waits for @lead')
    expect(within(screen.getByTestId('environment-dev')).getByText('bbbbbbb')).toHaveAttribute('href', '/releases/d5')
  })

  it('hides the pane when no repo has environments', async () => {
    renderWithProviders(<EnvironmentsPane />)
    await waitFor(() => expect(screen.queryByTestId('environments-pane')).not.toBeInTheDocument())
  })

  it('shows a release with its changes and rolls back to the previous good release in one click', async () => {
    const release: ReleaseDto = {
      deployment: deployment(),
      environment: environment({ id: 'e3', key: 'production', label: 'production', production: true }),
      previous: deployment({ id: 'd0', sha: PREVIOUS, release: 'v1.0.0' }),
      changes: [{ repo: 'acme/widgets', prNumber: 23901, title: 'Add the badge', author: 'alice', mergeSha: SHA, mergedAt: null, state: 'deployed',
        link: '/changes?repo=acme%2Fwidgets&pr=23901', strip: null }],
      testRuns: [],
      health: { id: 'w1', deploymentId: 'd1', url: 'https://widgets.example.test/health', expectStatus: 200, expectText: null, until: '2026-12-13T10:00:00Z',
        state: 'regressed', probes: 4, failures: 2, failuresInRow: 2, lastAt: null, lastStatus: 503, lastError: 'answered 503, expected 200',
        evidence: [{ at: '2026-12-13T09:10:00Z', status: 503, error: 'answered 503, expected 200' }], previousDeploymentId: 'd0', previousSha: PREVIOUS,
        previousRelease: 'v1.0.0', rollbackState: 'proposed', rollbackBy: null, rollbackDeploymentId: null, regressedAt: '2026-12-13T09:11:00Z' },
      promotion: null,
      deckRunId: 'r1',
      deckFromRef: PREVIOUS,
      deckToRef: SHA,
    }
    let confirmed = false
    server.use(
      http.get('/api/releases/d1', () => HttpResponse.json(release)),
      http.post('/api/rollbacks/w1/confirm', () => {
        confirmed = true
        return HttpResponse.json({ watchId: 'w1', rollbackState: 'running', deployment: deployment({ id: 'd2', sha: PREVIOUS, isRollback: true }),
          message: 'Rolling production back to v1.0.0.' })
      }),
    )
    window.history.pushState({}, '', '/releases/d1')
    renderWithProviders(
      <Routes>
        <Route path="/releases/:id" element={<ReleasePage />} />
      </Routes>,
    )
    expect(await screen.findByText('production: bbbbbbb')).toBeInTheDocument()
    // GitHub #286: the reference is its own element (a link to the PR when the change's URL is known); the title links to the change.
    expect(within(screen.getByTestId('release-changes')).getByText('Add the badge')).toBeInTheDocument()
    expect(within(screen.getByTestId('release-changes')).getByTestId('pr-ref')).toHaveTextContent(/#23901$/)
    expect(screen.getByTestId('release-deck')).toBeInTheDocument()
    await userEvent.click(screen.getByTestId('release-rollback'))
    await waitFor(() => expect(confirmed).toBe(true))
    expect(await screen.findByText('Rolling production back to v1.0.0.')).toBeInTheDocument()
  })
})

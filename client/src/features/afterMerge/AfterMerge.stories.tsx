import type { Meta, StoryObj } from '@storybook/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes } from 'react-router'
import {
  afterMergeKeys,
  type DeploymentDto,
  type EnvironmentDto,
  type EnvironmentsViewDto,
  type ReleaseDto,
  type TestRunDto,
} from '../../api/afterMerge'
import type { FlowStageDto, FlowStripDto } from '../../api/flows'
import { EnvironmentsPane } from './EnvironmentsPane'
import { ReleasePage } from './ReleasePage'

/** GitHub #239: after merge, seeded so it renders with no network: the Environments pane and a release page. */
const NOW = Date.now()
const ago = (minutes: number) => new Date(NOW - minutes * 60_000).toISOString()
const SHA = '4f7c2a91d0e5b3c8a6f1e2d9b7c4a0e3f5d8b1c2'
const PREVIOUS = '9a1b3c5d7e9f0a2b4c6d8e0f1a3b5c7d9e1f3a5b'
const REPO = 'lumen/payments-api'

function deployment(overrides: Partial<DeploymentDto> = {}): DeploymentDto {
  return {
    id: 'd1', environmentId: 'e3', environment: 'production', repo: REPO, sha: SHA, release: 'v2026.12.13.1', status: 'succeeded',
    deployer: 'antiphon', source: 'antiphon', startedBy: 'alice', url: null, logUrl: null, note: null, isRollback: false, rollbackOfId: null,
    createdAt: ago(42), startedAt: ago(42), finishedAt: ago(39), log: null, ...overrides,
  }
}

function testRun(overrides: Partial<TestRunDto> = {}): TestRunDto {
  return {
    id: 't1', environmentId: 'e2', repo: REPO, name: 'e2e', sha: SHA, release: null, status: 'passed', passed: 412, failed: 0, skipped: 3,
    url: null, source: 'ci', summary: null, startedAt: ago(70), finishedAt: ago(55), createdAt: ago(70), ...overrides,
  }
}

function environment(overrides: Partial<EnvironmentDto> = {}): EnvironmentDto {
  return {
    id: 'e1', repo: REPO, key: 'dev', label: 'dev', kind: 'deploy', deployer: 'ci', source: 'github', url: null, profile: null, checks: [],
    soakMinutes: 0, production: false, declared: true, gated: false, approvers: [], promoteChecks: [], proposesRollback: false, healthUrl: null,
    order: 0, current: null, latest: null, latestTest: null, health: null, pending: null, ...overrides,
  }
}

const DEV = deployment({ id: 'd5', environmentId: 'e1', environment: 'dev', release: null, deployer: 'ci', source: 'github', startedBy: 'github-actions' })
const PROD_NOW = deployment({ id: 'd0', sha: PREVIOUS, release: 'v2026.12.12.2', createdAt: ago(1500), startedAt: ago(1500), finishedAt: ago(1497) })

const ENVIRONMENTS: EnvironmentsViewDto = {
  repo: null,
  repos: [REPO],
  environments: [
    environment({ current: DEV, latest: DEV, checks: ['smoke'], latestTest: testRun({ id: 't0', environmentId: 'e1', name: 'smoke', passed: 18, skipped: 0 }) }),
    environment({ id: 'e2', key: 'beta', label: 'beta', kind: 'lane', deployer: null, source: null, profile: 'e2e', order: 1, latestTest: testRun() }),
    environment({
      id: 'e3', key: 'production', label: 'production', deployer: 'antiphon', source: null, production: true, gated: true, approvers: ['@lead', 'team release'],
      promoteChecks: ['e2e'], soakMinutes: 60, proposesRollback: true, healthUrl: 'https://payments.example.test/health', order: 2,
      current: PROD_NOW, latest: PROD_NOW,
      pending: {
        id: 'p1', environmentId: 'e3', environment: 'production', fromEnvironmentId: 'e2', fromEnvironment: 'beta', repo: REPO, sha: SHA, release: null,
        state: 'waiting', checks: [{ name: 'e2e', state: 'passed', testRunId: 't1', url: null }], soakUntil: ago(-12), soaked: false, ready: false,
        notReadyReason: 'soak until 12 minutes from now', approvers: ['@lead', 'team release'], decidedBy: null, note: null, createdAt: ago(48),
        decidedAt: null, deploymentId: null,
      },
    }),
  ],
}

const stage = (id: string, label: string, state: FlowStageDto['state'], detail: string | null = null): FlowStageDto => ({
  id, label, review: null, state, advisory: false, detail, waitingOn: null,
})

const STRIP: FlowStripDto = {
  flow: 'default', revision: 'r1', layer: 'repo', source: 'default', reason: 'the default flow', unsure: false, current: 'production',
  waitingOnPerson: false, problems: [],
  stages: [
    stage('build', 'Build', 'done'), stage('code', 'Code review', 'done'), stage('merge', 'Merge', 'done'),
    stage('dev', 'dev', 'done', 'deployed in 4f7c2a9'), stage('beta', 'beta', 'done', 'e2e passed at 4f7c2a9'),
    stage('production', 'production', 'failed', 'rolled back to 9a1b3c5'),
  ],
}

const RELEASE: ReleaseDto = {
  deployment: deployment({ log: 'pulling 4f7c2a9\nmigrating: 0 pending\nrestarting payments-api (3 replicas)\nready in 41 s' }),
  environment: ENVIRONMENTS.environments[2],
  previous: PROD_NOW,
  changes: [
    { repo: REPO, prNumber: 418, title: 'Batch the ledger writes', author: 'alice', mergeSha: SHA, mergedAt: ago(90), state: 'rolled-back',
      link: `/changes?repo=${encodeURIComponent(REPO)}&pr=418`, strip: STRIP },
    { repo: REPO, prNumber: 421, title: 'Show the payout fee', author: 'bob', mergeSha: 'c'.repeat(40), mergedAt: ago(80), state: 'rolled-back',
      link: `/changes?repo=${encodeURIComponent(REPO)}&pr=421`, strip: STRIP },
  ],
  testRuns: [testRun()],
  health: {
    id: 'w1', deploymentId: 'd1', url: 'https://payments.example.test/health', expectStatus: 200, expectText: 'ok', until: ago(-20), state: 'regressed',
    probes: 9, failures: 3, failuresInRow: 3, lastAt: ago(2), lastStatus: 503, lastError: 'answered 503, expected 200',
    evidence: [
      { at: ago(4), status: 503, error: 'answered 503, expected 200' },
      { at: ago(3), status: 503, error: 'answered 503, expected 200' },
      { at: ago(2), status: null, error: 'timed out after 10 s' },
    ],
    previousDeploymentId: 'd0', previousSha: PREVIOUS, previousRelease: 'v2026.12.12.2', rollbackState: 'proposed', rollbackBy: null,
    rollbackDeploymentId: null, regressedAt: ago(2),
  },
  promotion: null,
  deckRunId: 'r418',
  deckFromRef: PREVIOUS,
  deckToRef: SHA,
}

function seeded(): QueryClient {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: Infinity, refetchInterval: false } } })
  client.setQueryData(afterMergeKeys.environments(null), ENVIRONMENTS)
  client.setQueryData(afterMergeKeys.release('d1'), RELEASE)
  return client
}

const meta: Meta<typeof EnvironmentsPane> = {
  title: 'Pages/After merge',
  component: EnvironmentsPane,
  parameters: { layout: 'padded' },
  decorators: [
    (Story) => (
      <QueryClientProvider client={seeded()}>
        <MemoryRouter initialEntries={['/releases/d1']}>
          <Story />
        </MemoryRouter>
      </QueryClientProvider>
    ),
  ],
}
export default meta

type Story = StoryObj<typeof EnvironmentsPane>

/** The team home's Environments pane: dev and the beta lane passed, production waits on its approvers and the soak. */
export const Environments: Story = {}

/** Phone: the same pane stacked. */
export const EnvironmentsOnPhone: Story = {
  globals: { viewport: { value: 'iphone12' } },
}

/** A production release whose health regressed: the evidence, Roll back to the previous good release, its changes and the deck. */
export const RegressedRelease: Story = {
  render: () => (
    <Routes>
      <Route path="/releases/:id" element={<ReleasePage />} />
    </Routes>
  ),
}

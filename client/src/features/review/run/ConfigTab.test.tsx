import { HttpResponse, http } from 'msw'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import type { EffectiveConfig } from '../../../api/reviewConfig'
import { server } from '../../../test/mocks/server'
import { renderWithProviders, screen, userEvent, within } from '../../../test/utils'
import { createSeed, runIdFor } from '../fake/seed'
import { forceReviewApiMode } from '../reviewApi'
import { ConfigTab } from './ConfigTab'
import { ConfigHashes } from './RunHeaderFacts'

/**
 * GitHub #178: the Effective config tab: every kind with the layer that set each row (with its commit), the brief's text coloured by
 * the layer that set each section, the workflow nodes a layer changed or skipped, the policy section (#160) and the diff view.
 */

const now = Date.parse('2026-12-07T12:00:00Z')
const run = createSeed(now).runs.find((r) => r.id === runIdFor(612)) ?? createSeed(now).runs[0]
const TEAM = 'team acme/payments@0123456789ab'
const REPO = 'repo@eeeeeeeeeeee'

function view(): EffectiveConfig {
  return {
    mode: 'run',
    runId: run.id,
    host: 'GitHub',
    repo: 'acme/widgets',
    baseSha: 'e'.repeat(40),
    changedPaths: [],
    team: 'acme/payments',
    teamReason: 'Review:Layers:RepoTeams acme/widgets',
    facets: [],
    skippedFacets: [],
    layers: [
      { label: 'system', kind: 'system', selected: 'built-in defaults' },
      { label: 'instance', kind: 'instance' },
      { label: TEAM, kind: 'team', repo: 'acme/payments-review', path: '', sha: '0123456789ab'.padEnd(40, '0'), link: 'https://github.com/acme/payments-review/commit/0123456789ab0000000000000000000000000000' },
      { label: REPO, kind: 'repo', repo: 'acme/widgets', path: '.antiphon/review', sha: 'e'.repeat(40) },
    ],
    hashes: { configHash: 'c'.repeat(64), kinds: { checks: '1'.repeat(64), prompts: '2'.repeat(64), workflow: '3'.repeat(64), models: '4'.repeat(64), policy: '5'.repeat(64) } },
    recordedConfigHash: 'd'.repeat(64),
    recordedKinds: { prompts: '6'.repeat(64) },
    checks: [
      {
        id: 'SEED-0006',
        title: 'New behaviour has a test',
        category: 'tests',
        severity: 'minor',
        status: 'active',
        requiresHuman: false,
        layer: REPO,
        action: 'replaced',
        replaced: 'seed',
        source: '.antiphon/review/checks/tests/SEED-0006.md',
        file: 'acme/widgets:.antiphon/review/checks/tests/SEED-0006.md',
        link: 'https://github.com/acme/widgets/blob/eeee/.antiphon/review/checks/tests/SEED-0006.md',
        promptHash: 'f'.repeat(64),
        patchedBy: [],
        fields: [{ field: 'severity', value: 'minor', setBy: REPO }],
      },
    ],
    checkSources: '6 built-in seed, 1 repo',
    prompts: [
      {
        target: 'reviewer-brief',
        title: 'Reviewer brief (built-in, with a neutral run identity)',
        text: 'Review the change.\n- Team brief rule.\n',
        segments: [
          { text: 'Review the change.\n', layer: 'built-in', anchor: 'task', patchedBy: [], setBy: 'built-in' },
          { text: '- Team brief rule.\n', layer: 'built-in', anchor: 'do-not-flag', patchedBy: [`append by ${TEAM}`], setBy: TEAM },
        ],
        layers: [TEAM, 'built-in'],
        patches: [{ target: 'reviewer-brief', layer: TEAM, file: 'prompts/brief.patch.md', op: 'append', anchor: 'do-not-flag', outcome: 'applied' }],
        conflict: false,
        lock: 'unlocked',
        hash: 'a'.repeat(64),
      },
    ],
    workflow: {
      name: 'pr-review',
      hash: '3'.repeat(64),
      nodes: [
        { id: 'intake', kind: 'Code', run: 'Intake', change: 'default', layer: 'system' },
        { id: 'conventions', kind: 'Code', run: 'Conventions', change: 'skipped', layer: TEAM, lock: 'unlocked' },
      ],
      edges: ['intake -> publish'],
      notes: [`${TEAM} workflow.yaml applied`],
    },
    models: { checks: [{ checkId: 'SEED-0006', category: 'tests', kind: 'tier', name: 'standard', rule: 'severity', ruleKey: 'minor', setBy: 'system' }], rules: [], groups: [], problems: [] },
    policy: { hash: '5'.repeat(64), source: 'instance', stamped: true, policy: {}, values: [], layers: [], warnings: [] },
    items: [{ layer: TEAM, file: 'prompts/brief.patch.md', kind: 'prompt', state: 'unlocked', target: 'reviewer-brief', action: 'applied' }],
    drift: [],
    problems: [],
  }
}

describe('Effective config tab', () => {
  beforeEach(() => forceReviewApiMode('http'))
  afterEach(() => forceReviewApiMode(null))

  it('shows the layers with commits, each check with what the layers did and who set it, and the brief coloured by layer', async () => {
    server.use(http.get(`/api/review-runs/${run.id}/config`, () => HttpResponse.json(view())))
    renderWithProviders(<ConfigTab run={run} />)

    const layers = await screen.findByTestId('config-layers')
    expect(within(layers).getByText('0123456789ab').closest('a')).toHaveAttribute('href', expect.stringContaining('acme/payments-review/commit/'))
    expect(screen.getByTestId('config-hash')).toHaveTextContent('cccccccccccc')
    expect(within(screen.getByTestId('config-items')).getByText('unlocked')).toBeInTheDocument()

    await userEvent.click(screen.getByRole('tab', { name: 'Checks' }))
    const check = await screen.findByTestId('config-check-SEED-0006')
    expect(within(check).getByText('replaced')).toBeInTheDocument()
    expect(within(check).getByText('replaces seed')).toBeInTheDocument()
    expect(within(check).getByText(REPO)).toBeInTheDocument()
    expect(within(check).getByText('acme/widgets:.antiphon/review/checks/tests/SEED-0006.md')).toHaveAttribute('href', expect.stringContaining('/blob/'))

    await userEvent.click(screen.getByRole('tab', { name: 'Prompts' }))
    const text = await screen.findByTestId('prompt-text-reviewer-brief')
    const patched = within(text).getByText('- Team brief rule.')
    expect(patched).toHaveAttribute('data-set-by', TEAM)
    expect(patched).toHaveAttribute('data-layer-kind', 'team')
    expect(within(text).getByText('Review the change.')).toHaveAttribute('data-layer-kind', 'system')

    await userEvent.click(screen.getByRole('tab', { name: 'Workflow' }))
    const skipped = await screen.findByTestId('config-node-conventions')
    expect(within(skipped).getByText('skipped')).toBeInTheDocument()
    expect(within(skipped).getByText(TEAM)).toBeInTheDocument()
  })

  it('compares the run with a candidate team commit and lists each change with the layer on each side', async () => {
    let body: unknown = null
    server.use(
      http.get(`/api/review-runs/${run.id}/config`, () => HttpResponse.json(view())),
      http.post('/api/review-config/diff', async ({ request }) => {
        body = await request.json()
        return HttpResponse.json({
          left: `run ${run.id}`,
          right: 'preview acme/widgets',
          same: false,
          kinds: [
            { kind: 'prompts', left: 'a', right: 'b', changed: true },
            { kind: 'checks', left: 'c', right: 'c', changed: false },
          ],
          changes: [
            { kind: 'prompts', key: 'reviewer-brief#do-not-flag', change: 'changed', left: 'aaa', right: 'bbb', leftSetBy: TEAM, rightSetBy: 'team acme/payments@feedfeedfeed' },
          ],
        })
      }),
    )
    renderWithProviders(<ConfigTab run={run} initialSection="diff" />)

    await userEvent.type(screen.getByLabelText('Candidate team bundle commit (optional)'), 'feedfeedfeed')
    await userEvent.click(screen.getByRole('button', { name: 'Compare' }))
    const change = await screen.findByTestId('config-change-reviewer-brief#do-not-flag')
    expect(within(change).getByText(TEAM)).toBeInTheDocument()
    expect(within(change).getByText('team acme/payments@feedfeedfeed')).toBeInTheDocument()
    expect(screen.getByText('prompts changed')).toBeInTheDocument()
    expect(body).toMatchObject({ left: { runId: run.id }, right: { preview: { repo: run.subject.repo, bundles: [{ layer: 'team', sha: 'feedfeedfeed' }] } } })
  })

  it('GitHub #179: shows each guard with the layer that set it, each refused change with the layer that tried, and guard badges', async () => {
    const ORG = 'org org@a0a0a0a0a0a0'
    const guarded: EffectiveConfig = {
      ...view(),
      checks: view().checks.map((c) => ({ ...c, guard: `lockChecks SEED-* by ${ORG}` })),
      workflow: { ...view().workflow, nodes: [{ id: 'verify', kind: 'Completion', run: 'VerifyFindings', change: 'default', layer: 'system', guard: `lockNodes verify by ${ORG}` }] },
      guards: {
        rules: [
          { kind: 'checks', rule: 'lockChecks', target: 'SEED-*', layer: ORG, layerIndex: 0, description: 'lockChecks SEED-*' },
          { kind: 'workflow', rule: 'lockNodes', target: 'verify', layer: ORG, layerIndex: 0, description: 'lockNodes verify' },
        ],
        decisions: [
          {
            kind: 'checks',
            guard: 'lockChecks SEED-*',
            guardLayer: ORG,
            layer: REPO,
            target: 'SEED-0002',
            change: 'disable',
            outcome: 'refused',
            message: `${REPO}: checks.patch.yaml disables check SEED-0002, which is locked by ${ORG} (lockChecks SEED-*); the guard refused this change.`,
          },
          { kind: 'workflow', guard: 'lockNodes verify', guardLayer: ORG, layer: TEAM, target: 'verify', change: 'skip', outcome: 'refused' },
        ],
      },
    }
    server.use(http.get(`/api/review-runs/${run.id}/config`, () => HttpResponse.json(guarded)))
    renderWithProviders(<ConfigTab run={run} initialSection="guards" />)

    const disable = await screen.findByTestId('config-guard-decision-checks-SEED-0002')
    expect(within(disable).getByText('refused')).toBeInTheDocument()
    expect(within(disable).getByText(REPO)).toBeInTheDocument()
    expect(within(disable).getByText(ORG)).toBeInTheDocument()
    expect(within(disable).getByText(/is locked by org org@a0a0a0a0a0a0/)).toBeInTheDocument()
    const skip = screen.getByTestId('config-guard-decision-workflow-verify')
    expect(within(skip).getByText(TEAM)).toBeInTheDocument()
    expect(within(screen.getByTestId('config-guard-rule-lockNodes-verify')).getByText(ORG)).toBeInTheDocument()

    await userEvent.click(screen.getByRole('tab', { name: 'Checks' }))
    expect(within(await screen.findByTestId('config-check-SEED-0006')).getByTestId('guard-badge')).toBeInTheDocument()
    await userEvent.click(screen.getByRole('tab', { name: 'Workflow' }))
    expect(within(await screen.findByTestId('config-node-verify')).getByTestId('guard-badge')).toBeInTheDocument()
  })

  it('the run header shows the recorded config hash and the hash of each kind', () => {
    renderWithProviders(
      <ConfigHashes run={{ ...run, configBundles: { configHash: 'abcdef0123456789'.repeat(4), kinds: { checks: '1'.repeat(64) } }, workflowHash: '3'.repeat(64), policyHash: null }} />,
    )

    const box = screen.getByTestId('review-run-config-hash')
    expect(within(box).getByText('abcdef012345')).toBeInTheDocument()
    expect(within(box).getByText('checks 111111')).toBeInTheDocument()
    expect(within(box).getByText('graph 333333')).toBeInTheDocument()
  })
})

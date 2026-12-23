import type { Meta, StoryObj } from '@storybook/react'
import type { CheckDetail } from '../../../api/reviewChecks'
import { NEVER, status } from '../../../stories/support/stubApi'
import { apiPage, daysAgo, hoursAgo, serveReviewApi } from '../apiPageSeed'
import { runIdFor } from '../fake/seed'
import { ReviewCheckPage } from './ReviewCheckPage'

const RUN = runIdFor(609)
const pr = (n: number) => `https://github.com/lumen/payments-api/pull/${n}`

const inCatalogue: CheckDetail = {
  id: 'CHK-0087',
  title: 'Persistent data changes need a human',
  category: 'data',
  severity: 'major',
  status: 'active',
  requiresHuman: true,
  flags: ['data-loss'],
  triggers: { globs: ['db/migrations/**', '**/*.sql'], languages: ['sql'], tags: ['migration'], symbols: ['MigrationBuilder.DropTable'] },
  relatedFiles: ['db/schema.sql', 'docs/data-retention.md'],
  model: 'tier deep from category data',
  route: {
    checkId: 'CHK-0087', category: 'data', kind: 'tier', name: 'deep', rule: 'category data', ruleKey: 'data',
    setBy: 'team lumen/payments-core',
    fallback: 'standard', group: 'data', guard: null,
  },
  purpose: 'Schema and data changes are hard to reverse, so a person confirms the rollback before the merge.',
  layer: 'team lumen/payments-core@4be1d20c9a77',
  layerKind: 'team',
  action: 'replaced',
  source: 'layer:team lumen/payments-core@4be1d20c9a77:data.md',
  file: 'lumen/review-layers:teams/payments-core/checks/data.md',
  link: 'https://github.com/lumen/review-layers/blob/4be1d20c9a77/teams/payments-core/checks/data.md',
  commit: '4be1d20c9a7702',
  commitLink: 'https://github.com/lumen/review-layers/commit/4be1d20c9a7702',
  promptHash: '9f31c2ab77e04d12',
  derivedFrom: 'CHK-0087 (built-in)',
  replaced: 'built-in',
  patchedBy: ['repo lumen/payments-api'],
  fields: [
    { field: 'severity', value: 'major', setBy: 'repo lumen/payments-api' },
    { field: 'requiresHuman', value: 'true', setBy: 'team lumen/payments-core@4be1d20c9a77' },
  ],
  lock: 'team lumen/payments-core: requiresHuman may not be turned off by a repo',
  guard: null,
  layers: [
    { label: 'team lumen/payments-core@4be1d20c9a77', kind: 'team', repo: 'lumen/review-layers', path: 'teams/payments-core',
      sha: '4be1d20c9a7702' },
    { label: 'repo lumen/payments-api', kind: 'repo', repo: 'lumen/payments-api', path: '.antiphon/checks', sha: 'a91be60f21d3c8' },
  ],
  sections: [
    { audience: 'model', name: 'Selector', body: 'Does the change create, alter, drop or rewrite persistent data?' },
    {
      audience: 'model', name: 'Prompt',
      body: 'Look for statements that lose data or cannot be rolled back:\n\n- `DROP`, `TRUNCATE`, or a type change that narrows a column\n'
        + '- an update that rewrites a column in place\n- a missing or empty `Down` step\n\n'
        + 'Name the table, the rows at risk and the safe order.',
    },
    { audience: 'humans', name: 'Why',
      body: 'In 2025 a refund column was rewritten in place and the minor-unit values could not be recovered.' },
  ],
  text: '---\nid: CHK-0087\ntitle: Persistent data changes need a human\ncategory: data\nseverity: major\nrequiresHuman: true\n---\n\n'
    + '# @model: Selector\nDoes the change create, alter, drop or rewrite persistent data?\n\n'
    + '# @model: Prompt\nLook for statements that lose data...\n',
  from: 'instance',
  configRunId: null,
  configRunKind: null,
  run: null,
  recentRuns: [
    { runId: RUN, url: pr(609), repo: 'lumen/payments-api', prNumber: 609, title: 'Drop legacy settlement_v1 table', status: 'AtGate',
      at: hoursAgo(7),
      selected: true, shadowSelected: true, reason: 'glob matched db/migrations/20261110_drop_settlement_v1.sql; applies p=0.97',
      findings: 1, dismissed: 0 },
    { runId: runIdFor(612), url: pr(612), repo: 'lumen/payments-api', prNumber: 612, title: 'Refunds: idempotency keys and partial refunds',
      status: 'AtGate', at: daysAgo(1), selected: true, shadowSelected: true,
      reason: 'glob matched db/migrations/20261118_partial_refunds.sql',
      findings: 2, dismissed: 1 },
    { runId: runIdFor(618), url: pr(618), repo: 'lumen/payments-api', prNumber: 618, title: 'Ledger: reconcile partial refunds nightly',
      status: 'Running', at: daysAgo(2), selected: true, shadowSelected: false, reason: 'tag migration', findings: 1, dismissed: 0 },
    { runId: runIdFor(604), url: pr(604), repo: 'lumen/payments-api', prNumber: 604,
      title: 'Webhooks: retry delivery with jittered backoff',
      status: 'Merged', at: daysAgo(4), selected: false, shadowSelected: false, reason: 'no trigger matched', findings: 0, dismissed: 0 },
  ],
  stats: {
    windowDays: 90, runsSelected: 48, runsWithFindings: 17, findingRate: 0.354, findings: 23, dismissed: 4, disputed: 1,
    dismissalRate: 0.174,
    shadowRuns: 61, shadowCandidateRuns: 52, candidateRate: 0.852, shadowSelectedRuns: 44, shadowSelectedRate: 0.846, shadowPass: 27,
    shadowFinding: 15, shadowUnverified: 1, shadowNotApplicable: 1, evalRuns: 12, reactionsPositive: 9, reactionsNegative: 2,
    reactionPrecision: 0.818,
  },
  problems: [],
}

const onRun: CheckDetail = {
  ...inCatalogue,
  from: 'run',
  configRunId: RUN,
  configRunKind: 'live',
  run: {
    runId: RUN, iteration: 1, selected: true, trigger: 'glob matched db/migrations/20261110_drop_settlement_v1.sql', probability: 0.97,
    reason: 'glob matched db/migrations/20261110_drop_settlement_v1.sql; applies p=0.97', result: 'finding', resultDetail: null,
    findings: [{ runId: RUN, key: 'F1', title: 'Table is dropped before readers are switched', severity: 'Major', status: 'Fixed' }],
  },
}

const neverRun: CheckDetail = {
  ...inCatalogue,
  id: 'CHK-0912', title: 'Feature flags have a removal date', category: 'maintainability', severity: 'minor', requiresHuman: false,
  flags: [],
  triggers: { globs: ['config/flags/**'], languages: [], tags: [], symbols: [] }, relatedFiles: [], model: null, route: null,
  purpose: 'A flag without a removal date stays in the code for years.', layer: 'instance', layerKind: 'instance', action: 'added',
  source: 'instance',
  file: 'checks/flags.md', link: null, commit: null, commitLink: null, derivedFrom: null, replaced: null, patchedBy: [], fields: [],
  lock: null,
  layers: [{ label: 'instance', kind: 'instance' }],
  sections: [{ audience: 'model', name: 'Prompt', body: 'Report each new flag that has no `removeBy` date.' }],
  text: '# @model: Prompt\nReport each new flag that has no `removeBy` date.\n',
  recentRuns: [],
  stats: { windowDays: 90, runsSelected: 0, runsWithFindings: 0, findingRate: null, findings: 0, dismissed: 0, disputed: 0,
    dismissalRate: null },
  problems: ['Trigger glob config/flags/** matches no file in any repository seen in the last 90 days.'],
}

const at = (id: string, runId?: string) => apiPage(`/review-checks/${id}${runId ? `?run=${runId}` : ''}`, '/review-checks/:checkId',
  <ReviewCheckPage />)

/** The page of one review check (`/review-checks/:id`): what it looks for, who set it, and how it did. */
const meta: Meta = {
  title: 'Review/Check page',
  parameters: { layout: 'fullscreen' },
  beforeEach: serveReviewApi({ 'GET /api/review-checks/:id': onRun }),
}
export default meta

type Story = StoryObj

/** Opened from a run (`?run=`): why the check was selected there and the finding it raised, then its definition and record. */
export const FromARun: Story = { render: () => at('CHK-0087', RUN) }

/** Opened on its own: the instance catalogue's version, with no run context. */
export const InTheCatalogue: Story = {
  beforeEach: serveReviewApi({ 'GET /api/review-checks/:id': inCatalogue }),
  render: () => at('CHK-0087'),
}

/** A new check no run has selected yet, with a problem in its triggers. */
export const NeverRun: Story = {
  beforeEach: serveReviewApi({ 'GET /api/review-checks/:id': neverRun }),
  render: () => at('CHK-0912'),
}

/** An id no layer defines. */
export const NotFound: Story = {
  beforeEach: serveReviewApi({ 'GET /api/review-checks/:id': status(404, { title: 'Not Found', status: 404 }) }),
  render: () => at('CHK-4040'),
}

/** Still loading. */
export const Loading: Story = {
  beforeEach: serveReviewApi({ 'GET /api/review-checks/:id': NEVER }),
  render: () => at('CHK-0087'),
}

/** From a run, on a phone. */
export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, render: () => at('CHK-0087', RUN) }

import type { Meta, StoryObj } from '@storybook/react'
import { userEvent, within } from 'storybook/test'
import type { ActivationHold, PolicyDiffEntry, PolicyLayer } from '../../../api/reviewPolicy'
import { status, type StubRoutes } from '../../../stories/support/stubApi'
import { apiPage, daysAgo, hoursAgo, minutesAgo, serveReviewApi } from '../apiPageSeed'
import { ReviewPolicyPage } from './ReviewPolicyPage'

const layer = (scope: PolicyLayer['scope'], key: string, revision: number, extra: Partial<PolicyLayer>): PolicyLayer => ({
  scope, key, revision, policy: {}, updatedBy: 'elindqvist', updatedAt: daysAgo(6), reason: null, deleted: false, bundle: null, ...extra,
})

const TEAM = layer('team', 'lumen/payments-core', 4, {
  policy: {
    approval: { blockAtLeast: 'major', humanAlwaysFor: ['db/migrations/**', 'src/Ledger/**'] }, maxBotRounds: 3,
    riskTiers: { critical: { reviewers: 4, requiresHuman: true } },
  },
  updatedBy: 'hmartin', updatedAt: hoursAgo(20), reason: 'Ledger changes always need a person after the November reconcile gap',
  bundle: {
    repo: 'lumen/review-layers', path: 'teams/payments-core/policy.yaml', baseRef: 'main', bundleSha: '4be1d20c9a77', pullRequestNumber: 41,
    pullRequestUrl: 'https://github.com/lumen/review-layers/pull/41', branch: 'policy/payments-core-r4', note: null,
  },
})

const LAYERS: PolicyLayer[] = [
  layer('org', 'lumen', 7, { policy: { approval: { blockAtLeast: 'blocker' }, maxBotRounds: 5 }, reason: 'Default for every team' }),
  TEAM,
  layer('team', 'lumen/web-experience', 2, { policy: { approval: { largeSizes: ['XL'] } }, updatedBy: 'druiz', updatedAt: daysAgo(17),
    reason: 'L is normal for us' }),
  layer('team', 'lumen/platform-runtime', 1, { policy: { maxBotRounds: 4 }, updatedBy: 'grao', updatedAt: daysAgo(31) }),
  layer('graph', 'hotfix', 3, { policy: { approval: { humanAlways: true }, reviewers: 2 }, updatedAt: daysAgo(3),
    reason: 'A hotfix always gets a person' }),
]

const REVISIONS: PolicyLayer[] = [
  TEAM,
  { ...TEAM, revision: 3, updatedBy: 'asmith', updatedAt: daysAgo(9), reason: 'Three bot rounds are enough', bundle: null },
  { ...TEAM, revision: 2, updatedBy: 'hmartin', updatedAt: daysAgo(21), reason: 'Block on majors', bundle: null },
  { ...TEAM, revision: 1, updatedBy: 'elindqvist', updatedAt: daysAgo(44), reason: 'Pilot', bundle: null },
]

const DIFF: PolicyDiffEntry[] = [
  { path: 'approval.humanAlwaysFor', before: ['db/migrations/**'], after: ['db/migrations/**', 'src/Ledger/**'] },
  { path: 'maxBotRounds', before: 5, after: 3 },
  { path: 'riskTiers.critical.reviewers', after: 4 },
]

const HOLD: ActivationHold = {
  id: '6d0f3c52-8a1e-4b77-9c20-5b1c6a2f9e10', source: 'policy', suite: 'policy-activation', baselineEvalId: 'ev-2026-12-20-base',
  candidateEvalId: 'ev-2026-12-21-cand',
  state: 'Pending', reason: 'The activation comparison is queued.', liveHash: '91c2ab77', candidateHash: 'e04d129f', at: minutesAgo(1),
}

const ROUTES: StubRoutes = {
  'GET /api/review-policy/layers': LAYERS,
  'GET /api/review-policy/layers/:scope/:key/revisions': REVISIONS,
  'GET /api/review-policy/layers/:scope/:key/diff': DIFF,
  'POST /api/review-policy/preview': {
    hash: '5f0c77e1a2b9', source: 'org+team', warnings: ['riskTiers.critical matches no path in lumen/payments-api.'], policy: {},
    values: [
      { path: 'approval.blockAtLeast', value: 'major', source: 'team', detail: 'lumen/payments-core r4' },
      { path: 'approval.humanAlwaysFor', value: ['db/migrations/**', 'src/Ledger/**'], source: 'team', detail: 'lumen/payments-core r4' },
      { path: 'maxBotRounds', value: 3, source: 'team', detail: 'lumen/payments-core r4' },
      { path: 'approval.largeSizes', value: ['L', 'XL'], source: 'default' },
    ],
    layers: [
      { layer: 'org', key: 'lumen', revision: 7, applied: true }, { layer: 'team', key: 'lumen/payments-core', revision: 4, applied: true },
      { layer: 'repo', key: 'lumen/payments-api', applied: false, detail: 'no policy file' },
    ],
  },
}

const page = () => apiPage('/reviews/policy', '/reviews/policy', <ReviewPolicyPage />)

/** The stored review policy layers (`/reviews/policy`): org, team and workflow overrides, edited as JSON with revisions and a preview. */
const meta: Meta = {
  title: 'Review/Policy',
  parameters: { layout: 'fullscreen' },
  beforeEach: serveReviewApi(ROUTES),
}
export default meta

type Story = StoryObj

const openTeam = async (canvasElement: HTMLElement) => {
  const canvas = within(canvasElement)
  await userEvent.click(await canvas.findByTestId('review-policy-layer-team-lumen/payments-core'))
  await canvas.findByTestId('review-policy-revision-3')
  return canvas
}

/** As it opens: the layers, and an empty editor for a new one. */
export const Layers: Story = { render: page }

/** The payments-core layer in the editor, with its revisions and what changed since one of them. */
export const LayerWithDiff: Story = {
  render: page,
  play: async ({ canvasElement }) => {
    const canvas = await openTeam(canvasElement)
    await userEvent.click(canvas.getByTestId('review-policy-revision-3'))
    await canvas.findByTestId('review-policy-diff-maxBotRounds')
  },
}

/** A save the activation eval gate held: it applies once the comparison passes. */
export const SaveHeld: Story = {
  beforeEach: serveReviewApi({ ...ROUTES, 'PUT /api/review-policy/layers/:scope/:key': HOLD }),
  render: page,
  play: async ({ canvasElement }) => {
    const canvas = await openTeam(canvasElement)
    await userEvent.click(canvas.getByTestId('review-policy-save'))
    await canvas.findByTestId('review-policy-hold')
  },
}

/** A save the server refused: the viewer is not a policy administrator. */
export const SaveRefused: Story = {
  beforeEach: serveReviewApi({
    ...ROUTES,
    'PUT /api/review-policy/layers/:scope/:key': status(403, {
      title: 'Forbidden', status: 403, code: 'review_policy_admin_required',
      detail: 'Writing this team layer needs a policy administrator.',
    }),
  }),
  render: page,
  play: async ({ canvasElement }) => {
    const canvas = await openTeam(canvasElement)
    await userEvent.click(canvas.getByTestId('review-policy-save'))
    await canvas.findByTestId('review-policy-error')
  },
}

/** The preview: what one repository's next run gets, value by value, and the layer that set it. */
export const Preview: Story = {
  render: page,
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement)
    await userEvent.type(await canvas.findByTestId('review-policy-preview-repo'), 'lumen/payments-api')
    await userEvent.click(canvas.getByTestId('review-policy-preview-run'))
    await canvas.findByTestId('review-policy-preview-result')
  },
}

/** No layer stored: every run gets the built-in defaults. */
export const Empty: Story = {
  beforeEach: serveReviewApi({ ...ROUTES, 'GET /api/review-policy/layers': [] }),
  render: page,
}

/** The layers could not be read. */
export const LoadError: Story = {
  beforeEach: serveReviewApi({ ...ROUTES, 'GET /api/review-policy/layers': status(403,
    { title: 'Only reviewers of lumen may read its policy.' }) }),
  render: page,
}

/** The layers on a phone. */
export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, render: page }

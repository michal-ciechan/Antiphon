import type { Meta, StoryObj } from '@storybook/react'
import { userEvent, within } from 'storybook/test'
import type { CapNotice, TriggerRule, TriggerRuleOrigin, TriggerRuleSettings } from '../../../api/reviewEngine'
import { status, type StubRoutes } from '../../../stories/support/stubApi'
import { apiPage, daysAgo, hoursAgo, minutesAgo, serveReviewApi } from '../apiPageSeed'
import { runIdFor } from '../fake/seed'
import { CapBanner } from './CapBanner'
import { ReviewReposPage } from './ReviewReposPage'
import { MyReviewSettingsPage, ReviewTriggerCoveragePage, ReviewTriggerRulePage } from './ReviewTriggerPages'

const DEFAULTS: TriggerRuleOrigin = { scope: 'Instance', key: 'default', source: 'default' }
const ORG: TriggerRuleOrigin = { scope: 'Org', key: 'lumen', source: 'database', revision: 5 }

const rule = (origin: TriggerRuleOrigin, settings: TriggerRuleSettings, extra: Partial<TriggerRule> = {}): TriggerRule => ({
  origin, settings, updatedBy: 'elindqvist', updatedAt: daysAgo(4), deleted: false, ...extra,
})

const INHERITED = {
  effective: { start: 'Auto', updates: 'Auto', includeDrafts: false, updateDebounceSeconds: 120, skipAuthors: ['renovate[bot]'],
    baseMoved: 'Off' } satisfies TriggerRuleSettings,
  provenance: { start: ORG, updates: ORG, includeDrafts: DEFAULTS, updateDebounceSeconds: DEFAULTS, skipAuthors: ORG, baseMoved: DEFAULTS },
  locks: { baseMoved: ORG },
}

const ORG_RULE = rule(ORG, {
  start: 'Auto', updates: 'Auto', skipAuthors: ['renovate[bot]'], maxRunsPerDay: 120, maxUsdPerDay: 80, notifyAtPercent: [75, 90],
  notify: { channel: 'slack:C0REVIEWS', users: ['elindqvist'] },
  paths: [{ match: ['docs/**', '*.md'], start: 'Off' }], lockedFields: ['baseMoved'], baseMoved: 'Off',
}, { runsToday: 96, roundsToday: 171, spentTodayUsd: 61.4 })

const MY_RULE = rule({ scope: 'User', key: 'asmith', source: 'database', revision: 2 },
  { updates: 'Command', appliesTo: 'authors', reason: 'I push in small steps' }, { updatedBy: 'asmith' })

/** `before`: what the revision before it had. */
const ruleRoutes = (saved: TriggerRule, before: TriggerRuleSettings): StubRoutes => ({
  'GET /api/review-triggers/rules/:scope/:key': saved,
  'GET /api/review-triggers/rules/:scope/:key/inherited': INHERITED,
  'GET /api/review-triggers/rules/:scope/:key/revisions': [saved, { ...saved, settings: before, origin: { ...saved.origin, revision: 1 },
    updatedAt: daysAgo(30) }],
  'GET /api/review-triggers/rules/:scope/:key/overrides': [],
  'GET /api/review-triggers/caps': [],
})

const notice = (extra: Partial<CapNotice>): CapNotice => ({
  id: 'cap-org', capKind: 'runs', scope: 'Org', key: 'lumen', label: 'lumen', event: 'reached', threshold: null, limit: 120, used: 120,
  window: 'day', windowStart: hoursAgo(9),
  resetsAt: '2026-12-22T00:00:00Z', blocked: 3, firstRepo: 'lumen/payments-api', firstPr: 625, firstRunId: runIdFor(625),
  createdAt: minutesAgo(50), skipped: [], text: '', ...extra,
})

const CAPS: CapNotice[] = [
  notice({
    skipped: [
      { repo: 'lumen/payments-api', pr: 625, headSha: 'a91be60f21', at: minutesAgo(50) },
      { repo: 'lumen/web-portal', pr: 2310, headSha: '77c0e1f2a9', at: minutesAgo(32) },
      { repo: 'lumen/antiphon', pr: 1853, headSha: '4be1d20c9a', at: minutesAgo(8) },
    ],
  }),
  notice({ id: 'cap-team', scope: 'Team', key: 'lumen/payments-core', label: 'lumen/payments-core', capKind: 'usd', event: 'warning',
    threshold: '90%', limit: 50, used: 45.6, blocked: 0 }),
]

const rulePage = (path: string) => apiPage(path, '/reviews/rules/:scope', <ReviewTriggerRulePage />)
const repos = () => apiPage('/reviews/repos', '/reviews/repos', <ReviewReposPage />)

/** The automatic review pages Review/Trigger policy does not show: a rule on its own page, your own settings, and the daily caps. */
const meta: Meta = {
  title: 'Review/Trigger pages',
  parameters: { layout: 'fullscreen' },
}
export default meta

type Story = StoryObj

/** An organisation's rule (`/reviews/rules/org?key=lumen`): when reviews start, the daily caps, and who is told. */
export const OrgRule: Story = { beforeEach: serveReviewApi(ruleRoutes(ORG_RULE,
  { start: 'Command', updates: 'Command', skipAuthors: ['renovate[bot]'] })), render: () => rulePage('/reviews/rules/org?key=lumen') }

/** The same rule, scrolled to its history: revision 1 told a wider group. */
export const OrgRuleHistory: Story = {
  beforeEach: serveReviewApi(ruleRoutes(ORG_RULE, {
    start: 'Command', updates: 'Command', skipAuthors: ['renovate[bot]'], notifyAtPercent: [90], notify: { users: ['asmith', 'hmartin'] },
    selector: { topic: 'payments', layerTeam: 'lumen/payments-core' },
  })),
  render: () => rulePage('/reviews/rules/org?key=lumen'),
  play: async ({ canvasElement }) => {
    (await within(canvasElement).findByRole('heading', { name: 'Revisions' })).scrollIntoView()
  },
}

/** A rule link without a key. */
export const RuleLinkBroken: Story = { beforeEach: serveReviewApi(), render: () => rulePage('/reviews/rules/repo') }

/** Your own settings (`/reviews/settings`): how people are shown, and when your pull requests are reviewed. */
export const MySettings: Story = {
  beforeEach: serveReviewApi(ruleRoutes(MY_RULE, { updates: 'Off', appliesTo: 'authors' })),
  render: () => apiPage('/reviews/settings', '/reviews/settings', <MyReviewSettingsPage />),
}

/** Your own settings on a phone. */
export const MySettingsOnPhone: Story = { ...MySettings, globals: { viewport: { value: 'iphone12' } } }

/** A reached cap with the pull requests it skipped, and a team near its own. */
export const Caps: Story = {
  beforeEach: serveReviewApi({ 'GET /api/review-triggers/caps': CAPS }),
  render: () => apiPage('/', '/', <CapBanner />),
}

/** No repository is enrolled. */
export const ReposEmpty: Story = { beforeEach: serveReviewApi({ 'GET /api/review-triggers/repos': [] }), render: repos }

/** The repositories could not be read. */
export const ReposError: Story = {
  beforeEach: serveReviewApi({ 'GET /api/review-triggers/repos': status(500, { title: 'The trigger store did not answer.' }) }),
  render: repos,
}

const TEAM: TriggerRuleOrigin = { scope: 'Team', key: 'lumen/payments-core', source: 'database', revision: 3 }
const LEDGER: TriggerRuleOrigin = { scope: 'Repo', key: '88', displayName: 'lumen/ledger', source: 'database', revision: 2 }
const OPTED_OUT = { result: 'Ignore', reason: 'Team review requests are off (repo lumen/ledger)', decidingRule: LEDGER }

/** GitHub #397: a repo that was unenrolled and ignores its team's review requests, with Explain open on one of its pull requests. */
export const RepoOptedOut: Story = {
  beforeEach: serveReviewApi({
    ...ruleRoutes(rule(LEDGER, { start: 'Off', reviewRequests: 'off' }), {}),
    'GET /api/review-triggers/repos': ({ url }: { url: URL }) => url.searchParams.get('state') !== 'seen' ? [] : [
      { repositoryId: '88', fullName: 'lumen/ledger', owner: 'lumen', source: 'database', prEvents7d: 31, lastEventAt: minutesAgo(14),
        layerTeam: 'lumen/payments-core', layerTeamSource: '.github/CODEOWNERS' },
    ],
    'GET /api/review-triggers/decisions': [],
    'POST /api/review-triggers/explain': {
      result: 'Ignore', reason: 'Repo is not enrolled', needsChangedPaths: false,
      effective: { start: 'Auto', updates: 'Auto', includeDrafts: false, skipAuthors: ['renovate[bot]'], reviewRequests: 'off', reviewRequestSource: 'manual' },
      provenance: { start: TEAM, updates: TEAM, includeDrafts: DEFAULTS, skipAuthors: ORG, reviewRequests: LEDGER, reviewRequestSource: TEAM },
      locks: { start: TEAM }, blocked: [{ field: 'start', lock: TEAM, attempt: LEDGER }],
      contributions: [
        rule(ORG, { start: 'Command', updates: 'Command', skipAuthors: ['renovate[bot]'] }),
        rule(TEAM, { start: 'Auto', updates: 'Auto', reviewRequestSource: 'manual', lockedFields: ['start'] }),
        rule(LEDGER, { start: 'Off', reviewRequests: 'off' }),
      ],
      requests: {
        teamRequest: OPTED_OUT, codeOwnersRequest: OPTED_OUT, mention: { result: 'StartRun', reason: 'Review requested by command' },
        startLock: "start is locked by the team rule lumen/payments-core; the repo rule's start: off is ignored",
      },
    },
  }),
  render: () => apiPage('/reviews/repos', '/reviews/repos', <ReviewReposPage />),
  play: async ({ canvasElement }) => {
    const page = within(canvasElement)
    await userEvent.click(await page.findByRole('tab', { name: 'Seen' }))
    await userEvent.click(await page.findByRole('button', { name: 'Decisions and explain' }))
    await userEvent.type(await page.findByRole('textbox', { name: 'PR number' }), '91')
    await userEvent.click(page.getByRole('button', { name: 'Explain PR' }))
  },
}

/** Every event was understood. */
export const CoverageEmpty: Story = {
  beforeEach: serveReviewApi({ 'GET /api/review-triggers/coverage': [] }),
  render: () => apiPage('/reviews/coverage', '/reviews/coverage', <ReviewTriggerCoveragePage />),
}

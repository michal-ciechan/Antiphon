import type { Meta, StoryObj } from '@storybook/react'
import type { AvatarUploadDto, PersonGateDto, PersonProfileDto } from '../../api/people'
import type { CostReport, CostRow } from '../../api/reviewCosts'
import type { ReviewRunListResult } from '../../api/reviewEngine'
import { status, type StubCall, type StubRoutes } from '../../stories/support/stubApi'
import { apiPage, daysAgo, hoursAgo, ME, PEOPLE, profileOf, serveReviewApi, STORY_NOW } from '../review/apiPageSeed'
import { createSeed, runIdFor } from '../review/fake/seed'
import { PeoplePage } from './PeoplePage'
import { PersonProfilePage } from './PersonProfilePage'

/** A drawn stand-in for an uploaded picture. */
const picture = (fill: string) =>
  `data:image/svg+xml,${encodeURIComponent(`<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64">`
    + `<rect width="64" height="64" fill="${fill}"/>`
    + '<circle cx="32" cy="25" r="11" fill="#fff"/><path d="M10 62a22 22 0 0 1 44 0z" fill="#fff"/></svg>')}`

const UPLOADS: AvatarUploadDto[] = [
  { login: 'lnovak', status: 'Pending', size: 48_200, uploadedBy: 'lnovak', uploadedAt: hoursAgo(3), url: picture('#4c6ef5') },
  { login: 'icosta', status: 'Pending', size: 91_700, uploadedBy: 'icosta', uploadedAt: hoursAgo(26), url: picture('#e8590c') },
]

const RUNS = createSeed(Date.parse(STORY_NOW)).runs
const runsOf = (login: string): ReviewRunListResult => {
  const items = RUNS.filter((r) => r.subject.authorLogin === login && r.status !== 'Merged' && r.status !== 'Closed')
  return { items, total: items.length }
}

const gate = (n: number, title: string, kind: string, extra: Partial<PersonGateDto> = {}): PersonGateDto => ({
  runId: runIdFor(n), gateId: `gate-${n}`, kind, repo: 'lumen/payments-api', prNumber: n, title,
  url: `https://github.com/lumen/payments-api/pull/${n}`,
  assigneeLogin: null, teamKey: 'payments-core', ageWorkingMinutes: 45, slaWorkingMinutes: 240, slaState: 'Ok', ...extra,
})

const HUGO: PersonProfileDto = {
  ...profileOf('hmartin'),
  identities: [
    { kind: 'code-host', provider: 'GitHub', handle: 'hmartin', url: 'https://github.com/hmartin' },
    { kind: 'chat', provider: 'Slack', handle: '@hugo.martin', url: null },
  ],
  reviewing: [
    gate(612, 'Refunds: idempotency keys and partial refunds', 'ReviewGate', { assigneeLogin: 'hmartin', ageWorkingMinutes: 216,
      slaState: 'Warn' }),
    gate(609, 'Drop legacy settlement_v1 table', 'ApprovalGate', { assigneeLogin: 'hmartin', ageWorkingMinutes: 336,
      slaState: 'Breached' }),
    gate(618, 'Ledger: reconcile partial refunds nightly', 'DisputedFindings', { assigneeLogin: 'hmartin', ageWorkingMinutes: 72 }),
  ],
  prsWaiting: [gate(617, 'Hotfix: correct VAT rounding on invoices', 'ApprovalGate',
    { assigneeLogin: 'asmith', ageWorkingMinutes: 366, slaState: 'Breached' })],
}

const ALICE: PersonProfileDto = {
  ...profileOf('asmith'), canEdit: true, chosenAlias: 'ALI', shortAlias: 'ALI', pendingUploadUrl: picture('#2b8a3e'),
  prsWaiting: [gate(612, 'Refunds: idempotency keys and partial refunds', 'ReviewGate',
    { assigneeLogin: 'hmartin', ageWorkingMinutes: 216, slaState: 'Warn' })],
}

const costRow = (key: string, pullRequests: number, rounds: number, costUsd: number): CostRow => ({
  key, bot: false, pullRequests, rounds, roundsPerPrMedian: rounds / pullRequests, roundsPerPrMax: 4, costUsd,
  costPerPr: costUsd / pullRequests, costPerRound: costUsd / rounds,
  botOnlyRounds: 1, pushRounds: rounds - pullRequests, commandRounds: 0, otherRounds: pullRequests, rapidFollowUps: 1,
  findingsRaised: rounds * 2, findingsFixed: rounds,
  findingsRaisedPerRound: 2, findingsFixedPerRound: 1, limitRounds: 0, supersededCostUsd: 0, roundsPerPr: [], runs: [],
})
const COSTS: CostReport = {
  by: 'authors', since: daysAgo(30), until: STORY_NOW, teamBy: 'author', rapidMinutes: 30, bots: true, team: null, repo: null,
  truncated: false,
  total: costRow('total', 9, 18, 15.6), rows: [],
}

const ROUTES: StubRoutes = {
  'GET /api/avatars/uploads': UPLOADS,
  'GET /api/people/:login': ({ params }: StubCall) =>
    (params.login === 'hmartin' ? HUGO : params.login === 'asmith' ? ALICE : profileOf(params.login)),
  'GET /api/review-costs/authors': { ...COSTS, rows: [costRow('hmartin', 5, 7, 6.42), costRow('asmith', 4, 11, 9.18)] },
  'GET /api/review-runs': ({ url }: StubCall) => runsOf(url.searchParams.get('q')?.replace('author:', '') ?? ''),
}
const asOperator: StubRoutes = { ...ROUTES, 'GET /api/me': { ...ME, login: 'elindqvist', displayName: 'Erik Lindqvist', isOperator: true } }

const people = () => apiPage('/people', '/people', <PeoplePage />)
const person = (login: string) => apiPage(`/people/${login}`, '/people/:login', <PersonProfilePage />)

/** Everyone (`/people`) and one person (`/people/:login`). */
const meta: Meta = {
  title: 'Pages/People',
  parameters: { layout: 'fullscreen' },
  beforeEach: serveReviewApi(ROUTES),
}
export default meta

type Story = StoryObj

/** What an operator sees: two pictures waiting for approval, the reserved icons, and everyone. */
export const EveryoneAsOperator: Story = { beforeEach: serveReviewApi(asOperator), render: people }

/** Nobody has signed in yet, and nothing waits for approval. */
export const EveryoneEmpty: Story = {
  beforeEach: serveReviewApi({ ...asOperator, 'GET /api/people': [], 'GET /api/avatars/uploads': [] }),
  render: people,
}

/** The viewer may not list people. */
export const EveryoneError: Story = {
  beforeEach: serveReviewApi({
    ...ROUTES, 'GET /api/people': status(403, { title: 'Only operators may list people.' }),
    'GET /api/avatars/uploads': status(403, { title: 'Only operators may list uploaded pictures.' }),
  }),
  render: people,
}

/** Everyone, on a phone. */
export const EveryoneOnPhone: Story = { ...EveryoneAsOperator, globals: { viewport: { value: 'iphone12' } } }

/** Someone else: three gates wait on Hugo Martin, one of them past its SLA, and one of Hugo's own pull requests waits on Alice. */
export const SomeoneBusy: Story = { render: () => person('hmartin') }

/** Your own profile: the avatar and name editor, with an uploaded picture waiting for an operator. */
export const YourOwn: Story = { render: () => person('asmith') }

/** A login seen only in review data: no profile, no team, nothing waiting. */
export const NotSignedInYet: Story = {
  beforeEach: serveReviewApi({ ...ROUTES, 'GET /api/review-runs': { items: [], total: 0 } }),
  render: () => person('contractor-04'),
}

/** The profile could not be read. */
export const ProfileError: Story = {
  beforeEach: serveReviewApi({ ...ROUTES, 'GET /api/people/:login': status(404, { title: 'No such person.' }) }),
  render: () => person('nobody'),
}

/** Someone else, on a phone. */
export const SomeoneBusyOnPhone: Story = { ...SomeoneBusy, globals: { viewport: { value: 'iphone12' } } }

/** The people the stories use, for checking an avatar at every size: see also Review/People and gates. */
export const EveryoneAsMember: Story = {
  beforeEach: serveReviewApi({ ...ROUTES, 'GET /api/people': PEOPLE, 'GET /api/avatars/uploads': status(403,
    { title: 'Only operators may list uploaded pictures.' }) }),
  render: people,
}

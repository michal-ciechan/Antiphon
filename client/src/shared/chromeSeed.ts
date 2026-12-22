import { QueryClient } from '@tanstack/react-query'
import type { ByoaAuthModeDto } from '../api/byoa'
import type { AvatarConfigDto, PersonDto, PersonProfileDto } from '../api/people'
import type { ReviewAuthStatusDto } from '../api/reviewAuth'
import type { ReviewViewerDto, ReviewViewerIdentitiesDto } from '../api/reviewEngine'
import type { MeDto, NeedsMeCountDto } from '../api/teamHome'
import { FAKE_PEOPLE } from '../features/review/fake/seed'
import type { StubRoutes } from '../stories/support/stubApi'

/**
 * Story data for the app chrome (the header's badge, user menu and avatars), shared by the stories of every page that shows people.
 * The people are the review fake's. Dates are fixed.
 */

const SEEN = '2026-12-21T16:40:00Z'

/** A fresh query client per story: no retries, no polling, no refetch on focus. */
export function storyClient(): QueryClient {
  return new QueryClient({
    defaultOptions: { queries: { retry: false, refetchInterval: false, refetchOnWindowFocus: false }, mutations: { retry: false } },
  })
}

const ICONS: Record<string, string> = { hmartin: 'fox', ksato: 'octopus', druiz: 'parrot' }

export const STORY_PEOPLE: PersonDto[] = FAKE_PEOPLE.map((p) => ({
  login: p.login, displayName: p.name, isOperator: p.login === 'asmith', identitySource: 'code-host sign-in', lastSeenAt: SEEN,
  shortAlias: null, avatarIcon: ICONS[p.login] ?? null,
  avatar: p.service
    ? { kind: 'icon', icon: 'robot', url: null, source: 'auto' }
    : ICONS[p.login]
      ? { kind: 'icon', icon: ICONS[p.login], url: null, source: 'chosen' }
      : { kind: 'alias', icon: null, url: null, source: 'alias' },
}))

export const AVATAR_CONFIG: AvatarConfigDto = {
  style: 'Icon', display: 'auto', uploadsNeedApproval: true, maxUploadBytes: 262_144, maxUploadPixels: 512, serviceAccountIcon: 'robot',
  icons: [
    { key: 'fox', name: 'Fox', tags: ['animal'] },
    { key: 'octopus', name: 'Octopus', tags: ['animal', 'sea'] },
    { key: 'parrot', name: 'Parrot', tags: ['animal', 'bird'] },
    { key: 'robot', name: 'Robot', tags: ['machine'] },
  ],
  reserved: [],
}

/** One person's profile, for the avatar's hover card. */
export function storyProfile(login: string): PersonProfileDto {
  const person = FAKE_PEOPLE.find((p) => p.login === login)
  return {
    login, displayName: person?.name ?? null, shortAlias: login.slice(0, 2).toUpperCase(), chosenAlias: null,
    avatarIcon: ICONS[login] ?? null,
    known: person !== undefined, isOperator: login === 'asmith', email: `${login}@lumen.example`, teams: [...(person?.teams ?? [])],
    identitySource: 'code-host sign-in', lastSeenAt: SEEN, timeZone: 'Europe/London',
    identities: [
      { kind: 'code-host', provider: 'GitHub', handle: login, url: null },
      { kind: 'chat', provider: 'Slack', handle: `@${login}`, url: null },
    ],
    reviewing: [], prsWaiting: [], canEdit: false,
  }
}

export const SIGNED_IN: ReviewAuthStatusDto = {
  mode: 'GitHub', signedIn: true, login: 'asmith', displayName: 'Alice Smith', gatewayMode: 'sign-in',
}
export const NO_SIGN_IN: ReviewAuthStatusDto = { mode: 'None', signedIn: false, login: null, displayName: null, gatewayMode: 'direct' }

export const VIEWER: ReviewViewerDto = {
  login: 'asmith', displayName: 'Alice Smith', teams: ['payments-core'], identity: 'asmith', loginSource: 'code-host sign-in',
}
export const IDENTITIES: ReviewViewerIdentitiesDto = { identity: 'asmith', canEdit: false, items: [] }

/** Behind a company proxy: the identity is an e-mail, mapped to a GitHub login the person saved, and may change. */
export const PROXY_VIEWER: ReviewViewerDto = {
  login: 'asmith', displayName: null, teams: ['payments-core'], identity: 'alice.smith@lumen.example', loginSource: 'user',
}
export const PROXY_IDENTITIES: ReviewViewerIdentitiesDto = {
  identity: 'alice.smith@lumen.example', canEdit: true, items: [{ host: 'github', login: 'asmith', updatedAt: '2026-12-10T09:00:00Z' }],
}

export const ME: MeDto = {
  login: 'asmith', displayName: 'Alice Smith', isOperator: true, teams: ['payments-core', 'lumen/payments-core'], isBootstrapAdmin: false,
}

/** The header badge's count. */
export function needsMeCount(count: number): NeedsMeCountDto {
  const newest = count === 0 ? [] : [{ id: 'gate:g1', title: 'payments-api #612: Split the ledger writer', link: '/reviews/r1',
    since: SEEN }]
  return { count, fleetCount: 0, ids: Array.from({ length: count }, (_, i) => `gate:g${i + 1}`), newest }
}

export const BYOA_AUTH: ByoaAuthModeDto = {
  mode: 'sign-in', keyHeader: 'X-Antiphon-Api-Key', keyEnvironmentVariable: 'ANTIPHON_API_KEY', keysReachApp: true, deviceFlowCommand: null,
  tokenHeader: 'Authorization', tokenEnvironmentVariable: 'ANTIPHON_TOKEN', baseUrl: 'https://antiphon.example', viewerLogin: 'asmith',
  keyAuthenticated: false,
}

/** The answers every page with people on it asks for: who is known and how avatars look. */
export const PEOPLE_ROUTES: StubRoutes = {
  'GET /api/people': STORY_PEOPLE,
  'GET /api/avatars': AVATAR_CONFIG,
  'GET /api/people/:login': ({ params }: { params: Record<string, string> }) => storyProfile(params.login),
}

/** The answers the header asks for on every page: signed in as Alice with four things waiting. */
export const CHROME_ROUTES: StubRoutes = {
  ...PEOPLE_ROUTES,
  'GET /api/needs-me/count': needsMeCount(4),
  'GET /api/review-auth/status': SIGNED_IN,
  'GET /api/review-me': VIEWER,
  'GET /api/me': ME,
  'GET /api/me/identities': IDENTITIES,
  'GET /api/byoa/auth': BYOA_AUTH,
}

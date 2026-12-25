import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { createElement, useState, type ReactElement } from 'react'
import { MemoryRouter, Route, Routes } from 'react-router'
import type { AvatarConfigDto, AvatarIconDto, PersonDto, PersonProfileDto } from '../../api/people'
import type { ReviewViewerDto } from '../../api/reviewEngine'
import type { MeDto } from '../../api/teamHome'
import { stubApi, type StubCall, type StubRoutes } from '../../stories/support/stubApi'
import type { ReviewPreferences } from './deck/deckApi'
import { FAKE_PEOPLE } from './fake/seed'
import { forceReviewApiMode } from './reviewApi'

/**
 * Story support for the review and people pages that read `/api` themselves: the people, their avatars and the viewer (Alice Smith),
 * and `apiPage` / `serveReviewApi`, which put a page on its route and answer its calls. The in-memory fake's stories use ReviewStoryShell.
 */

/** Every date in these stories is around this moment. */
export const STORY_NOW = '2026-12-21T09:30:00Z'

/** An ISO time `minutes` before STORY_NOW. */
export const minutesAgo = (minutes: number) => new Date(Date.parse(STORY_NOW) - minutes * 60_000).toISOString()
export const hoursAgo = (hours: number) => minutesAgo(hours * 60)
export const daysAgo = (days: number) => minutesAgo(days * 24 * 60)

const ICON_BY_LOGIN: Record<string, string> = {
  asmith: 'fox', hmartin: 'badger', cwei: 'panda', ksato: 'otter', lnovak: 'owl', bokafor: 'turtle', elindqvist: 'whale', grao: 'parrot',
  jweber: 'hedgehog', druiz: 'butterfly', fhaddad: 'cactus', icosta: 'pineapple',
}

const icon = (key: string, tags: string[]): AvatarIconDto => ({ key, name: key[0].toUpperCase() + key.slice(1), tags })

const ICONS: AvatarIconDto[] = [
  icon('robot', ['machine', 'bot']),
  ...['fox', 'badger', 'panda', 'otter', 'owl', 'turtle', 'whale', 'parrot', 'hedgehog', 'butterfly', 'cat', 'octopus', 'penguin', 'koala',
    'sloth', 'dolphin', 'bat', 'bear', 'beaver'].map((key) => icon(key, ['animal'])),
  ...['cactus', 'mushroom'].map((key) => icon(key, ['plant'])),
  ...['pineapple', 'avocado', 'broccoli'].map((key) => icon(key, ['food'])),
  ...['rocket', 'balloon', 'anchor', 'kite'].map((key) => icon(key, ['travel'])),
  ...['teapot', 'compass', 'guitar', 'umbrella', 'key', 'bell', 'books', 'camera'].map((key) => icon(key, ['object'])),
]

export const AVATARS: AvatarConfigDto = {
  style: 'Icon',
  display: 'auto',
  uploadsNeedApproval: true,
  maxUploadBytes: 262_144,
  maxUploadPixels: 512,
  serviceAccountIcon: 'robot',
  icons: ICONS,
  reserved: [
    { key: 'robot', note: 'Service accounts', reservedBy: 'elindqvist', reservedAt: daysAgo(40) },
    { key: 'rocket', note: 'Release train', reservedBy: 'elindqvist', reservedAt: daysAgo(12) },
  ],
}

/** The twelve people of the review fake, with chosen and assigned icons. Erik Lindqvist is the operator. */
export const PEOPLE: PersonDto[] = FAKE_PEOPLE.filter((p) => !p.service).map((p, i) => ({
  login: p.login,
  displayName: p.name,
  isOperator: p.login === 'elindqvist',
  identitySource: 'code-host sign-in',
  lastSeenAt: hoursAgo(1 + i * i * 3),
  shortAlias: p.name.split(' ').map((w) => w[0]).join(''),
  avatarIcon: ICON_BY_LOGIN[p.login],
  avatar: { kind: 'icon', icon: ICON_BY_LOGIN[p.login], url: null, source: i % 3 === 0 ? 'chosen' : 'auto' },
}))

/** A person's profile with nothing waiting: the hover card's answer, and the base of the profile page's stories. */
export function profileOf(login: string): PersonProfileDto {
  const person = PEOPLE.find((p) => p.login === login)
  const teams = FAKE_PEOPLE.find((p) => p.login === login)?.teams ?? []
  return {
    login,
    displayName: person?.displayName ?? null,
    shortAlias: person?.shortAlias ?? login.slice(0, 2).toUpperCase(),
    chosenAlias: null,
    avatarIcon: person?.avatarIcon ?? null,
    known: !!person,
    isOperator: person?.isOperator ?? false,
    email: person ? `${login}@lumen.example` : null,
    teams: teams.map((t) => `lumen/${t}`),
    identitySource: person?.identitySource ?? null,
    lastSeenAt: person?.lastSeenAt ?? null,
    timeZone: person ? 'Europe/Dublin' : null,
    identities: person ? [{ kind: 'code-host', provider: 'GitHub', handle: login, url: `https://github.com/${login}` }] : [],
    reviewing: [],
    prsWaiting: [],
    canEdit: false,
    avatar: person?.avatar ?? null,
    pendingUploadUrl: null,
  }
}

export const ME: MeDto = {
  login: 'asmith', displayName: 'Alice Smith', isOperator: false, teams: ['lumen/payments-core'], isBootstrapAdmin: false,
}
export const VIEWER: ReviewViewerDto = {
  login: 'asmith', displayName: 'Alice Smith', teams: ['payments-core'], maySaveInstanceWorkflow: true,
}
const PREFERENCES: ReviewPreferences = { login: 'asmith', deckGeneration: null, updatedAt: null, summaryLayout: null, peopleDisplay: null }

/** What every page asks for: the people and their avatars, and who is looking. */
const COMMON: StubRoutes = {
  'GET /api/me': ME,
  'GET /api/review-me': VIEWER,
  'GET /api/people': PEOPLE,
  'GET /api/people/:login': (call: StubCall) => profileOf(call.params.login),
  'GET /api/avatars': AVATARS,
  'GET /api/review-preferences': PREFERENCES,
}

/** A story's `beforeEach`: the review pages on the HTTP API with `routes` answered first, then the people and the viewer. */
export function serveReviewApi(routes: StubRoutes = {}) {
  return () => {
    forceReviewApiMode('http')
    // The pages say "5 minutes ago" against Date.now(): while the story shows, it runs from STORY_NOW, so the fixed dates keep their ages.
    const realNow = Date.now
    const behind = realNow() - Date.parse(STORY_NOW)
    const storyNow = () => realNow() - behind
    Date.now = storyNow
    const restoreFetch = stubApi({ ...routes, ...Object.fromEntries(Object.entries(COMMON).filter(([key]) => !(key in routes))) })
    return () => {
      restoreFetch()
      if (Date.now === storyNow) Date.now = realNow
      // The neighbouring stories run on the in-memory fake (ReviewStoryShell).
      forceReviewApiMode('fake')
    }
  }
}

function ApiPage({ path, route, page }: { path: string; route: string; page: ReactElement }) {
  const [client] = useState(() => new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } }))
  const routes = createElement(Routes, null, createElement(Route, { path: route, element: page }),
    createElement(Route, { path: '*', element: null }))
  return createElement(QueryClientProvider, { client }, createElement(MemoryRouter, { initialEntries: [path] }, routes))
}

/** `page` at `path`, on its App.tsx `route`, with a fresh query client. */
export const apiPage = (path: string, route: string, page: ReactElement) => createElement(ApiPage, { path, route, page })

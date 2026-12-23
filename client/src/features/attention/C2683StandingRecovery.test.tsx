import { defaultScheduler, notifyManager, type QueryClient } from '@tanstack/react-query'
import { act, fireEvent, screen, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { agentKeys } from '../../api/agents'
import { attentionKeys, type AttentionItemDto } from '../../api/attention'
import { teamHomeKeys } from '../../api/teamHome'
import { SuggestionContext } from '../../shared/suggestions'
import { agentTaskEnvelope } from '../../test/agentTaskEnvelope'
import { server } from '../../test/mocks/server'
import { renderWithProviders, settleQueries } from '../../test/utils'
import { HomePage } from '../home/HomePage'
import { NeedsMePane } from '../teamHome/NeedsMePane'

vi.mock('../agents/FilesReviewPanel', () => ({ FilesReviewPanel: () => null }))
vi.mock('../agents/SessionTranscriptPanel', () => ({ SessionTranscriptPanel: () => null }))

const now = '2026-12-23T12:00:00Z'
const action = 'Native conversation history missing: held, not retried. Restore and verify the original history, then choose Retry after repair.'
const ids = Array.from({ length: 7 }, (_, i) => '0713b081-10b8-4ec2-8ebd-296e885b38f' + i)
const native = ids[0]
const url = (id: string) => '/agents?agent=' + id

function history(): AttentionItemDto[] {
  return Array.from({ length: 874 }, (_, i) => ({
    kind: 'StandingContinuityDecision', severity: 'Error', taskId: null, sessionId: null,
    agentId: i === 858 || i === 0 ? native : '22222222-0000-4000-8000-' + String(i).padStart(12, '0'),
    conditionKey: i === 858 ? 'standing-recovery:' + native.replaceAll('-', '') : null,
    messageId: null, title: i === 858 ? 'School' : 'History ' + i, headline: i === 858 ? action : 'Earlier decision ' + i,
    evidence: '', sinceUtc: new Date(Date.parse(now) - (874 - i) * 1000).toISOString(), subtreeCostUsd: null, actions: ['OpenAgent'],
  }))
}

const original = { media: window.matchMedia, url: location.href, state: window.history.state }
let stored: [string, string][]

beforeEach(() => {
  stored = Object.entries(localStorage)
  localStorage.clear()
  vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
})
afterEach(() => {
  window.matchMedia = original.media
  window.history.replaceState(original.state, '', original.url)
  localStorage.clear()
  for (const [key, value] of stored) localStorage.setItem(key, value)
  vi.useRealTimers()
})

// Only this query can settle while the other page requests are held open.
async function refresh(client: QueryClient, key: readonly string[], ms: number) {
  notifyManager.setScheduler(queueMicrotask)
  try {
    await act(async () => {
      if (ms) vi.advanceTimersByTime(ms)
      await new Promise<void>((resolve) => {
        const idle = () => client.getQueryState(key)?.fetchStatus !== 'fetching'
        if (idle()) return resolve()
        const unsubscribe = client.getQueryCache().subscribe(() => {
          if (idle()) {
            unsubscribe()
            resolve()
          }
        })
      })
      expect(client.getQueryState(key)?.status).toBe('success')
    })
  } finally {
    notifyManager.setScheduler(defaultScheduler)
  }
}

function links() {
  return [...document.querySelectorAll<HTMLAnchorElement>('a[href^="/agents?agent="]')]
    .filter((a) => a.textContent?.includes(action) && ids.some((id) => a.getAttribute('href') === url(id)))
}

function expectBefore(link: HTMLElement, next: HTMLElement) {
  expect(link).toBeVisible()
  expect(link.compareDocumentPosition(next) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
}

it('C2683_cockpit', async () => {
  window.history.replaceState(null, '', '/cockpit')
  localStorage.setItem('antiphon-home-project', JSON.stringify('c:\\healthy'))
  const healthy = {
    id: 'aaaaaaaa-1111-4000-8000-000000000000', name: 'Healthy', slug: 'healthy', workingDirectory: 'C:\\healthy',
    status: 'Idle', alwaysOn: true, details: '', persistentSessionId: null, liveSession: null, queueLength: 0,
    modelLevel: 'High', createdAt: now, updatedAt: now, assignmentPolicy: 'AutoPick', working: false,
  }
  const affected = ids.map((id, i) => ({ ...healthy, id, name: 'School ' + i, slug: 'school-' + i,
    workingDirectory: 'C:\\other', status: 'Failed', standingRecovery: action }))
  for (const mobile of [false, true]) {
    window.matchMedia = (query) => ({
      ...original.media(query), matches: mobile && query === '(max-width: 48em)', media: query,
      addListener: vi.fn(), removeListener: vi.fn(), addEventListener: vi.fn(), removeEventListener: vi.fn(),
    })
    let release!: () => void
    const held = new Promise<void>((resolve) => { release = resolve })
    let agents = [healthy]
    let reads = 0
    let rows = history()
    server.use(
      http.get('/api/agents', () => { reads++; return HttpResponse.json(agents) }),
      http.get('/api/attention', async () => {
        await held
        return HttpResponse.json({ generatedAt: now, runnerConsulted: true, items: rows })
      }),
      http.get('/api/agent-tasks', async () => { await held; return HttpResponse.json(agentTaskEnvelope([])) }),
      http.get('/api/home/tasks', async () => { await held; return HttpResponse.json({ generatedAt: now, items: [] }) }),
      http.get('/api/agent-tasks/pipeline', () => HttpResponse.json({ asOf: now, stages: [], hosts: [], runners: [] })),
      http.get('/api/filesystem/workspaces', () => HttpResponse.json([])),
      http.get('/api/filesystem/worktrees', () => HttpResponse.json({ isGitRepository: false, worktrees: [] })),
      http.get('/api/boards', () => HttpResponse.json([])),
      http.get('/api/cards', () => HttpResponse.json({ cards: [] })),
      http.get('/api/plans', () => HttpResponse.json({ rootResolved: false, plans: [] })),
      http.get('/api/hosts', () => HttpResponse.json([])),
      http.get('/api/hosts/stats', () => HttpResponse.json([])),
    )
    const view = renderWithProviders(<HomePage />)
    const client = view.queryClient
    try {
      await refresh(client, agentKeys.all, 0)
      expect(links()).toHaveLength(0)
      const before = reads
      agents = [healthy, ...affected]
      await refresh(client, agentKeys.all, 5000)
      const pins = links()
      expect(new Set(pins.map((a) => a.href)).size).toBe(7)
      expect(reads - before).toBe(1)
      expect(pins).toHaveLength(7)
      const controls = screen.getByTestId(mobile ? 'mobile-home' : 'project-switcher')
      if (!mobile) expect(controls).toHaveTextContent(/healthy/i)
      for (const pin of pins) expectBefore(pin, controls)
      expect(client.getQueryState(attentionKeys.all)?.fetchStatus).toBe('fetching')
      release()
      await settleQueries(client)
      expect(links()).toHaveLength(7)
      if (!mobile) {
        rows = [rows[858], ...rows.filter((_, i) => i !== 858)]
        view.rerender(<SuggestionContext.Provider value={new Set(['cockpit-overview'])}><HomePage /></SuggestionContext.Provider>)
        await settleQueries(client)
        await refresh(client, attentionKeys.all, 15000)
        const preview = within(screen.getByTestId('cockpit-overview'))
        expect(preview.getAllByText(/^History \d+$/)).toHaveLength(6)
        expect(preview.getByText('History 5')).toBeVisible()
        expect(links()).toHaveLength(7)
      }
      agents = [healthy]
      rows = []
      await refresh(client, agentKeys.all, 5000)
      await refresh(client, attentionKeys.all, 15000)
      expect(links()).toHaveLength(0)
      expect(client.getQueryCache().getAll().filter((q) => q.queryKey[0] === 'agents').map((q) => q.queryKey))
        .toEqual([agentKeys.all])
    } finally {
      release()
      await settleQueries(client)
      view.unmount()
    }
  }
})

it('C2683_team', async () => {
  const rows = history()
  const question = {
    id: 'ask:1', kind: 'Question', source: 'Ask', title: 'Personal question', link: '/thread/1', since: now, audience: 'me',
    detail: 'Which project?', actions: [], primaryAction: { kind: 'open', label: 'Open', method: null, url: '/thread/1' },
  }
  let fleet: AttentionItemDto[] | undefined | null
  let fallback = 0
  server.use(
    http.get('/api/needs-me', () => HttpResponse.json({ login: 'alice', isOperator: fleet !== null, lens: 'me', teams: [],
      count: 1, items: [question], fleet, generatedAt: now })),
    http.get('/api/push/config', () => HttpResponse.json({ enabled: false, publicKey: null })),
    http.get('/api/inbox', () => HttpResponse.json([])),
    http.get('/api/agents', () => { fallback++; return HttpResponse.json([]) }),
    http.get('/api/attention', () => { fallback++; return HttpResponse.json({ items: [] }) }),
  )
  for (const suggested of [false, true]) {
    window.history.replaceState(null, '', '/')
    fleet = []
    const view = renderWithProviders(
      <SuggestionContext.Provider value={new Set(suggested ? ['needs-you'] : [])}>
        <NeedsMePane now={Date.parse(now)} />
      </SuggestionContext.Provider>,
    )
    const poll = () => refresh(view.queryClient, teamHomeKeys.needs('me'), 30000)
    try {
      await settleQueries(view.queryClient)
      expect(links()).toHaveLength(0)
      fleet = rows
      await poll()
      const pins = links().filter((a) => !a.closest('[data-testid="needs-me-fleet"]'))
      expect(pins).toHaveLength(1)
      expect(pins[0]).toHaveAttribute('href', url(native))
      expectBefore(pins[0], screen.getByText('Personal question'))
      const group = () => screen.getByTestId(suggested ? 'needs-you-decisions' : 'needs-me-fleet')
      expect(within(group()).getByText('873')).toBeInTheDocument()
      if (suggested) {
        fireEvent.click(screen.getByText('Questions 1'))
        expect(screen.queryByTestId('needs-you-decisions')).toBeNull()
        expect(links()).toHaveLength(1)
        fireEvent.click(screen.getByText('All'))
      } else {
        expect(screen.getByText('1')).toBeVisible()
      }
      fleet = [rows[858], rows[0]]
      await poll()
      if (!suggested) fireEvent.click(screen.getByText('Fleet'))
      expect(within(group()).getByText('History 0')).toBeInTheDocument()
      expect(links()).toHaveLength(1)
      for (fleet of [[], undefined, [rows[0]], null]) {
        await poll()
        expect(links()).toHaveLength(0)
        expect(screen.queryByRole('region', { name: 'Agent recovery' })).toBeNull()
      }
      expect(fallback).toBe(0)
    } finally {
      await settleQueries(view.queryClient)
      view.unmount()
    }
  }
})

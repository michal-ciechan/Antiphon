import { HttpResponse, http } from 'msw'
import { Route, Routes } from 'react-router'
import { afterEach, beforeEach, expect, test } from 'vitest'
import { server } from '../../../test/mocks/server'
import { renderWithProviders, screen, userEvent, waitFor } from '../../../test/utils'
import type { TriggerRuleSettings } from '../../../api/reviewEngine'
import { createSeed, runIdFor } from '../fake/seed'
import { ReviewRunPage } from '../ReviewRunPage'
import { forceReviewApiMode } from '../reviewApi'
import { ReviewReposPage } from './ReviewReposPage'
import { TriggerRuleEditor } from './TriggerRuleEditor'

const policy = '/api/review-triggers'
const instance = { scope: 'Instance', key: 'default', source: 'default' }
const when = '2026-12-01T10:30:00Z'

beforeEach(() => forceReviewApiMode('http'))
afterEach(() => forceReviewApiMode(null))

function serveRule(source: string) {
  const url = `${policy}/rules/user/alice`
  let settings: TriggerRuleSettings = { updates: 'Command', includeDrafts: false }
  const writes: unknown[] = []
  const rule = () => ({ origin: { scope: 'User', key: 'alice', source, revision: writes.length + 1 }, settings })
  server.use(
    http.get(url, () => HttpResponse.json(rule())),
    http.get(`${url}/inherited`, () => HttpResponse.json({
      effective: { updates: 'Auto', start: 'Auto', includeDrafts: true },
      provenance: { updates: instance, start: instance, includeDrafts: instance },
    })),
    http.get(`${url}/revisions`, () => HttpResponse.json([])),
    http.put(url, async ({ request }) => {
      settings = await request.json() as TriggerRuleSettings
      writes.push(settings)
      return HttpResponse.json(rule())
    }),
  )
  return writes
}

test('sets and clears fields independently of inherited values', async () => {
  const writes = serveRule('database')
  const user = userEvent.setup()
  renderWithProviders(<TriggerRuleEditor scope="user" ruleKey="alice" />)
  const updates = await screen.findByLabelText('Updates', { selector: 'select' })
  expect(updates).toHaveValue('Command')
  expect(updates).toHaveAccessibleDescription('Set by this rule')

  const start = screen.getByLabelText('Start', { selector: 'select' })
  expect(start).toHaveValue('')
  expect(start).toHaveAccessibleDescription('Inherited: Auto from Instance default (default)')
  await user.selectOptions(start, 'Label')
  await user.click(screen.getByRole('button', { name: 'Clear Updates' }))
  expect(updates).toHaveAccessibleDescription('Inherited: Auto from Instance default (default)')
  await user.click(screen.getByRole('button', { name: 'Save rule' }))
  await waitFor(() => expect(writes).toEqual([{ start: 'Label', includeDrafts: false }]))
})

test('configuration rules are read-only', async () => {
  serveRule('configuration')
  renderWithProviders(<TriggerRuleEditor scope="user" ruleKey="alice" />)
  expect(await screen.findByText(/Configuration supplies this rule/)).toBeVisible()
  expect(screen.getByLabelText('Updates', { selector: 'select' })).toBeDisabled()
  expect(screen.getByRole('button', { name: 'Save rule' })).toBeDisabled()
  expect(screen.queryByRole('button', { name: 'Delete rule' })).toBeNull()
})

test('shows enrolled and seen repos and keeps the enrollment refusal on the row', async () => {
  const user = userEvent.setup()
  const repo = { repositoryId: 'seen', owner: 'acme', fullName: 'acme/seen', source: 'database', prEvents7d: 12 }
  server.use(
    http.get(`${policy}/repos`, ({ request }) => HttpResponse.json(new URL(request.url).searchParams.get('state') === 'seen'
      ? [repo] : [{ ...repo, fullName: 'acme/configured', source: 'configuration', start: 'Label', updates: 'Auto' }])),
    http.put(`${policy}/repos/seen/enrollment`, () =>
      HttpResponse.json({ detail: 'Repository enrollment and rules require write access.' }, { status: 403 })),
  )
  renderWithProviders(<ReviewReposPage />)
  expect(await screen.findByText('acme/configured')).toBeVisible()
  expect(screen.getByText('Read-only enrollment')).toBeVisible()
  await user.click(screen.getByRole('tab', { name: 'Seen' }))
  expect(await screen.findByText('acme/seen')).toBeVisible()
  expect(screen.queryByText('acme/configured')).toBeNull()
  await user.click(screen.getByRole('button', { name: 'Enroll' }))
  expect(await screen.findByText('Repository enrollment and rules require write access.')).toBeVisible()
  expect(screen.getByRole('button', { name: 'Enroll' })).toBeEnabled()
})

test('shows the start decision and behind head on the run page', async () => {
  const runId = runIdFor(612)
  const run = createSeed(Date.parse(when)).runs.find((entry) => entry.id === runId)!
  server.use(
    http.get('/api/review-me', () => HttpResponse.json({ login: 'alice', teams: [] })),
    http.get('/api/review-runs/:id', () => HttpResponse.json({ ...run, behindHeadSha: '0123456789abcdef', behindSince: when })),
    http.get('/api/review-runs/:id/findings', () => HttpResponse.json({ items: [], total: 0 })),
    http.get(`${policy}/decisions`, ({ request }) => {
      expect(new URL(request.url).searchParams.get('runId')).toBe(runId)
      return HttpResponse.json([{ reason: 'Review requested by command', decidingScope: 'Repo', decidingKey: 'acme/widget',
        decidingSource: 'database', decidingRevision: 2 }])
    }),
  )
  window.history.replaceState(null, '', `/reviews/${runId}`)
  renderWithProviders(<Routes><Route path="/reviews/:runId" element={<ReviewRunPage />} /></Routes>)
  expect(await screen.findByText('Why this review started')).toBeVisible()
  expect(screen.getByText(/Review requested by command.*Repo acme\/widget.*revision 2/)).toBeVisible()
  expect(screen.getByText('Behind')).toBeVisible()
  expect(screen.getByText(/0123456789abcdef.*Since.*comment \/antiphon recheck/)).toBeVisible()
})

import { fireEvent, within } from '@testing-library/react'
import { HttpResponse, http } from 'msw'
import { Route, Routes } from 'react-router'
import { afterEach, beforeEach, expect, test } from 'vitest'
import { server } from '../../../test/mocks/server'
import { MOUNT, pasteInto, renderWithProviders, screen, settleQueries, userEvent, waitFor } from '../../../test/utils'
import type { TriggerRuleSettings } from '../../../api/reviewEngine'
import { createSeed, runIdFor } from '../fake/seed'
import { ReviewRunPage } from '../ReviewRunPage'
import { forceReviewApiMode } from '../reviewApi'
import { ReviewReposPage, TriggerExplanationDetails } from './ReviewReposPage'
import { MyReviewSettingsPage, ReviewTeamPage } from './ReviewTriggerPages'
import { matchingPathEntry } from './triggerPaths'
import { TriggerRuleEditor } from './TriggerRuleEditor'

const policy = '/api/review-triggers'
const instance = { scope: 'Instance', key: 'default', source: 'default' }
const when = '2026-12-01T10:30:00Z'

beforeEach(() => forceReviewApiMode('http'))
afterEach(() => forceReviewApiMode(null))

function serveRule(source: string, locked = false) {
  const url = `${policy}/rules/user/alice`
  let settings: TriggerRuleSettings = { updates: 'Command', includeDrafts: false }
  const writes: unknown[] = []
  const rule = () => ({ origin: { scope: 'User', key: 'alice', source, revision: writes.length + 1 }, settings })
  server.use(
    http.get(url, () => HttpResponse.json(rule())),
    http.get(`${url}/inherited`, () => HttpResponse.json({
      effective: { updates: 'Auto', start: 'Auto', includeDrafts: true },
      provenance: { updates: instance, start: instance, includeDrafts: instance },
      locks: locked ? { updates: instance } : {},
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
  const updates = await screen.findByLabelText('Updates', { selector: 'select' }, MOUNT)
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

test('saves an organization selector and budget and shows UTC usage', async () => {
  const url = `${policy}/rules/org/acme`
  const writes: unknown[] = []
  const origin = { scope: 'Org', key: 'acme', source: 'database' }
  server.use(
    http.get(url, () => HttpResponse.json({ origin, settings: {}, runsToday: 2 })),
    http.get(`${url}/inherited`, () => HttpResponse.json({ effective: {}, provenance: {} })),
    http.get(`${url}/revisions`, () => HttpResponse.json([])),
    http.put(url, async ({ request }) => {
      const settings = await request.json()
      writes.push(settings)
      return HttpResponse.json({ origin, settings })
    }),
  )
  const user = userEvent.setup()
  renderWithProviders(<TriggerRuleEditor scope="org" ruleKey="acme" />)
  await pasteInto(await screen.findByLabelText('Repository topic', {}, MOUNT), 'review')
  await pasteInto(screen.getByLabelText('Custom property name'), 'tier')
  await pasteInto(screen.getByLabelText('Custom property value'), 'gold')
  await user.click(screen.getByLabelText('Enroll repositories by selector'))
  const budget = screen.getByLabelText('Maximum runs per day')
  expect(budget).toHaveAccessibleDescription('2 automatic runs started today (UTC)')
  await user.type(budget, '5')
  await user.click(screen.getByRole('button', { name: 'Save rule' }))
  await waitFor(() => expect(writes).toEqual([{
    selector: { topic: 'review', customProperty: { name: 'tier', value: 'gold' } },
    enrollBySelector: true,
    maxRunsPerDay: 5,
  }]))
})

// GitHub #303 follow-up: the instance rule takes cap warnings and a notify target, the defaults of every capped scope; no daily caps there.
test('C303_the_instance_rule_saves_default_cap_warnings_and_their_targets', async () => {
  const url = `${policy}/rules/instance/default`
  const writes: unknown[] = []
  server.use(
    http.get(url, () => HttpResponse.json({ origin: instance, settings: {} })),
    http.get(`${url}/inherited`, () => HttpResponse.json({ effective: {}, provenance: {} })),
    http.get(`${url}/revisions`, () => HttpResponse.json([])),
    http.put(url, async ({ request }) => {
      const settings = await request.json()
      writes.push(settings)
      return HttpResponse.json({ origin: instance, settings })
    }),
  )
  const user = userEvent.setup()
  renderWithProviders(<TriggerRuleEditor scope="instance" ruleKey="default" />)
  expect(await screen.findByTestId('review-trigger-notify-defaults', {}, MOUNT)).toHaveTextContent('defaults of every organization, team and repository rule')
  expect(screen.queryByLabelText('Maximum runs per day')).not.toBeInTheDocument()
  await pasteInto(screen.getByLabelText('Warn at (% of each limit)'), '80, 100')
  await pasteInto(screen.getByLabelText('Notify channel'), 'slack:COPS')
  await user.click(screen.getByRole('button', { name: 'Save rule' }))
  await waitFor(() => expect(writes).toEqual([{ notifyAtPercent: [80, 100], notify: { channel: 'slack:COPS' } }]))
})

test('shows selector enrollment, repository metadata and the last valid policy file', async () => {
  const repo = { repositoryId: 'widget', owner: 'acme', fullName: 'acme/widget', source: 'database',
    enrolledBy: 'selector:acme', prEvents7d: 0, metadata: { topics: ['review'], customProperties: { tier: ['gold'] } } }
  const url = `${policy}/rules/repo/widget`
  server.use(
    http.get(`${policy}/repos`, () => HttpResponse.json([repo])),
    http.get(url, () => new HttpResponse(null, { status: 404 })),
    http.get(`${url}/inherited`, () => HttpResponse.json({
      effective: {}, provenance: {}, repoFile: {
        headSha: 'head', fileSha: 'invalid-sha', appliedFileSha: 'valid-sha',
        triggers: { start: 'Command' }, warnings: [], error: 'Invalid YAML',
      },
    })),
    http.get(`${url}/revisions`, () => HttpResponse.json([])),
  )
  renderWithProviders(<><ReviewReposPage /><TriggerRuleEditor scope="repo" ruleKey="widget" /></>)
  expect(await screen.findByText(/Enrolled by selector \(acme\)/, {}, MOUNT)).toBeVisible()
  expect(screen.getByText('Topics · review')).toBeVisible()
  expect(screen.getByText('tier · gold')).toBeVisible()
  expect(await screen.findByText(/policy.yaml · invalid-sha/)).toBeVisible()
  expect(screen.getByText('Using last valid file valid-sha')).toBeVisible()
  expect(screen.getByText('Invalid YAML')).toBeVisible()
  expect(screen.getByText(/"start": "Command"/)).toBeVisible()
})

test('configuration rules are read-only', async () => {
  serveRule('configuration')
  renderWithProviders(<TriggerRuleEditor scope="user" ruleKey="alice" />)
  expect(await screen.findByText(/Configuration supplies this rule/, {}, MOUNT)).toBeVisible()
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
  expect(await screen.findByText('acme/configured', {}, MOUNT)).toBeVisible()
  expect(screen.getByText('Read-only enrollment')).toBeVisible()
  await user.click(screen.getByRole('tab', { name: 'Seen' }))
  expect(await screen.findByText('acme/seen')).toBeVisible()
  expect(screen.queryByText('acme/configured')).toBeNull()
  await user.click(screen.getByRole('button', { name: 'Enroll' }))
  expect(await screen.findByText('Repository enrollment and rules require write access.')).toBeVisible()
  expect(screen.getByRole('button', { name: 'Enroll' })).toBeEnabled()
})

test('GH397_a_seen_repo_links_its_rule_and_explain_says_what_a_request_does', async () => {
  const off = { result: 'Ignore', reason: 'Team review requests are off (repo acme/seen)' }
  server.use(
    http.get(`${policy}/repos`, ({ request }) => HttpResponse.json(new URL(request.url).searchParams.get('state') === 'seen'
      ? [{ repositoryId: '88', owner: 'acme', fullName: 'acme/seen', source: 'database', prEvents7d: 12 }] : [])),
    http.get(`${policy}/decisions`, () => HttpResponse.json([])),
    http.post(`${policy}/explain`, () => HttpResponse.json({
      result: 'Ignore', reason: 'Repo is not enrolled',
      effective: { start: 'Off', updates: 'Auto' }, provenance: { start: { ...team, source: 'database' }, updates: instance },
      contributions: [{ origin: { ...team, source: 'database' }, settings: { start: 'Auto' } }],
      files: [{ file: 'docs/a.md', start: 'Off', updates: 'Auto' }], decidingFiles: { start: 'docs/a.md' },
      requests: { teamRequest: off, codeOwnersRequest: off, mention: { result: 'StartRun', reason: 'Asked by a comment' }, startLock: 'start is locked' },
    })),
  )
  const user = userEvent.setup()
  renderWithProviders(<ReviewReposPage />)
  await user.click(await screen.findByRole('tab', { name: 'Seen' }, MOUNT))
  expect(await screen.findByRole('link', { name: 'Repo rule' })).toHaveAttribute('href', '/reviews/rules/repo?key=88')
  await user.click(screen.getByRole('button', { name: 'Decisions and explain' }))
  await user.type(screen.getByRole('textbox', { name: 'PR number' }), '91')
  await user.click(screen.getByRole('button', { name: 'Explain PR' }))
  const requests = await screen.findByRole('region', { name: 'If a review is requested now' })
  expect(requests).toHaveTextContent('A person asks the team: Ignored · Team review requests are off (repo acme/seen)')
  expect(requests).toHaveTextContent('Someone mentions the bot: Starts a review · Asked by a comment')
  expect(requests).toHaveTextContent('Note: start is locked.')
  const table = screen.getByRole('table', { name: 'Rules by layer' })
  expect(layerRow(table, 'Updates')).toEqual(['Updates', 'Autobuilt-in default', '—'])
  // The team's Files and owners entry decided it for this file, not the rule's plain value.
  expect(layerRow(table, 'Start')).toEqual(['Start', 'OffFiles and owners of Team acme/payments (database, revision 2) · for docs/a.md', 'Auto overridden'])
})

test('shows the start decision and behind head on the run page', async () => {
  const runId = runIdFor(612)
  const run = createSeed(Date.parse(when)).runs.find((entry) => entry.id === runId)!
  server.use(
    http.get('/api/review-me', () => HttpResponse.json({ login: 'alice', teams: [] })),
    http.get('/api/review-runs/:id', () => HttpResponse.json({ ...run, behindHeadSha: '0123456789abcdef', behindSince: when,
      triggerPolicyReason: 'Review skipped by alice: Paired review\nReview updates paused by bob' })),
    http.get('/api/review-runs/:id/findings', () => HttpResponse.json({ items: [], total: 0 })),
    http.get(`${policy}/decisions`, ({ request }) => {
      expect(new URL(request.url).searchParams.get('runId')).toBe(runId)
      return HttpResponse.json([
        { event: 'Skip', result: 'UpdateRun', reason: 'Review skipped: Paired review',
          overrides: [{ id: 'skip', actor: 'alice', pr: 612, fields: ['allowSkipLabel'], reason: 'Paired review' }] },
        { result: 'StartRun', reason: 'Review requested by command', decidingScope: 'Repo', decidingKey: 'acme/widget',
          decidingSource: 'database', decidingRevision: 2 },
      ])
    }),
  )
  window.history.replaceState(null, '', `/reviews/${runId}`)
  renderWithProviders(<Routes><Route path="/reviews/:runId" element={<ReviewRunPage />} /></Routes>)
  await userEvent.click(await screen.findByTestId('run-started', {}, MOUNT))
  expect(await screen.findByText('Why this review started')).toBeVisible()
  expect(screen.getByText(/Review requested by command.*Repo acme\/widget.*revision 2/)).toBeVisible()
  expect(screen.getByText(/Override by .*allowSkipLabel/)).toBeVisible()
  expect(screen.getByRole('link', { name: '@alice' })).toHaveAttribute('href', '/people/alice')
  expect(screen.getByText('Behind')).toBeVisible()
  expect(screen.getByText(/Review skipped by alice: Paired review.*Review updates paused by bob/)).toBeVisible()
  expect(screen.getByText(/0123456789abcdef.*Since.*comment \/antiphon recheck/)).toBeVisible()
})

const team = { scope: 'Team', key: 'acme/payments', source: 'database', revision: 2 }
const repo = { repositoryId: 'widget', owner: 'acme', fullName: 'acme/widget', source: 'database',
  layerTeam: team.key, layerTeamSource: '.github/CODEOWNERS' }
const prOverride = { id: 'skip', repo: repo.fullName, pr: 612, rule: team, actor: 'alice',
  fields: ['allowSkipLabel'], reason: 'Reviewed in pairing', createdAt: when }

test('edits and locks a team policy field and shows the inherited lock', async () => {
  const writes: unknown[] = []
  const url = `${policy}/rules/team/:key`
  server.use(
    http.get(url, () => HttpResponse.json({ origin: team, settings: { start: 'Auto' } })),
    http.get(`${url}/inherited`, () => HttpResponse.json({
      effective: { updates: 'Off' }, provenance: { updates: instance }, locks: { updates: instance },
    })),
    http.get(`${url}/revisions`, () => HttpResponse.json([])),
    http.put(url, async ({ request, params }) => {
      expect(params.key).toBe(team.key)
      writes.push(await request.json())
      return HttpResponse.json({ origin: team, settings: writes.at(-1) })
    }),
  )
  const user = userEvent.setup()
  renderWithProviders(<TriggerRuleEditor scope="team" ruleKey={team.key} />)
  expect(await screen.findByLabelText('Updates', { selector: 'select' }, MOUNT)).toBeDisabled()
  expect(screen.getByText(/Locked by Instance default/)).toBeVisible()
  await user.selectOptions(screen.getByLabelText('Applies to'), 'authors')
  await user.click(screen.getByRole('checkbox', { name: 'Lock Start' }))
  await user.click(screen.getByRole('button', { name: 'Save rule' }))
  await waitFor(() => expect(writes).toEqual([{ start: 'Auto', appliesTo: 'authors', lockedFields: ['start'] }]))
})

test('GH397_keeps_a_saved_field_the_form_does_not_show_and_its_lock', async () => {
  const writes: unknown[] = []
  server.use(
    http.get(`${policy}/rules/:scope/:key`, () => HttpResponse.json({ origin: { scope: 'Team', key: 'acme/payments', source: 'database', revision: 1 },
      settings: { start: 'Auto', reviewRequests: 'off', lockedFields: ['start', 'reviewRequests'] } })),
    http.get(`${policy}/rules/:scope/:key/inherited`, () => HttpResponse.json({ effective: {}, provenance: {}, locks: {} })),
    http.get(`${policy}/rules/:scope/:key/revisions`, () => HttpResponse.json([])),
    http.put(`${policy}/rules/:scope/:key`, async ({ request }) => {
      writes.push(await request.json())
      return new HttpResponse(null, { status: 204 })
    }),
  )
  renderWithProviders(<TriggerRuleEditor scope="team" ruleKey="acme/payments" />)
  await userEvent.click(await screen.findByRole('button', { name: /save/i }, MOUNT))
  await waitFor(() => expect(writes).toEqual([{ start: 'Auto', reviewRequests: 'off', lockedFields: ['start', 'reviewRequests'] }]))
})

function serveRequestRule(scope: 'repo' | 'user', settings: TriggerRuleSettings, inherited: object) {
  const writes: unknown[] = []
  const url = `${policy}/rules/${scope}/widget`
  server.use(
    http.get(url, () => HttpResponse.json({ origin: { scope, key: 'widget', source: 'database', revision: 1 }, settings })),
    http.get(`${url}/inherited`, () => HttpResponse.json({ provenance: {}, locks: {}, ...inherited })),
    http.get(`${url}/revisions`, () => HttpResponse.json([
      { origin: { scope, key: 'widget', source: 'database', revision: 1 }, settings, updatedBy: 'alice', updatedAt: when, deleted: false },
    ])),
    http.put(url, async ({ request }) => {
      writes.push(await request.json())
      return new HttpResponse(null, { status: 204 })
    }),
  )
  renderWithProviders(<TriggerRuleEditor scope={scope} ruleKey="widget" />)
  return writes
}

const requestPanel = () => screen.findByRole('region', { name: 'Team review requests' }, MOUNT)
const choice = (panel: HTMLElement, setting: string, option: string | RegExp) =>
  within(within(panel).getByRole('radiogroup', { name: setting })).getByRole('radio', { name: option })

test('GH397_request_panel_shows_the_outcome_and_saves_both_settings_with_their_locks', async () => {
  const writes = serveRequestRule('repo', { start: 'Auto', reviewRequestSource: 'manual', lockedFields: ['reviewRequestSource'] },
    { effective: { reviewRequestTeams: ['acme/payments'] } })
  const user = userEvent.setup()
  const panel = await requestPanel()
  expect(within(panel).getByText('acme/payments')).toBeVisible()
  const outcome = within(panel).getByRole('status')
  expect(outcome).toHaveTextContent('A person asks the team: Accepted')
  expect(outcome).toHaveTextContent('GitHub asks the team from CODEOWNERS: Ignored, without a reply')
  expect(await screen.findByText('Requests GitHub makes from CODEOWNERS · Inherited → Ignore')).toBeVisible()
  expect(screen.getByText('Locked · Inherited → Requests GitHub makes from CODEOWNERS')).toBeVisible()

  await user.click(choice(panel, 'All team requests', 'Ignore'))
  expect(outcome).toHaveTextContent('A person asks the team: Ignored, without a reply')
  await user.click(within(panel).getByRole('checkbox', { name: 'Lock All team requests' }))
  await user.click(choice(panel, 'Requests GitHub makes from CODEOWNERS', /^Inherit/))
  await user.click(screen.getByRole('button', { name: 'Save rule' }))
  await waitFor(() => expect(writes).toEqual([{ start: 'Auto', reviewRequests: 'off', lockedFields: ['reviewRequests'] }]))
})

test('GH397_request_panel_follows_another_rules_lock_and_start_off', async () => {
  serveRequestRule('repo', { start: 'Off', reviewRequests: 'on' },
    { effective: { start: 'Auto', reviewRequests: 'off' }, locks: { reviewRequests: { scope: 'Team', key: 'acme/payments', source: 'database' } } })
  const panel = await requestPanel()
  expect(choice(panel, 'All team requests', 'Accept')).toBeDisabled()
  expect(within(panel).getByText('Locked by Team acme/payments (database)')).toBeVisible()
  expect(within(panel).getByText(/No team counts yet/)).toBeVisible()
  expect(within(panel).getByRole('status')).toHaveTextContent('A person asks the team: Ignored, because no team counts yet')
  await userEvent.click(within(panel).getByRole('button', { name: 'Clear All team requests' }))
  expect(choice(panel, 'All team requests', /^Inherit/)).toBeChecked()
})

test('GH397_request_panel_says_when_start_off_ignores_team_requests', async () => {
  serveRequestRule('repo', { start: 'Off' }, { effective: { start: 'Auto', reviewRequestTeams: ['acme/payments'] } })
  expect(within(await requestPanel()).getByRole('status')).toHaveTextContent('A person asks the team: Ignored, because Start is Off')
})

const layerRow = (table: HTMLElement, setting: string) =>
  within(within(table).getByRole('cell', { name: setting }).closest('tr')!).getAllByRole('cell').map((cell) => cell.textContent)

test('GH397_the_layer_table_shows_each_layer_the_lock_and_the_draft', async () => {
  const org = { scope: 'Org', key: 'acme', source: 'database' }
  const layers = [
    { origin: org, settings: { start: 'Command', updates: 'Command', includeDrafts: true } },
    { origin: { ...team, source: 'database' }, settings: { start: 'Auto', lockedFields: ['start'] } },
    { origin: { scope: 'Repo', key: 'widget', source: 'repo-file', displayName: 'acme/widget' }, settings: { includeDrafts: false } },
  ]
  const locker = layers[1].origin
  serveRequestRule('repo', { start: 'Off' }, {
    effective: { start: 'Auto', updates: 'Command', includeDrafts: true },
    provenance: { start: locker, updates: org, includeDrafts: org }, locks: { start: locker }, contributions: layers,
  })
  const table = await screen.findByRole('table', { name: 'Rules by layer' }, MOUNT)
  expect(within(table).getAllByRole('columnheader').map((cell) => cell.textContent)).toEqual(
    ['Setting', 'Result', 'Organizationacme', 'Teamacme/payments', 'Repo (this rule)acme/widget', 'Repo fileacme/widget'])
  expect(layerRow(table, 'Start')).toEqual(
    ['Start', 'Autofrom Team', 'Command ignored, the setting is locked', 'Auto counts, locked here', 'Off ignored, the setting is locked', '—'])
  expect(layerRow(table, 'Include drafts')).toEqual(['Include drafts', 'Nofrom Repo file', 'Yes overridden', '—', '—', 'No counts'])
  expect(within(table).getByRole('link', { name: 'acme/payments' })).toHaveAttribute('href', '/reviews/teams/acme/payments')

  expect(layerRow(table, 'Updates')).toEqual(['Updates', 'Commandfrom Organization', 'Command counts', '—', '—', '—'])
  await userEvent.selectOptions(screen.getByLabelText('Updates', { selector: 'select' }), 'Off')
  expect(layerRow(table, 'Updates')).toEqual(['Updates', 'Offfrom Repo', 'Command overridden', '—', 'Off counts', '—'])
})

const repoFile = { scope: 'Repo', key: 'widget', source: 'repo-file', displayName: 'acme/widget' }
const orgOrigin = { scope: 'Org', key: 'acme', source: 'database' }
const layerTable = () => screen.findByRole('table', { name: 'Rules by layer' }, MOUNT)

test('GH397_the_repo_file_decides_in_the_table_and_the_panel_unless_the_setting_is_locked', async () => {
  serveRequestRule('repo', { updates: 'Off', lockedFields: ['updates'] }, {
    effective: { start: 'Auto', updates: 'Auto', includeDrafts: false, reviewRequestTeams: ['acme/payments'] },
    provenance: { start: orgOrigin, updates: orgOrigin, includeDrafts: orgOrigin }, locks: { includeDrafts: orgOrigin },
    contributions: [
      { origin: orgOrigin, settings: { start: 'Auto', updates: 'Auto', includeDrafts: false, lockedFields: ['includeDrafts'] } },
      { origin: repoFile, settings: { requireLabel: 'review-me', reviewRequests: 'off', updates: 'Command', includeDrafts: true } },
    ],
  })
  const table = await layerTable()
  // The old required label setting is start by label.
  expect(layerRow(table, 'Start')).toEqual(['Start', 'Labelfrom Repo file', 'Auto overridden', '—', 'Label counts'])
  expect(layerRow(table, 'Opt-in label')).toEqual(['Opt-in label', 'review-mefrom Repo file', '—', '—', 'review-me counts'])
  expect(layerRow(table, 'Include drafts')[1]).toBe('Nofrom Organization')
  expect(layerRow(table, 'Updates')[1]).toBe('Offfrom Repo')
  const panel = await requestPanel()
  expect(within(panel).getByRole('status')).toHaveTextContent('A person asks the team: Ignored, without a reply')
  expect(within(panel).getByText('The repo file decides this')).toBeVisible()
})

test('GH397_a_database_rule_replaces_the_lock_of_the_configuration_in_its_scope', async () => {
  const configured = { scope: 'Repo', key: 'widget', source: 'configuration' }
  serveRequestRule('repo', { start: 'Off' }, {
    effective: { start: 'Auto' }, provenance: { start: configured }, locks: { start: configured },
    contributions: [{ origin: configured, settings: { start: 'Auto', lockedFields: ['start'] } }],
  })
  expect(layerRow(await layerTable(), 'Start')).toEqual(['Start', 'Offfrom Repo', 'Auto overridden', 'Off counts'])
})

test('GH397_a_personal_rule_beats_a_lock_only_with_a_reason', async () => {
  serveRequestRule('user', { start: 'Off' }, {
    effective: { start: 'Auto' }, provenance: { start: orgOrigin }, locks: { start: orgOrigin },
    contributions: [{ origin: orgOrigin, settings: { start: 'Auto', lockedFields: ['start'] } }],
  })
  const table = await layerTable()
  expect(layerRow(table, 'Start')[1]).toBe('Autofrom Organization')
  await userEvent.type(screen.getByRole('textbox', { name: 'Override reason' }), 'Paired')
  expect(layerRow(table, 'Start')[1]).toBe('Offfrom Person')
})

test('GH397_a_rule_for_owned_files_counts_only_for_what_files_can_set', async () => {
  server.use(
    http.get(`${policy}/rules/:scope/:key`, () => HttpResponse.json({ origin: { scope: 'Team', key: 'acme/payments', source: 'database', revision: 1 },
      settings: { appliesTo: ['owners'], start: 'Off', includeDrafts: true, paths: [{ match: ['docs/'], start: 'Off' }] } })),
    http.get(`${policy}/rules/:scope/:key/inherited`, () => HttpResponse.json(
      { effective: { start: 'Auto', includeDrafts: false }, provenance: { start: instance, includeDrafts: instance }, locks: {}, contributions: [] })),
    http.get(`${policy}/rules/:scope/:key/revisions`, () => HttpResponse.json([])),
  )
  renderWithProviders(<TriggerRuleEditor scope="team" ruleKey="acme/payments" />)
  const table = await layerTable()
  expect(layerRow(table, 'Start')[1]).toBe('Offfrom Team')
  expect(layerRow(table, 'Include drafts')).toEqual(['Include drafts', 'Nobuilt-in default', 'Yes overridden'])
  expect(screen.getByText(/applies only to files the team owns/)).toBeVisible()
  expect(screen.getByText(/Files and owners entries can change these/)).toBeVisible()
})

test('GH397_explain_names_a_pause_and_reads_a_required_label', () => {
  const winner = { ...team, source: 'database' }
  renderWithProviders(<TriggerExplanationDetails result={{
    result: 'UpdateRun', reason: 'Paused', needsChangedPaths: false,
    effective: { start: 'Label', optInLabel: 'review-me', updates: 'Off' }, provenance: { start: winner, optInLabel: winner, updates: winner },
    contributions: [{ origin: winner, settings: { requireLabel: 'review-me', updates: 'Auto' }, deleted: false }],
    files: [{ file: 'a.cs', start: 'Label', updates: 'Auto' }],
    overrides: [{ ...prOverride, repositoryId: 'widget', id: 'pause', fields: ['updates'], removedAt: null }],
  }} />)
  const table = screen.getByRole('table', { name: 'Rules by layer' })
  expect(layerRow(table, 'Start')).toEqual(['Start', 'Labelfrom Team', 'Label counts'])
  expect(layerRow(table, 'Updates')).toEqual(['Updates', 'OffPaused on this PR', 'Auto overridden'])
})

test('GH397_a_persons_rule_has_no_request_panel', async () => {
  serveRequestRule('user', {}, { effective: {} })
  await screen.findByRole('button', { name: 'Save rule' }, MOUNT)
  expect(screen.queryByRole('region', { name: 'Team review requests' })).toBeNull()
})

test('requires a nonblank reason to save a user override of an inherited lock', async () => {
  const writes = serveRule('database', true)
  const user = userEvent.setup()
  renderWithProviders(<TriggerRuleEditor scope="user" ruleKey="alice" />)
  expect(await screen.findByLabelText('Updates', { selector: 'select' }, MOUNT)).toBeEnabled()
  const save = screen.getByRole('button', { name: 'Save rule' })
  expect(save).toBeDisabled()
  const reason = screen.getByRole('textbox', { name: 'Override reason' })
  await user.type(reason, '  ')
  expect(save).toBeDisabled()
  await user.type(reason, 'Reviewed in pairing')
  await user.click(save)
  await waitFor(() => expect(writes).toEqual([{ updates: 'Command', includeDrafts: false, reason: 'Reviewed in pairing' }]))
})

test('shows a server validation error for a lock outside the user inheritance preview', async () => {
  serveRule('database')
  const message = 'A reason is required to override updates, locked by Team acme/payments.'
  server.use(http.put(`${policy}/rules/user/alice`, () => HttpResponse.json({ detail: message }, { status: 400 })))
  const user = userEvent.setup()
  renderWithProviders(<TriggerRuleEditor scope="user" ruleKey="alice" />)
  await user.click(await screen.findByRole('button', { name: 'Save rule' }, MOUNT))
  expect(await screen.findByText(message)).toBeVisible()
  expect(screen.getByRole('button', { name: 'Save rule' })).toBeDisabled()
})

test('lists team repositories and active and removed overrides', async () => {
  const url = `${policy}/rules/team/:key`
  server.use(
    http.get(`${policy}/repos`, ({ request }) => HttpResponse.json(new URL(request.url).searchParams.get('state') === 'enrolled'
      ? [repo, { ...repo, repositoryId: 'other', fullName: 'acme/other', layerTeam: 'acme/other-team' }] : [])),
    http.get(url, () => HttpResponse.json({ origin: team, settings: {} })),
    http.get(`${url}/inherited`, () => HttpResponse.json({ effective: {}, provenance: {} })),
    http.get(`${url}/revisions`, () => HttpResponse.json([])),
    http.get(`${url}/overrides`, () => HttpResponse.json([
      prOverride, { ...prOverride, id: 'user', pr: null, userLogin: 'bob', actor: 'bob', fields: ['start'],
        reason: 'Automated change', removedAt: when, removedBy: 'bob' },
    ])),
  )
  window.history.replaceState(null, '', '/reviews/teams/acme/payments')
  renderWithProviders(<Routes><Route path="/reviews/teams/:org/:team" element={<ReviewTeamPage />} /></Routes>)
  expect(await screen.findByRole('link', { name: repo.fullName }, MOUNT)).toBeVisible()
  expect(screen.queryByRole('link', { name: 'acme/other' })).toBeNull()
  expect(await screen.findByText('acme/widget#612')).toBeVisible()
  expect(screen.getByRole('link', { name: '@alice' })).toBeVisible()
  expect(screen.getByText('Reviewed in pairing')).toBeVisible()
  expect(screen.getByText(/^User\b.*acme\/widget$/)).toBeVisible()
  expect(screen.getAllByRole('link', { name: '@bob' }).length).toBeGreaterThan(0)
  expect(screen.getByText(/Removed .* by bob/)).toBeVisible()
})

test('replaces a CODEOWNERS layer team and clears the explicit assignment', async () => {
  const assignments: unknown[] = []
  let current = repo
  server.use(
    http.get(`${policy}/repos`, () => HttpResponse.json([current])),
    http.put(`${policy}/repos/widget/layer-team`, async ({ request }) => {
      const body = await request.json() as { team: string | null }
      assignments.push(body)
      current = body.team ? { ...repo, layerTeam: body.team, layerTeamSource: 'explicit' } : repo
      return HttpResponse.json(current)
    }),
  )
  const user = userEvent.setup()
  renderWithProviders(<ReviewReposPage />)
  expect(await screen.findByRole('link', { name: team.key }, MOUNT)).toHaveAttribute('href', '/reviews/teams/acme/payments')
  expect(screen.getByText(/\.github\/CODEOWNERS/)).toBeVisible()
  await user.click(screen.getByRole('button', { name: 'Edit layer team' }))
  await pasteInto(screen.getByRole('textbox', { name: 'Layer team for acme/widget' }), 'acme/platform')
  await user.click(screen.getByRole('button', { name: 'Save layer team' }))
  expect(await screen.findByText(/Explicit/)).toBeVisible()
  await user.click(await screen.findByRole('button', { name: 'Edit layer team' }))
  await user.clear(screen.getByRole('textbox', { name: 'Layer team for acme/widget' }))
  await user.click(screen.getByRole('button', { name: 'Save layer team' }))
  expect(await screen.findByRole('link', { name: team.key })).toBeVisible()
  expect(assignments).toEqual([{ team: 'acme/platform' }, { team: null }])
})

test('C2597_explain_approval_history', async () => {
  const events = [
    { id: 'a', createdAt: when, headSha: 'abcde012345', event: 'Approval', result: 'UpdateRun', reason: 'Dismissed <em>review 71</em>' },
    { id: 'b', createdAt: '2026-11-30T09:00:00Z', headSha: 'def789abcde', event: 'Approval', result: 'Ignore', reason: 'No gate for review 58' },
  ]
  server.use(
    http.get(`${policy}/repos`, () => HttpResponse.json([repo])),
    http.get(`${policy}/decisions`, () => HttpResponse.json([])),
    http.post(`${policy}/explain`, async ({ request }) => {
      const { pr } = await request.json() as { pr: number }
      return HttpResponse.json({
        result: 'Ignore', reason: `Review skipped for PR ${pr}`, effective: { start: 'Auto' }, provenance: { start: instance },
        approvalEvents: pr === 612 ? events : undefined,
      })
    }),
  )
  const user = userEvent.setup()
  renderWithProviders(<ReviewReposPage />)
  await user.click(await screen.findByRole('button', { name: 'Decisions and explain' }, MOUNT))
  const input = screen.getByRole('textbox', { name: 'PR number' })
  await user.type(input, '612')
  await user.click(screen.getByRole('button', { name: 'Explain PR' }))
  expect(await screen.findByText(/Review skipped for PR 612/)).toBeVisible()
  expect(screen.getByRole('cell', { name: 'Auto built-in default' })).toBeVisible()
  for (const event of events) {
    const row = screen.getByText(event.reason).closest('tr')
    expect(row).toBeVisible()
    expect(row).toHaveTextContent(new Date(event.createdAt).toLocaleString())
    expect(row).toHaveTextContent(event.headSha.slice(0, 8))
    expect(row).toHaveTextContent(event.event)
    expect(row).toHaveTextContent(event.result)
    expect(row?.querySelector('em')).toBeNull()
  }
  await user.clear(input)
  await user.type(input, '613')
  await user.click(screen.getByRole('button', { name: 'Explain PR' }))
  expect(await screen.findByText(/Review skipped for PR 613/)).toBeVisible()
  for (const event of events) expect(screen.queryByText(event.reason)).toBeNull()
})

test('explains conflicts, lock provenance and a PR override', async () => {
  const locker = { ...instance, source: 'database' }
  server.use(
    http.get(`${policy}/repos`, () => HttpResponse.json([repo])),
    http.get(`${policy}/decisions`, () => HttpResponse.json([])),
    http.post(`${policy}/explain`, () => HttpResponse.json({
      result: 'Ignore', reason: 'Review skipped', effective: { start: 'Auto' },
      provenance: { start: locker }, locks: { start: locker },
      contributions: [{ origin: locker, settings: { start: 'Auto', lockedFields: ['start'] } }, { origin: team, settings: { start: 'Off' } }],
      conflicts: [{ field: 'start', firstTeam: 'acme/platform', secondTeam: team.key, winner: team.key }],
      overrides: [prOverride],
      files: Array.from({ length: 101 }, (_, index) => ({
        file: `docs/${index}.md`, start: 'Auto', updates: 'Command',
        owners: { teams: ['@acme/payments'], users: ['alice'], source: 'CODEOWNERS (.github/CODEOWNERS)' },
        matchedPathRuleIndex: 0, pathRule: team,
      })),
      decidingFiles: { start: 'docs/309.md' }, filesCutShort: true, evaluatedPathCount: 3000,
    })),
  )
  const user = userEvent.setup()
  renderWithProviders(<ReviewReposPage />)
  await user.click(await screen.findByRole('button', { name: 'Decisions and explain' }, MOUNT))
  await user.type(screen.getByRole('textbox', { name: 'PR number' }), '612')
  await user.click(screen.getByRole('button', { name: 'Explain PR' }))
  expect(await screen.findByText(/start.*acme\/platform and acme\/payments.*Winner acme\/payments/)).toBeVisible()
  expect(layerRow(screen.getByRole('table', { name: 'Rules by layer' }), 'Start')).toEqual(
    ['Start', 'Autofrom Instancefor docs/309.md', 'Auto counts, locked here', 'Off ignored, the setting is locked'])
  expect(screen.getByText('Reviewed in pairing')).toBeVisible()
  expect(screen.getByText(/changed-file list was cut short/)).toBeVisible()
  const table = within(screen.getByRole('table', { name: 'Per-file decisions' }))
  const firstFile = within(table.getByRole('row', { name: /docs\/0.md/ }))
  expect(firstFile.getByText('@acme/payments, alice')).toBeVisible()
  expect(firstFile.getByText('CODEOWNERS (.github/CODEOWNERS)')).toBeVisible()
  expect(firstFile.getByText('Entry 1')).toBeVisible()
  expect(firstFile.getByRole('cell', { name: 'Auto' })).toBeVisible()
  expect(firstFile.getByRole('cell', { name: 'Command' })).toBeVisible()
  expect(table.queryByRole('cell', { name: 'docs/100.md' })).toBeNull()
  await user.click(screen.getByRole('button', { name: '2' }))
  expect(table.getByRole('cell', { name: 'docs/100.md' })).toBeVisible()
})

function serveRepoPathRule(paths: NonNullable<TriggerRuleSettings['paths']>) {
  const url = `${policy}/rules/repo/widget`
  const origin = { scope: 'Repo', key: 'widget', source: 'database' }
  let settings: TriggerRuleSettings = { paths }
  const writes: TriggerRuleSettings[] = []
  const message = 'Invalid CODEOWNERS pattern "[invalid]".'
  server.use(
    http.get(url, () => HttpResponse.json({ origin, settings })),
    http.get(`${url}/inherited`, () => HttpResponse.json({ effective: {}, provenance: {} })),
    http.get(`${url}/revisions`, () => HttpResponse.json([])),
    http.put(url, async ({ request }) => {
      const submitted = await request.json() as TriggerRuleSettings
      writes.push(submitted)
      if (submitted.paths?.some((entry) => entry.match?.includes('[invalid]')))
        return HttpResponse.json({ detail: message }, { status: 400 })
      settings = submitted
      return HttpResponse.json({ origin, settings })
    }),
  )
  return { writes, message }
}

const repoPathEntry = (number: number) => within(screen.getByRole('group', { name: `Path entry ${number}` }))

test('edits, reorders and previews repository path entries', async () => {
  const { writes } = serveRepoPathRule([{ match: ['docs/'], start: 'Off' }])
  const { queryClient } = renderWithProviders(<TriggerRuleEditor scope="repo" ruleKey="widget" />)
  await settleQueries(queryClient)
  fireEvent.click(screen.getByRole('button', { name: 'Add path entry' }))
  const addedEntry = repoPathEntry(2)
  fireEvent.change(addedEntry.getByLabelText('Match patterns'), { target: { value: 'docs/**\n*.md' } })
  fireEvent.change(addedEntry.getByLabelText('Owners'), { target: { value: '@acme/docs, alice' } })
  fireEvent.change(addedEntry.getByLabelText('Updates'), { target: { value: 'Auto' } })
  fireEvent.change(addedEntry.getByLabelText('Base moved'), { target: { value: 'Auto' } })
  fireEvent.change(addedEntry.getByLabelText('Update debounce (seconds)'), { target: { value: '30' } })
  fireEvent.change(screen.getByLabelText('Test a path'), { target: { value: 'docs/guide.md' } })
  expect(screen.getByText('Matches path entry 1.')).toBeVisible()
  fireEvent.change(screen.getByLabelText('Code owners for test path'), { target: { value: '@ALICE' } })
  expect(screen.getByText('Matches path entry 2.')).toBeVisible()
  fireEvent.click(addedEntry.getByRole('button', { name: 'Move up' }))
  expect(repoPathEntry(1).getByLabelText('Owners')).toHaveValue('@acme/docs, alice')
  expect(screen.getByText('Matches path entry 2.')).toBeVisible()
  fireEvent.click(screen.getByRole('button', { name: 'Save rule' }))
  await settleQueries(queryClient)
  expect(writes).toEqual([{ paths: [
    { match: ['docs/**', '*.md'], owners: ['@acme/docs', 'alice'], updates: 'Auto', baseMoved: 'Auto', updateDebounceSeconds: 30 },
    { match: ['docs/'], start: 'Off' },
  ] }])
  expect(screen.getByRole('button', { name: 'Save rule' })).toBeEnabled()
})

test('shows a server validation error on the edited repository path entry and removes it', async () => {
  const { writes, message } = serveRepoPathRule([
    { match: ['docs/**', '*.md'], owners: ['@acme/docs', 'alice'] },
    { match: ['docs/'], start: 'Off' },
  ])
  const { queryClient } = renderWithProviders(<TriggerRuleEditor scope="repo" ruleKey="widget" />)
  await settleQueries(queryClient)
  const editedEntry = repoPathEntry(1)
  fireEvent.change(editedEntry.getByLabelText('Match patterns'), { target: { value: 'docs/**\n[invalid]' } })
  fireEvent.click(screen.getByRole('button', { name: 'Save rule' }))
  await settleQueries(queryClient)
  expect(editedEntry.getByRole('alert')).toHaveTextContent(message)
  expect(repoPathEntry(2).queryByRole('alert')).toBeNull()
  fireEvent.click(editedEntry.getByRole('button', { name: 'Remove entry' }))
  expect(screen.queryByRole('group', { name: 'Path entry 2' })).toBeNull()
  expect(repoPathEntry(1).getByLabelText('Match patterns')).toHaveValue('docs/')
  fireEvent.click(screen.getByRole('button', { name: 'Save rule' }))
  await settleQueries(queryClient)
  expect(writes.at(-1)).toEqual({ paths: [{ match: ['docs/'], start: 'Off' }] })
})

test('reopens and saves team owner applicability with layer and author applicability', async () => {
  const url = `${policy}/rules/team/:key`
  const writes: unknown[] = []
  server.use(
    http.get(url, () => HttpResponse.json({ origin: team, settings: { appliesTo: ['owners', 'layer'] } })),
    http.get(`${url}/inherited`, () => HttpResponse.json({ effective: {}, provenance: {} })),
    http.get(`${url}/revisions`, () => HttpResponse.json([])),
    http.put(url, async ({ request }) => {
      const settings = await request.json()
      writes.push(settings)
      return HttpResponse.json({ origin: team, settings })
    }),
  )
  const user = userEvent.setup()
  renderWithProviders(<TriggerRuleEditor scope="team" ruleKey={team.key} />)
  const control = await screen.findByLabelText('Applies to', {}, MOUNT)
  expect(control).toHaveValue('layer,owners')
  await user.selectOptions(control, 'layer,authors,owners')
  await user.click(screen.getByRole('button', { name: 'Save rule' }))
  await waitFor(() => expect(writes).toEqual([{ appliesTo: ['layer', 'authors', 'owners'] }]))
})

test('opts into and out of direct code ownership in My review settings', async () => {
  const writes = serveRule('database')
  server.use(http.get('/api/review-me', () => HttpResponse.json({ login: 'alice', teams: [] })))
  const user = userEvent.setup()
  renderWithProviders(<MyReviewSettingsPage />)
  const ownerSwitch = () => screen.findByRole('switch', { name: /^Also apply to files I own/ })
  expect(await ownerSwitch()).not.toBeChecked()
  await user.click(await ownerSwitch())
  await user.click(screen.getByRole('button', { name: 'Save rule' }))
  await waitFor(() => expect(writes).toEqual([{ updates: 'Command', includeDrafts: false, appliesTo: ['owners'] }]))
  await waitFor(async () => expect(await ownerSwitch()).toBeEnabled())
  expect(await ownerSwitch()).toBeChecked()
  await user.click(await ownerSwitch())
  await user.click(screen.getByRole('button', { name: 'Save rule' }))
  await waitFor(() => expect(writes.at(-1)).toEqual({ updates: 'Command', includeDrafts: false }))
})

test('previews CODEOWNERS anchoring, folder matches and wildcard boundaries', () => {
  const match = (pattern: string, file: string) => matchingPathEntry([{ match: [pattern] }], file, []) === 0
  expect(match('docs/', 'src/docs/nested/a.md')).toBe(true)
  expect(match('/docs/', 'src/docs/a.md')).toBe(false)
  expect(match('docs/*', 'docs/a.md')).toBe(true)
  expect(match('docs/*', 'docs/nested/a.md')).toBe(false)
  expect(match('docs/**/a?.md', 'docs/a1.md')).toBe(true)
  expect(match('docs/**/a?.md', 'docs/nested/a2.md')).toBe(true)
  expect(match('docs/**/a?.md', 'src/docs/nested/a2.md')).toBe(false)
  expect(match('docs/**', 'Docs/a.md')).toBe(false)
  expect(match('docs/a[.md', 'docs/a[.md')).toBe(false)
  expect(match('docs/a].md', 'docs/a].md')).toBe(false)
  expect(match('docs/a\\.md', 'docs/a\\.md')).toBe(false)
  expect(matchingPathEntry([{ owners: ['@acme/docs'] }], 'unrelated.cs', ['@ACME/docs'])).toBe(0)
})

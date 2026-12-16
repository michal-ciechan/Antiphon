import { HttpResponse, http } from 'msw'
import { afterEach, describe, expect, it } from 'vitest'
import { renderWithProviders, screen, settleQueries, userEvent, waitFor, within } from '../../test/utils'
import { server } from '../../test/mocks/server'
import { ConfigurationSettingsTab } from './ConfigurationSettingsTab'

const catalog = {
  overridesEnabled: true,
  loadedAt: '2026-12-14T17:00:00Z',
  error: null,
  entries: [
    { key: 'Resilience:Retries', value: '5', runningValue: '5', secret: false, source: 'database', live: true, pendingRestart: false,
      override: { value: '5', revision: 2, updatedBy: 'ops', updatedAt: '2026-12-14T16:00:00Z', reason: 'flaky db' }, refused: null },
    { key: 'Review:MaxRounds', value: '4', runningValue: '3', secret: false, source: 'database', live: false, pendingRestart: true,
      override: { value: '4', revision: 1, updatedBy: 'ops', updatedAt: '2026-12-14T16:00:00Z', reason: null }, refused: null },
    { key: 'GitHub:Token', value: null, runningValue: null, secret: true, source: 'environment', live: false, pendingRestart: false,
      override: null, refused: null },
    { key: 'Logging:LogLevel:Default', value: 'Information', runningValue: 'Information', secret: false, source: 'appsettings.json',
      live: false, pendingRestart: false, override: null, refused: null },
  ],
}

const runnerView = {
  overrides: [
    { scope: 'runner:win-1', key: 'SessionRunner:Herdr:MinProtocol', value: '22', revision: 1, updatedBy: 'ops',
      updatedAt: '2026-12-14T16:00:00Z', reason: 'herdr 0.9' },
  ],
  runners: [
    { runnerId: 'win-1', connected: true, supported: true, digest: 'abc', count: 2, pushedAt: '2026-12-14T16:01:00Z',
      applied: ['SessionRunner:Herdr:MinProtocol', 'SessionRunner:MaxSessions'], refused: [{ key: 'PhoneHome:ServerUrl', refusal: 'bootstrap' }],
      pendingRestart: ['SessionRunner:MaxSessions'], error: null },
  ],
}

function serve(onPut?: (body: Record<string, unknown>) => Response | Promise<Response>) {
  server.use(
    http.get('/api/settings/catalog', () => HttpResponse.json(catalog)),
    http.get('/api/settings/runners', () => HttpResponse.json(runnerView)),
    http.get('/api/session-runners', () => HttpResponse.json([])),
    http.put('/api/settings/overrides', async ({ request }) => {
      const body = (await request.json()) as Record<string, unknown>
      return onPut ? onPut(body) : HttpResponse.json({})
    }),
  )
}

afterEach(() => window.history.pushState({}, '', '/'))

const list = 'Review:Policy:QueueFilters'

async function fillRow(path: string) {
  await userEvent.click(await screen.findByRole('button', { name: 'Add list row' }))
  await userEvent.type(screen.getByLabelText('List path'), path)
  await userEvent.type(screen.getByLabelText('Field 1'), 'Name')
  await userEvent.type(screen.getByLabelText('Value 1'), 'Hide bots')
  await userEvent.type(screen.getByLabelText('Field 2'), 'Query')
  await userEvent.type(screen.getByLabelText('Value 2'), '-author:bot')
}

describe('ConfigurationSettingsTab', () => {
  it.each([
    { query: 'runner:win-1%20', scope: 'runner:win-1', path: 'SessionRunner:Rules', occupied: '0', next: '1' },
    // The server also trims U+0085 (NEXT LINE), which JavaScript's trim() leaves intact.
    { query: '%C2%85server%20', scope: 'server', path: list, occupied: '0', next: '1' },
    { query: 'server', scope: 'server', path: list, occupied: '9007199254740992', next: '9007199254740993' },
  ])('appends past occupied row $occupied for scope=$query without rewriting the URL', async ({ query, scope, path, occupied, next }) => {
    const bodies: Record<string, unknown>[] = []
    serve((body) => {
      bodies.push(body)
      return HttpResponse.json({})
    })
    const key = `${path}:${occupied}:Name`
    if (scope === 'server') {
      server.use(http.get('/api/settings/catalog', () => HttpResponse.json({
        ...catalog, entries: [{ ...catalog.entries[0], key }],
      })))
    } else {
      server.use(http.get('/api/settings/runners', () => HttpResponse.json({
        ...runnerView, overrides: [{ ...runnerView.overrides[0], key }],
      })))
    }
    const search = `?tab=configuration&scope=${query}&q=Query&overridden=1`
    window.history.pushState({}, '', `/settings${search}`)
    const { queryClient } = renderWithProviders(<ConfigurationSettingsTab />)
    await fillRow(path)
    await userEvent.click(screen.getByRole('button', { name: 'Create row' }))
    await settleQueries(queryClient)
    expect(bodies).toEqual([{ scope, reason: null, overrides: [
      { key: `${path}:${next}:Name`, value: 'Hide bots' },
      { key: `${path}:${next}:Query`, value: '-author:bot' },
    ] }])
    expect(window.location.search).toBe(search)
  })

  it('appends all fields in one batch past hidden indices and keeps the draft with every server problem', async () => {
    const bodies: Record<string, unknown>[] = []
    const problem = `${list}:11:Name is required. ${list}:11:Query is invalid.`
    serve((body) => {
      bodies.push(body)
      return HttpResponse.json({ title: 'Bad Request', detail: problem }, { status: 400 })
    })
    server.use(http.get('/api/settings/catalog', () => HttpResponse.json({
      ...catalog, entries: [2, 10].map((i) => ({ ...catalog.entries[3], key: `${list}:${i}:Name` })),
    })))
    window.history.pushState({}, '', '/settings?tab=configuration&overridden=1')
    renderWithProviders(<ConfigurationSettingsTab />)
    await fillRow(list)
    await userEvent.click(screen.getByRole('button', { name: 'Add field' }))
    await userEvent.type(screen.getByLabelText('Field 3'), 'Default')
    await userEvent.type(screen.getByLabelText('Value 3'), 'off')
    await userEvent.type(screen.getByLabelText('Reason'), '  queue  ')
    await userEvent.click(screen.getByRole('button', { name: 'Create row' }))
    expect(await screen.findByText(problem)).toBeVisible()
    expect(screen.getByLabelText('Value 2')).toHaveValue('-author:bot')
    expect(bodies).toEqual([{ scope: 'server', reason: 'queue', overrides: [
      { key: `${list}:11:Name`, value: 'Hide bots' },
      { key: `${list}:11:Query`, value: '-author:bot' },
      { key: `${list}:11:Default`, value: 'off' },
    ] }])
  })

  it('edits one field singly and removes the whole row even when a sibling is filtered out', async () => {
    const bodies: Record<string, unknown>[] = []
    serve((body) => {
      bodies.push(body)
      return HttpResponse.json({})
    })
    server.use(http.get('/api/settings/catalog', () => HttpResponse.json({
      ...catalog, entries: ['1:Name', '1:Query', '10:Name'].map((field) => ({ ...catalog.entries[0], key: `${list}:${field}` })),
    })))
    window.history.pushState({}, '', '/settings?tab=configuration&q=1:Name')
    renderWithProviders(<ConfigurationSettingsTab />)
    const row = await screen.findByTestId(`configuration-entry-${list}:1:Name`)
    expect(screen.queryByTestId(`configuration-entry-${list}:1:Query`)).toBeNull()
    await userEvent.click(within(row).getByRole('button', { name: 'Override' }))
    await userEvent.clear(screen.getByLabelText('Value'))
    await userEvent.type(screen.getByLabelText('Value'), 'New name')
    await userEvent.click(screen.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(bodies).toEqual([{ scope: 'server', reason: null, key: `${list}:1:Name`, value: 'New name' }]))
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())
    await userEvent.click(within(row).getByRole('button', { name: 'Remove row' }))
    const dialog = within(screen.getByRole('dialog'))
    expect(dialog.getByText(`${list}:1:Query`)).toBeVisible()
    await userEvent.type(dialog.getByLabelText('Reason'), 'retire')
    await userEvent.click(dialog.getByRole('button', { name: 'Remove row' }))
    await waitFor(() => expect(bodies.slice(1)).toEqual([{ scope: 'server', reason: 'retire', overrides: [
      { key: `${list}:1:Name`, value: null }, { key: `${list}:1:Query`, value: null },
    ] }]))
  })

  it('creates the first row in a runner scope and clears only that scope’s fields', async () => {
    const bodies: Record<string, unknown>[] = []
    const path = 'SessionRunner:Rules'
    const scope = 'runner:win-1'
    const fields = [{ key: `${path}:0:Name`, value: 'Hide bots' }, { key: `${path}:0:Query`, value: '-author:bot' }]
    serve((body) => {
      bodies.push(body)
      return HttpResponse.json({})
    })
    server.use(http.get('/api/settings/runners', () => HttpResponse.json({
      ...runnerView, overrides: [
        { ...runnerView.overrides[0], scope: 'runner:win-2', key: `${path}:0:Other` },
        ...(bodies.length === 1 ? fields.map((f) => ({ ...runnerView.overrides[0], ...f })) : []),
      ],
    })))
    window.history.pushState({}, '', `/settings?tab=configuration&scope=${scope}`)
    renderWithProviders(<ConfigurationSettingsTab />)
    await fillRow(path)
    await userEvent.click(screen.getByRole('button', { name: 'Create row' }))
    const row = await screen.findByTestId(`configuration-runner-override-${path}:0:Name`)
    expect(bodies).toEqual([{ scope, reason: null, overrides: fields }])
    await userEvent.click(within(row).getByRole('button', { name: 'Remove row' }))
    await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Remove row' }))
    await waitFor(() => expect(row).not.toBeInTheDocument())
    expect(bodies.slice(1)).toEqual([{ scope, reason: null, overrides: [
      { key: `${path}:0:Name`, value: null }, { key: `${path}:0:Query`, value: null },
    ] }])
  })

  it('lists server keys with source, live or restart and pending restart, hides secrets, and filters from the URL', async () => {
    serve()
    window.history.pushState({}, '', '/settings?tab=configuration&q=review')
    renderWithProviders(<ConfigurationSettingsTab />)
    const row = await screen.findByTestId('configuration-entry-Review:MaxRounds')
    expect(row).toHaveTextContent('running with 3 until restart')
    expect(row).toHaveTextContent('pending restart')
    expect(screen.queryByTestId('configuration-entry-Resilience:Retries')).not.toBeInTheDocument()

    await userEvent.clear(screen.getByTestId('configuration-filter'))
    expect(await screen.findByTestId('configuration-entry-Resilience:Retries')).toHaveTextContent('live')
    expect(screen.getByTestId('configuration-entry-GitHub:Token')).toHaveTextContent('set (secret, hidden)')
    expect(within(screen.getByTestId('configuration-entry-GitHub:Token')).queryByRole('button', { name: 'Override' })).toBeNull()

    await userEvent.click(screen.getByTestId('configuration-overridden-only'))
    await waitFor(() => expect(screen.queryByTestId('configuration-entry-Logging:LogLevel:Default')).not.toBeInTheDocument())
    expect(window.location.search).toContain('overridden=1')
  })

  it('saves a server override with its reason and shows the server refusal as is', async () => {
    const bodies: Record<string, unknown>[] = []
    serve((body) => {
      bodies.push(body)
      return HttpResponse.json({ title: 'Bad Request', detail: 'Review:MaxRounds=0 fails the settings\' own validation: ReviewSettings: MaxRounds must be at least 1.' },
        { status: 400 })
    })
    renderWithProviders(<ConfigurationSettingsTab />)
    const row = await screen.findByTestId('configuration-entry-Review:MaxRounds')
    await userEvent.click(within(row).getByRole('button', { name: 'Override' }))
    await userEvent.clear(screen.getByTestId('configuration-override-value'))
    await userEvent.type(screen.getByTestId('configuration-override-value'), '0')
    await userEvent.type(screen.getByTestId('configuration-override-reason'), 'try one round')
    await userEvent.click(screen.getByTestId('configuration-override-save'))
    expect(await screen.findByTestId('configuration-override-error')).toHaveTextContent('MaxRounds must be at least 1')
    expect(bodies).toEqual([{ key: 'Review:MaxRounds', value: '0', reason: 'try one round', scope: 'server' }])
  })

  it('shows one runner\'s overrides and what it applied, refused and waits to restart for, and adds an override in its scope', async () => {
    const bodies: Record<string, unknown>[] = []
    serve((body) => {
      bodies.push(body)
      return HttpResponse.json(runnerView)
    })
    window.history.pushState({}, '', '/settings?tab=configuration&scope=runner:win-1')
    renderWithProviders(<ConfigurationSettingsTab />)
    expect(await screen.findByTestId('configuration-runner-override-SessionRunner:Herdr:MinProtocol')).toHaveTextContent('herdr 0.9')
    const state = screen.getByTestId('configuration-runner-state-win-1')
    expect(state).toHaveTextContent('2 applied')
    expect(state).toHaveTextContent('Waiting for its restart: SessionRunner:MaxSessions')
    expect(state).toHaveTextContent('Refused PhoneHome:ServerUrl: bootstrap')

    await userEvent.click(screen.getByTestId('configuration-runner-add'))
    await userEvent.type(screen.getByTestId('configuration-override-key'), 'SessionRunner:Herdr:AllowUnverifiedProtocol')
    await userEvent.type(screen.getByTestId('configuration-override-value'), 'false')
    await userEvent.click(screen.getByTestId('configuration-override-save'))
    await waitFor(() => expect(bodies).toEqual([
      { key: 'SessionRunner:Herdr:AllowUnverifiedProtocol', value: 'false', reason: null, scope: 'runner:win-1' },
    ]))
  })
})

import { HttpResponse, http } from 'msw'
import { afterEach, describe, expect, it } from 'vitest'
import { renderWithProviders, screen, userEvent, waitFor, within } from '../../test/utils'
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

describe('ConfigurationSettingsTab', () => {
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

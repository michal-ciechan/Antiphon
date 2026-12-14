import { HttpResponse, http } from 'msw'
import { describe, expect, it, vi } from 'vitest'
import { renderWithProviders, screen, userEvent, waitFor } from '../../test/utils'
import { server } from '../../test/mocks/server'
import { SchedulesPage } from './SchedulesPage'
import { EMPTY_FORM, createBody, patchBody, targetText } from './scheduleForm'
import type { ScheduleDto } from '../../api/schedules'

vi.mock('@mantine/notifications', () => ({ notifications: { show: vi.fn() } }))

function schedule(overrides: Partial<ScheduleDto> = {}): ScheduleDto {
  return {
    id: 's1',
    name: 'Weekly review',
    kind: 'Delegate',
    repeat: 'Interval',
    repeatDescription: 'every 10080 min',
    timeZoneId: 'Europe/London',
    nextFireAt: '2026-12-08T08:00:00Z',
    nextFireAtLocal: '2026-12-08T08:00:00+00:00',
    enabled: true,
    missedGraceMinutes: 60,
    fireCount: 1,
    lastFiredAt: '2026-12-01T08:00:00Z',
    lastOutcome: 'Refused',
    lastOutcomeDetail: 'quota_low: refused',
    createdBy: 'task 3f2a',
    createdAt: '2026-11-30T12:00:00Z',
    updatedAt: '2026-11-30T12:00:00Z',
    concurrencyToken: 'tok-1',
    agentId: null,
    agentName: null,
    agentSlug: null,
    promptText: null,
    whenTargetDown: 'Skip',
    cardId: null,
    cardIdentifier: null,
    targetStatus: null,
    start: 'None',
    spendAcceptedAt: '2026-11-30T12:00:00Z',
    spendAcceptedBy: 'operator',
    fireAt: null,
    everyMinutes: 10080,
    anchorAt: '2026-11-30T12:00:00Z',
    atLocal: null,
    daysOfWeek: 0,
    delegate: { goal: 'Review the week', role: 'Review', workingDirectory: '/srv/repo' },
    creatorKind: 'Task',
    creatorEndNote: 'disabled: creating task 3f2a finished (Succeeded)',
    ...overrides,
  }
}

describe('SchedulesPage', () => {
  it('lists every kind with its owner, the creator-end note and the history with refusals', async () => {
    server.use(
      http.get('/api/schedules', () =>
        HttpResponse.json({
          schedules: [
            schedule(),
            schedule({ id: 's2', name: 'Ping', kind: 'Prompt', agentName: 'Orchestrator', repeat: 'Event', repeatDescription: 'on TaskFinished of t1, once', nextFireAt: null, nextFireAtLocal: null, lastOutcome: null, creatorEndNote: null, creatorKind: 'ByoaKey', createdBy: "key 'ci' (alice)" }),
          ],
        }),
      ),
      http.get('/api/schedules/s1', () =>
        HttpResponse.json(schedule({ fires: [{ id: 'f1', fireNumber: 1, dueAt: '2026-12-01T08:00:00Z', claimedAt: '2026-12-01T08:00:01Z', completedAt: null, outcome: 'Refused', detail: 'quota_low: refused', queuedMessageId: null, spawnedSessionId: null, manual: false }] })),
      ),
      http.get('/api/agents', () => HttpResponse.json([])),
      http.get('/api/boards', () => HttpResponse.json([])),
    )

    renderWithProviders(<SchedulesPage />)

    expect(await screen.findByText('Weekly review')).toBeInTheDocument()
    expect(screen.getByText('Review task')).toBeInTheDocument()
    expect(screen.getByText('Orchestrator')).toBeInTheDocument()
    expect(screen.getByText('waiting for the event')).toBeInTheDocument()
    expect(screen.getByTestId('creator-end-s1')).toHaveTextContent('disabled: creating task 3f2a finished (Succeeded)')
    expect(screen.getByText("key 'ci' (alice) (ByoaKey)")).toBeInTheDocument()

    await userEvent.click(screen.getByLabelText('History of Weekly review'))
    await waitFor(() => expect(screen.getByTestId('schedule-history-s1')).toHaveTextContent('quota_low: refused'))
  })

  it('shows a command fire with its commit, report link and log tail, and marks it seen', async () => {
    // GitHub #257: a Needs me item links to /schedules?schedule=<id>, which opens that schedule's history.
    window.history.pushState({}, '', '/schedules?schedule=c1')
    const seen: string[] = []
    const command = schedule({
      id: 'c1',
      name: 'herdr upstream',
      kind: 'Command',
      delegate: null,
      creatorEndNote: null,
      lastOutcome: 'CommandChanged',
      command: { repo: 'acme/tools', command: 'herdr-upstream-check', runner: 'win-1' },
    })
    let seenAt: string | null = null
    server.use(
      http.get('/api/schedules', () => HttpResponse.json({ schedules: [command] })),
      http.get('/api/schedules/c1', () =>
        HttpResponse.json({
          ...command,
          fires: [
            {
              id: 'f1', fireNumber: 1, dueAt: '2026-12-14T06:00:00Z', claimedAt: '2026-12-14T06:00:01Z', completedAt: '2026-12-14T06:02:00Z',
              outcome: 'CommandChanged', detail: 'herdr-upstream-check at 1111111111 on win-1: exit 0 in 2m00s, changed', queuedMessageId: null,
              spawnedSessionId: null, manual: false, commandSha: '1111111111222222222233333333334444444444', seenAt, seenBy: seenAt ? 'maintainer' : null,
              commandRun: {
                where: 'win-1', verdict: 'changed', exitCode: 0, timedOut: false, error: null, durationMs: 120_000, display: 'scripts/antiphon.cmd herdr-upstream-check',
                logTail: 'checking herdr\nv0.10.0 released', lastLine: null, status: 'changed', summary: 'v0.10.0 released',
                links: ['https://example.test/releases/v0.10.0'],
              },
            },
          ],
        }),
      ),
      http.post('/api/schedules/c1/fires/1/seen', ({ request }) => {
        seen.push(new URL(request.url).pathname)
        seenAt = '2026-12-14T07:00:00Z'
        return new HttpResponse(null, { status: 204 })
      }),
      http.get('/api/agents', () => HttpResponse.json([])),
      http.get('/api/boards', () => HttpResponse.json([])),
    )

    renderWithProviders(<SchedulesPage />)

    expect(await screen.findByText('herdr-upstream-check (acme/tools) on win-1')).toBeInTheDocument()
    const fire = await screen.findByTestId('command-fire-1')
    expect(fire).toHaveTextContent('at 1111111111 · on win-1 · exit 0 · 2m00s · scripts/antiphon.cmd herdr-upstream-check')
    expect(screen.getByText('https://example.test/releases/v0.10.0')).toHaveAttribute('href', 'https://example.test/releases/v0.10.0')
    expect(screen.getByText('Log tail')).toBeInTheDocument()

    await userEvent.click(screen.getByRole('button', { name: 'Got it' }))
    await waitFor(() => expect(seen).toEqual(['/api/schedules/c1/fires/1/seen']))
    expect(await screen.findByText('seen by maintainer')).toBeInTheDocument()
    window.history.pushState({}, '', '/')
  })

  it('passes the kind filter to the API', async () => {
    const seen: string[] = []
    server.use(
      http.get('/api/schedules', ({ request }) => {
        seen.push(new URL(request.url).search)
        return HttpResponse.json({ schedules: [] })
      }),
      http.get('/api/agents', () => HttpResponse.json([])),
      http.get('/api/boards', () => HttpResponse.json([])),
    )
    renderWithProviders(<SchedulesPage />)
    expect(await screen.findByText('No schedules match.')).toBeInTheDocument()
    expect(seen[0]).toBe('')
  })
})

describe('schedule form bodies', () => {
  it('builds a relative, idle-aware prompt and an event prompt', () => {
    const relative = createBody({ ...EMPTY_FORM, agent: 'orchestrator', promptText: 'check the build', waitForIdle: true, skipIfActive: true }, false)
    expect(relative).toMatchObject({ kind: 'Prompt', repeat: 'Once', inMinutes: 30, agent: 'orchestrator', waitForIdle: true, skipIfActive: true })
    expect(relative.fireAt).toBeUndefined()

    const onEvent = createBody(
      { ...EMPTY_FORM, timing: 'Event', agent: 'orchestrator', promptText: 'Done: {{task.result}}', triggerSubject: 't1', triggerOnce: true },
      false,
    )
    expect(onEvent).toMatchObject({ repeat: 'Event', triggerEvent: 'TaskFinished', triggerSubject: 't1', triggerOnce: true })
  })

  it('builds a delegate create with the spend accepted and an edit that keeps the task request', () => {
    const body = createBody({ ...EMPTY_FORM, kind: 'Delegate', name: 'Weekly', goal: 'Review', role: 'Review', workingDirectory: '/srv', timing: 'Interval', everyMinutes: 60 }, true)
    expect(body).toMatchObject({ kind: 'Delegate', repeat: 'Interval', everyMinutes: 60, acceptSpend: true })
    expect(body.delegate).toMatchObject({ goal: 'Review', role: 'Review', workingDirectory: '/srv' })

    const row = schedule()
    const patch = patchBody({ ...EMPTY_FORM, kind: 'Delegate', name: 'Weekly review', goal: 'Review harder', role: 'Review', workingDirectory: '/srv/repo', timing: 'Interval', everyMinutes: 10080, handOver: true }, row, true)
    expect(patch).toMatchObject({ concurrencyToken: 'tok-1', repeat: 'Interval', everyMinutes: 10080, onCreatorEnd: 'HandOver', acceptSpend: true })
    expect(patch.delegate).toMatchObject({ goal: 'Review harder', workingDirectory: '/srv/repo' })
    expect(patch.name).toBeUndefined()
    expect(targetText(row)).toBe('Review task')
  })

  it('builds a command create that names a declared command and an edit that keeps its host', () => {
    // GitHub #257: the body names the command; skipping while the previous run is open is the opposite of allowOverlap.
    const form = { ...EMPTY_FORM, kind: 'Command' as const, repo: ' acme/tools ', command: 'herdr-upstream-check', runner: '', timing: 'Daily' as const, skipIfPreviousOpen: true }
    const body = createBody(form, false)
    expect(body).toMatchObject({ kind: 'Command', repeat: 'Daily', atLocal: '09:00' })
    expect(body.command).toEqual({ repo: 'acme/tools', command: 'herdr-upstream-check', runner: 'server', allowOverlap: false })
    expect(body.skipIfPreviousOpen).toBeUndefined()

    const row = schedule({ kind: 'Command', delegate: null, command: { repo: 'acme/tools', command: 'herdr-upstream-check', runner: 'win-1', host: 'GitHub' } })
    const patch = patchBody({ ...form, runner: 'any', skipIfPreviousOpen: false }, row, false)
    expect(patch.command).toEqual({ repo: 'acme/tools', command: 'herdr-upstream-check', runner: 'any', allowOverlap: true, host: 'GitHub' })
    expect(patch.skipIfPreviousOpen).toBe(false)
    expect(targetText(row)).toBe('herdr-upstream-check (acme/tools) on win-1')
  })
})

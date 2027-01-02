import { HttpResponse, http } from 'msw'
import { beforeEach, describe, expect, it } from 'vitest'
import type { AttentionDto, AttentionItemDto, AttentionKind } from '../../api/attention'
import { renderWithProviders, screen, userEvent, waitFor, within } from '../../test/utils'
import { server } from '../../test/mocks/server'
import { AttentionPanel } from './AttentionPanel'

import { vi } from 'vitest'

vi.mock('@microsoft/signalr', () => {
  const connection = { on: () => {}, off: () => {}, onreconnected: () => {}, start: async () => {}, stop: async () => {}, invoke: async () => {}, state: 'Connected' }
  const builder = { withUrl: () => builder, withAutomaticReconnect: () => builder, configureLogging: () => builder, build: () => connection }
  return { HubConnectionBuilder: function () { return builder }, HubConnectionState: { Connected: 'Connected' }, LogLevel: { Warning: 3 } }
})
vi.mock('@mantine/notifications', () => ({ notifications: { show: vi.fn() } }))

function item(overrides: Partial<AttentionItemDto> & { kind: AttentionKind }): AttentionItemDto {
  return {
    severity: 'Warning',
    taskId: null,
    sessionId: null,
    agentId: null,
    messageId: null,
    title: overrides.kind,
    headline: 'something happened',
    evidence: '',
    sinceUtc: '2026-08-17T09:00:00Z',
    subtreeCostUsd: null,
    actions: [],
    ...overrides,
  }
}

function serve(payload: Partial<AttentionDto> & { items: AttentionItemDto[] }) {
  server.use(
    http.get('/api/attention', () =>
      HttpResponse.json<AttentionDto>({
        generatedAt: '2026-08-17T10:00:00Z',
        runnerConsulted: true,
        ...payload,
      }),
    ),
  )
}

describe('AttentionPanel', () => {
  it('pages through truncated parked messages and can return to the first page', async () => {
    server.use(http.get('/api/attention', ({ request }) => {
      const next = new URL(request.url).searchParams.get('parkedSkip') === '1'
      return HttpResponse.json({ generatedAt: '2026-11-15T00:00:00Z', runnerConsulted: true,
        items: [item({ kind: 'ParkedMessage', sessionId: 's1', messageId: next ? 'm2' : 'm1',
          headline: next ? 'second unresolved input' : 'first unresolved input' })],
        parkedMessagesTruncated: !next, parkedMessagesNextSkip: next ? 2 : 1 })
    }))
    renderWithProviders(<AttentionPanel />)
    expect(await screen.findByText('first unresolved input')).toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Next parked messages' }))
    expect(await screen.findByText('second unresolved input')).toBeInTheDocument()
    expect(screen.queryByText('first unresolved input')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Next parked messages' })).not.toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'First parked messages' }))
    expect(await screen.findByText('first unresolved input')).toBeInTheDocument()
  })

  it('CARD-1948 counts the parked census in the open badge and the Broken group', async () => {
    // One parked body is on this page. kindCounts is the fleet total. RecentFailure and
    // LandLegacyUnverified stay out of the open total, matching AttentionSummaryDto.
    serve({
      items: [
        item({ kind: 'ParkedMessage', severity: 'Error', sessionId: 's1', messageId: 'm1', title: 'Parked reply' }),
        item({ kind: 'RecentFailure', severity: 'Warning', taskId: 't1', title: 'A task that died' }),
        item({ kind: 'LandLegacyUnverified', severity: 'Info', taskId: 't2', title: 'Old land receipt' }),
      ],
      kindCounts: [
        { kind: 'ParkedMessage', count: 1003 },
        { kind: 'RecentFailure', count: 4 },
        { kind: 'LandLegacyUnverified', count: 2 },
      ],
      parkedMessagesTruncated: true,
    })
    renderWithProviders(<AttentionPanel />)
    expect(await screen.findByText('1003 open')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Broken/ })).toHaveTextContent('1003')
    expect(screen.queryByText('Nothing is stuck.')).not.toBeInTheDocument()
  })

  beforeEach(() => {
    window.history.replaceState(null, '', '/attention')
    HTMLElement.prototype.scrollTo = vi.fn()
  })

  it.each(['SessionUnowned', 'SessionStopStuck'] as const)(
    'opens a session-only %s inspection action and reads its transcript',
    async (kind) => {
      const reads: string[] = []
      let text = 'Transcript evidence for the ownerless session'
      server.use(http.get('/api/sessions/:id/transcript', ({ params, request }) => {
        const { search, searchParams } = new URL(request.url)
        reads.push(params.id + search)
        return HttpResponse.json({ sessionId: params.id, lastSequence: 1, entries: searchParams.has('since') ? [] : [{
          sequence: 1, kind: 'AssistantText', text, timestamp: '2026-08-17T09:00:00Z',
        }] })
      }))
      serve({ items: [item({ kind, sessionId: 'leak-session', actions: ['OpenDrawer'] })] })
      renderWithProviders(<AttentionPanel />)

      const row = await screen.findByTestId(`attention-row-${kind}`)
      await userEvent.click(within(row).getByRole('button', { name: 'Read it first' }))
      const drawer = await screen.findByRole('dialog', { name: /Session inspection/ })
      expect(await within(await within(drawer).findByTestId('reader-answer')).findByText('Transcript evidence for the ownerless session')).toBeInTheDocument()
      await waitFor(() => expect(reads).toEqual(['leak-session?last=2000', 'leak-session?since=1']))
      expect(new URLSearchParams(window.location.search).get('session')).toBe('leak-session')
      await userEvent.click(within(drawer).getByRole('button', { name: 'Close inspection' }))
      await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
      text = 'Updated transcript evidence'
      await userEvent.click(within(row).getByRole('button', { name: `Open ${kind}` }))
      expect(await screen.findByRole('dialog', { name: /Session inspection/ })).toBeInTheDocument()
      expect(await within(await screen.findByTestId('reader-answer')).findByText('Updated transcript evidence')).toBeInTheDocument()
    },
  )

  it('opens census inspection with all candidates and follows a candidate session', async () => {
    const census = {
      ...item({ kind: 'ZombieCensusReport', title: 'Zombie census: Unclaimed',
        conditionKey: 'zombie-census:Unclaimed', actions: ['OpenDrawer'],
        evidence: 'Only the first five candidates are previewed here.' }),
      censusCandidates: Array.from({ length: 7 }, (_, i) => ({
        pid: 100 + i, exe: `candidate-${i + 1}`, startUtc: null, workingSetGb: 0,
        cpuDeltaPercent: null, identityMethod: 'I1', sessionId: i === 6 ? 'census-session' : null,
        dbStatus: 'Running', agentName: `agent-${i + 1}`, class: 'Unclaimed', failedRules: [],
        futureAction: 'None', runnerClaimed: false, treeKillPid: 100 + i, isCandidate: true,
      })),
    }
    server.use(http.get('/api/sessions/census-session/transcript', () => HttpResponse.json({
      sessionId: 'census-session', lastSequence: 1, entries: [{ sequence: 1,
        kind: 'AssistantText', text: 'Seventh candidate transcript', timestamp: null }],
    })))
    serve({ items: [census] })
    renderWithProviders(<AttentionPanel />)
    const row = await screen.findByTestId('attention-row-ZombieCensusReport')
    await userEvent.click(within(row).getByRole('button', { name: 'Read it first' }))
    const drawer = await screen.findByRole('dialog', { name: /Census inspection/ })
    expect(within(drawer).getByText(/2026-08-17T09:00:00Z/)).toBeInTheDocument()
    for (let i = 1; i <= 7; i++) expect(within(drawer).getByText(`candidate-${i}`)).toBeInTheDocument()
    await userEvent.click(within(drawer).getByRole('link', { name: 'census-session' }))
    expect(await within(await screen.findByTestId('reader-answer')).findByText('Seventh candidate transcript')).toBeInTheDocument()
  })

  it('reads as reassurance when nothing is stuck', async () => {
    // THE common case, and the one that decides whether anybody keeps opening this tab. A blank
    // panel is indistinguishable from a broken one; this must say plainly that it looked and found
    // nothing, and name the exclusion so a visibly-busy fleet does not look like a missed row.
    serve({ items: [] })

    renderWithProviders(<AttentionPanel />)

    expect(await screen.findByText('Nothing is stuck.')).toBeInTheDocument()
    expect(screen.getByText(/merely slow is deliberately not listed/)).toBeInTheDocument()
    expect(screen.getByText('0 open')).toBeInTheDocument()
  })

  it('requests the full /attention projection, never the summary', async () => {
    const seen: string[] = []
    server.use(
      http.get('/api/attention', ({ request }) => {
        seen.push(new URL(request.url).pathname)
        return HttpResponse.json<AttentionDto>({
          generatedAt: '2026-08-17T10:00:00Z',
          runnerConsulted: true,
          items: [],
        })
      }),
      http.get('/api/attention/summary', ({ request }) => {
        seen.push(new URL(request.url).pathname)
        return HttpResponse.json({ open: 0, decisions: 0, generatedAt: '2026-08-17T10:00:00Z' })
      }),
    )

    renderWithProviders(<AttentionPanel />)

    expect(await screen.findByText('Nothing is stuck.')).toBeInTheDocument()
    expect(seen).toEqual(['/api/attention'])
  })

  it('groups rows by severity, most urgent first', async () => {
    serve({
      items: [
        item({ kind: 'BlockedQuestion', severity: 'Critical', title: 'Which branch?', taskId: 't1' }),
        item({ kind: 'DeadSession', severity: 'Error', title: 'Ship the upgrade', taskId: 't2' }),
        item({ kind: 'ChecksSpent', severity: 'Warning', title: 'Sweep the logs', taskId: 't3' }),
      ],
    })

    renderWithProviders(<AttentionPanel />)

    await screen.findByText('Which branch?')
    const headings = screen
      .getAllByText(/Needs you now|Broken|Suspect/)
      .map((node) => node.textContent)
    expect(headings).toEqual(['Needs you now', 'Broken', 'Suspect'])
    expect(screen.getByText('3 open')).toBeInTheDocument()
  })

  it('never lists a working session, because the server never sends one', async () => {
    // The product constraint, held at the client end: a task four hours into a thirty-minute
    // estimate whose session is mid-turn is absent from the payload, and the panel's answer to an
    // empty payload has to be "nothing is stuck" — not a placeholder, not an error. A client that
    // invented a row from any other signal would be re-deriving stuckness from a screen.
    serve({ items: [] })

    renderWithProviders(<AttentionPanel />)

    expect(await screen.findByTestId('attention-empty')).toBeInTheDocument()
    expect(screen.queryByTestId('attention-row-PastExpectedIdle')).not.toBeInTheDocument()
  })

  it('draws a ProgressStalled row with the stalled badge', async () => {
    serve({
      items: [
        item({
          kind: 'ProgressStalled',
          severity: 'Warning',
          title: 'CARD-0153 remaining slices',
          taskId: 't1',
          headline: 'Working with no novel progress for 38m. 14 rows in the last 45m, 2 distinct.',
        }),
      ],
    })

    renderWithProviders(<AttentionPanel />)

    expect(await screen.findByText('CARD-0153 remaining slices')).toBeInTheDocument()
    expect(screen.getByText('Stalled')).toBeInTheDocument()
    expect(screen.getByText(/no novel progress/)).toBeInTheDocument()
  })

  it('draws a BriefUndelivered row with the waiting-brief badge', async () => {
    serve({
      items: [
        item({
          kind: 'BriefUndelivered',
          severity: 'Warning',
          title: 'Reuse onto a warm Codex',
          taskId: 't1',
          headline: 'Brief still queued Pending after 12m; the session is working.',
        }),
      ],
    })

    renderWithProviders(<AttentionPanel />)

    expect(await screen.findByText('Reuse onto a warm Codex')).toBeInTheDocument()
    expect(screen.getByText('Brief waiting')).toBeInTheDocument()
    expect(screen.getByText(/Brief still queued Pending/)).toBeInTheDocument()
  })

  it('draws a CallerNoteUndelivered row with the waiting-note badge', async () => {
    serve({
      items: [
        item({
          kind: 'CallerNoteUndelivered',
          severity: 'Warning',
          title: 'Ship the upgrade',
          taskId: 't1',
          headline: 'Delegation note still Pending on caller session a1b2c3d4 after 11m.',
        }),
      ],
    })

    renderWithProviders(<AttentionPanel />)

    expect(await screen.findByText('Ship the upgrade')).toBeInTheDocument()
    expect(screen.getByText('Caller note waiting')).toBeInTheDocument()
    expect(screen.getByText(/still Pending/)).toBeInTheDocument()
  })

  it('draws a ReportUnsettled row with the waiting-report badge', async () => {
    serve({
      items: [
        item({
          kind: 'ReportUnsettled',
          severity: 'Warning',
          title: 'CARD-0286 follow-up',
          taskId: 't1',
          headline: 'Finished report is in the transcript; the task is still Dispatched.',
        }),
      ],
    })

    renderWithProviders(<AttentionPanel />)

    expect(await screen.findByText('CARD-0286 follow-up')).toBeInTheDocument()
    expect(screen.getByText('Report unsettled')).toBeInTheDocument()
    expect(screen.getByText(/still Dispatched/)).toBeInTheDocument()
  })

  it('draws a CardlessDetailsNoPrompt row with the needs-a-prompt badge', async () => {
    serve({
      items: [
        item({
          kind: 'CardlessDetailsNoPrompt',
          severity: 'Warning',
          title: 'gym-stats',
          agentId: 'a1',
          headline: 'Cardless start still idle after 3m because Details was not sent as a prompt.',
        }),
      ],
    })

    renderWithProviders(<AttentionPanel />)

    expect(await screen.findByText('gym-stats')).toBeInTheDocument()
    expect(screen.getByText('Details needs a prompt')).toBeInTheDocument()
    expect(screen.getByText(/still idle/)).toBeInTheDocument()
    expect(screen.getByText(/Details was not sent as a prompt/)).toBeInTheDocument()
  })

  it('shows the evidence, the age and the spend on the row', async () => {
    serve({
      items: [
        item({
          kind: 'PastExpectedIdle',
          severity: 'Warning',
          title: 'Migrate the board API',
          taskId: 't1',
          headline: 'Idle at the prompt after 3h20m against a 30m estimate.',
          evidence: 'GIT: commits=3 changed=1 untracked=0',
          subtreeCostUsd: 1.25,
        }),
      ],
    })

    renderWithProviders(<AttentionPanel />)

    expect(await screen.findByText(/Idle at the prompt after 3h20m/)).toBeInTheDocument()
    expect(screen.getByText(/commits=3/)).toBeInTheDocument()
    expect(screen.getByText('$1.25')).toBeInTheDocument()
    expect(screen.getByText('Idle past estimate')).toBeInTheDocument()
  })

  it('C514 renders a working remote-control modal with unproven input conversion', async () => {
    serve({
      items: [
        item({
          kind: 'RemoteControlModal',
          severity: 'Warning',
          title: 'orchestrator',
          sessionId: 's-rc',
          agentId: 'a-rc',
          headline: 'Remote Control menu blocks input',
          evidence: 'Observed 2026-09-13T16:47:44Z. Session is working. Esc withheld. Input conversion remains unproven.',
          actions: ['OpenAgent', 'OpenDrawer'],
        }),
      ],
    })

    renderWithProviders(<AttentionPanel />)

    expect(await screen.findByText('Remote Control menu blocks input')).toBeInTheDocument()
    expect(screen.getByText('RC menu blocks input')).toBeInTheDocument()
    expect(screen.getByText(/Input conversion remains unproven/)).toBeInTheDocument()
    expect(screen.getByText(/Esc withheld/)).toBeInTheDocument()
    expect(screen.queryByText(/Delivered/i)).not.toBeInTheDocument()
    expect(screen.queryByText(/Recovered/i)).not.toBeInTheDocument()
  })

  it('CARD-1156 F-5 the standing boot row tooltip claims no delivery and no automatic action', async () => {
    // The shape StandingBootAttentionProjection.Item emits for an operator-stage standing episode.
    serve({
      items: [
        item({
          kind: 'LivenessProbeFailed',
          severity: 'Error',
          title: 'orchestrator',
          sessionId: 's-standing',
          agentId: 'a-standing',
          headline: 'Standing boot stall needs an operator decision: no model reply 45m after the prompt.',
          evidence: [
            'Inspect the session or its transcript, then choose: keep waiting, reply through the session, '
              + 'or explicitly Stop and Start/resume the agent.',
            'Detection only: the session keeps running and keeps its seat; nothing is stopped, typed, '
              + 'restarted or latched automatically, and no deadline ends this episode.',
            'Prompt #12 (UserPrompt) at 2026-08-17 09:00:00Z, 45m ago; no qualifying model reply since.',
            'Boot notice due 2026-08-17 09:10:00Z.',
            'Operator decision due 2026-08-17 09:30:00Z.',
          ].join('\n'),
          sinceUtc: '2026-08-17T09:00:00Z',
          actions: ['OpenAgent', 'OpenDrawer'],
        }),
      ],
    })

    renderWithProviders(<AttentionPanel />)

    await userEvent.hover(await screen.findByText('No reply to boot prompt'))
    const tooltip = (await screen.findByRole('tooltip')).textContent ?? ''
    expect(tooltip).toContain('No qualifying model reply to the boot prompt has been seen')
    expect(tooltip).not.toContain('assistant, thinking, tool or turn-end')
    expect(tooltip).toContain('Warning from the boot notice threshold and as an Error from the operator decision threshold')
    expect(tooltip).toContain('the prompt time, its age and both due times')
    expect(tooltip).toContain('Detection only: Antiphon reports this and takes no automatic action on it')
    expect(tooltip).toContain('Open the agent or the session')
    expect(tooltip).toContain('reply through the session')
    // Stems, so inflections count too: 'retri' catches "retried" and "retries".
    for (const claim of ['deliver', 'restart', 'ladder', 'latch', 'retry', 'retri', 'kill', 'stop']) {
      expect(tooltip.toLowerCase(), claim).not.toContain(claim)
    }
  })

  it('CARD-1156 Review 8216918f/4bbc024a F-1 a recorded Error read under a clock rollback gets a tooltip with no clock claim and no retention promise', async () => {
    // The shape StandingBootAttentionProjection.Item emits when the operator stage is on record and the
    // read clock is prompt+7m, before the prompt+8m boot due (StandingBootAttentionTests
    // .C1156_Recorded_operator_stage_survives_clock_rollback, below-boot-due): Error, yet a 7m age.
    serve({
      items: [
        item({
          kind: 'LivenessProbeFailed',
          severity: 'Error',
          title: 'orchestrator',
          sessionId: 's-rollback',
          agentId: 'a-rollback',
          headline: 'Standing boot stall needs an operator decision: no model reply 7m00s after the prompt.',
          evidence: [
            'Inspect the session or its transcript, then choose: keep waiting, reply through the session, '
              + 'or explicitly Stop and Start/resume the agent.',
            'Detection only: the session keeps running and keeps its seat; nothing is stopped, typed, '
              + 'restarted or latched automatically, and no deadline ends this episode.',
            'Prompt #12 (UserPrompt) at 2026-08-17 09:00:00Z, 7m00s ago; no qualifying model reply since.',
            'Boot notice due 2026-08-17 09:08:00Z.',
            'Operator decision due 2026-08-17 09:20:00Z.',
          ].join('\n'),
          sinceUtc: '2026-08-17T09:00:00Z',
          actions: ['OpenAgent', 'OpenDrawer'],
        }),
      ],
    })

    renderWithProviders(<AttentionPanel />)

    expect(await screen.findByText(/7m00s ago; no qualifying model reply since/)).toBeInTheDocument()
    await userEvent.hover(screen.getByText('No reply to boot prompt'))
    const tooltip = (await screen.findByRole('tooltip')).textContent ?? ''
    // The true statements: the thresholds that raise each severity, computed from current facts, and where
    // the times are. Review 4bbc024a F-1: no promise that a recorded Error is kept (an unreadable receipt
    // falls back to the clock stage), so the tooltip states none.
    expect(tooltip).toContain('No qualifying model reply to the boot prompt has been seen')
    expect(tooltip).toContain('raised as a Warning from the boot notice threshold')
    expect(tooltip).toContain('as an Error from the operator decision threshold')
    expect(tooltip).toContain('both computed from the current facts of the session')
    expect(tooltip).toContain('the prompt time, its age and both due times')
    expect(tooltip).toContain('the session keeps running and keeps its seat')
    // No current-clock claim (this row is Error 1m before its boot due) and no automatic action.
    for (const claim of [
      'is past', 'has passed', 'past the', 'overdue',
      'deliver', 'restart', 'ladder', 'latch', 'retry', 'retri', 'kill', 'stop',
    ]) {
      expect(tooltip.toLowerCase(), claim).not.toContain(claim)
    }
    for (const promise of ['stays an error', 'stays error', 'recorded for the episode', 'moves backwards', 'clock later']) {
      expect(tooltip.toLowerCase(), promise).not.toContain(promise)
    }
  })

  it('opens the task drawer on the sibling tab when a task row is clicked', async () => {
    serve({
      items: [
        item({
          kind: 'BlockedQuestion',
          severity: 'Critical',
          title: 'Which branch should this land on?',
          taskId: '11111111-1111-1111-1111-111111111111',
        }),
      ],
    })

    renderWithProviders(<AttentionPanel />)
    await userEvent.click(await screen.findByRole('button', { name: /Open Which branch/ }))

    await waitFor(() => {
      const params = new URLSearchParams(window.location.search)
      expect(params.get('tab')).toBe('delegations')
      expect(params.get('task')).toBe('11111111-1111-1111-1111-111111111111')
    })
  })

  it('counts a FailureUnacknowledged row in open', async () => {
    serve({
      items: [
        item({
          kind: 'FailureUnacknowledged',
          severity: 'Error',
          title: 'A dispatch that never started',
          taskId: 't1',
        }),
        item({ kind: 'RecentFailure', severity: 'Warning', title: 'A task that died', taskId: 't2' }),
      ],
    })

    renderWithProviders(<AttentionPanel />)

    await screen.findByText('A dispatch that never started')
    expect(screen.getByText('1 open')).toBeInTheDocument()
    expect(screen.getByText('Failure unheard')).toBeInTheDocument()
  })

  it('collapses recent failures and keeps them out of the open count', async () => {
    // Failures are context. Counted with the rest they would make a healthy fleet look busy every
    // day, and the badge would stop meaning "somebody has to do something".
    serve({
      items: [
        item({ kind: 'BlockedQuestion', severity: 'Critical', title: 'Which branch?', taskId: 't1' }),
        item({ kind: 'RecentFailure', severity: 'Warning', title: 'A task that died', taskId: 't2' }),
      ],
    })

    renderWithProviders(<AttentionPanel />)

    await screen.findByText('Which branch?')
    expect(screen.getByText('1 open')).toBeInTheDocument()
    expect(screen.getByText('Recent failures')).toBeInTheDocument()
    await userEvent.click(screen.getByText('Recent failures'))
    expect(await screen.findByText('A task that died')).toBeInTheDocument()
  })

  it('says the runner was not consulted rather than implying nothing disagrees', async () => {
    // "Nobody asked" is a strictly weaker claim than "nothing disagrees", and collapsing the two
    // would let a runner that is down read as a clean bill of health.
    serve({ runnerConsulted: false, items: [] })

    renderWithProviders(<AttentionPanel />)

    expect(await screen.findByText('Runner not consulted')).toBeInTheDocument()
  })

  it('renders a session-only row inert instead of navigating nowhere', async () => {
    serve({
      items: [
        item({
          kind: 'ParkedMessage',
          severity: 'Error',
          title: 'Parked message to session 8f21ac0d',
          sessionId: 's1',
          messageId: 'm1',
        }),
      ],
    })

    renderWithProviders(<AttentionPanel />)

    expect(await screen.findByTestId('attention-row-ParkedMessage')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Open Parked message/ })).not.toBeInTheDocument()
  })

  // ---- slice 4: the actions ---------------------------------------------------------------------

  it('opens the operator abandon decision for unresolved Sent input', async () => {
    serve({ items: [item({ kind: 'ParkedMessage', severity: 'Error', sessionId: 'sess-1',
      messageId: 'msg-1', agentId: 'agent-1', title: 'Unconfirmed delivery',
      actions: ['OpenAgent', 'AbandonMessage'] })] })
    renderWithProviders(<AttentionPanel />)
    await userEvent.click(await screen.findByRole('button', { name: 'Abandon message' }))
    expect(await screen.findByText(/may have been delivered/)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Send now' })).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Confirm abandonment' })).toBeDisabled()
  })

  it('sends a parked message now, at the manual endpoint that bypasses parking', async () => {
    // CARD-0055 parks a message after it spends its delivery attempts and every AUTOMATIC path then
    // excludes it — deliberately. The manual send is the only thing left that moves it, and until
    // this slice there was no button anywhere that reached it.
    const sent: string[] = []
    serve({
      items: [
        item({
          kind: 'ParkedMessage',
          severity: 'Critical',
          title: 'Parked message to Family',
          sessionId: 'sess-1',
          messageId: 'msg-1',
          actions: ['SendNow', 'CancelMessage'],
        }),
      ],
    })
    server.use(
      http.post('/api/sessions/sess-1/messages/msg-1/send-now', () => {
        sent.push('send-now')
        return HttpResponse.json({ sessionId: 'sess-1', messages: [], working: false })
      }),
    )

    renderWithProviders(<AttentionPanel />)
    await userEvent.click(await screen.findByRole('button', { name: 'Send now' }))

    await waitFor(() => expect(sent).toEqual(['send-now']))
  })

  it('drops a parked message at the message endpoint, not the task one', async () => {
    const dropped: string[] = []
    serve({
      items: [
        item({
          kind: 'ParkedMessage',
          severity: 'Error',
          title: 'Parked message to Family',
          sessionId: 'sess-1',
          messageId: 'msg-1',
          actions: ['SendNow', 'CancelMessage'],
        }),
      ],
    })
    server.use(
      http.delete('/api/sessions/sess-1/messages/msg-1', () => {
        dropped.push('cancel')
        return HttpResponse.json({ sessionId: 'sess-1', messages: [], working: false })
      }),
    )

    renderWithProviders(<AttentionPanel />)
    await userEvent.click(await screen.findByRole('button', { name: 'Drop message' }))

    await waitFor(() => expect(dropped).toEqual(['cancel']))
  })

  it('answers a blocked delegate in place instead of sending the human to the drawer', async () => {
    const bodies: unknown[] = []
    serve({
      items: [
        item({
          kind: 'BlockedQuestion',
          severity: 'Critical',
          title: 'Which branch?',
          taskId: 'task-1',
          actions: ['Reply', 'Cancel', 'Escalate'],
        }),
      ],
    })
    server.use(
      http.post('/api/agent-tasks/task-1/reply', async ({ request }) => {
        bodies.push(await request.json())
        return HttpResponse.json({ id: 'task-1', status: 'Working' })
      }),
    )

    renderWithProviders(<AttentionPanel />)
    await userEvent.click(await screen.findByRole('button', { name: 'Answer it' }))
    await userEvent.type(
      await screen.findByRole('textbox', { name: 'Answer the delegate' }),
      'land it on master',
    )
    await userEvent.click(screen.getByRole('button', { name: 'Send answer' }))

    await waitFor(() => expect(bodies).toEqual([{ message: 'land it on master', origin: 'Web' }]))
  })

  it('leads a past-expected row with reading it, not with retrying it', async () => {
    // The ordering is the server's and it matters most here: a task that is merely finishing quietly
    // is the commonest thing on this list, and a Retry in the primary slot would put a second agent
    // on work that was about to report. The first button reads it; nothing here retries by reflex.
    serve({
      items: [
        item({
          kind: 'PastExpectedIdle',
          severity: 'Warning',
          title: 'Migrate the board API',
          taskId: 'task-9',
          actions: ['OpenDrawer', 'Retry', 'Cancel', 'Escalate'],
        }),
      ],
    })

    renderWithProviders(<AttentionPanel />)

    const row = await screen.findByTestId('attention-row-PastExpectedIdle')
    // The row body is itself a button (it navigates); the verbs are the ones without an aria-label.
    const labels = within(row)
      .getAllByRole('button')
      .filter((node) => !node.getAttribute('aria-label'))
      .map((node) => node.textContent)
    expect(labels[0]).toBe('Read it first')
    expect(labels).toContain('Retry')
  })

  it('never kills a session on one click — the confirm names the session', async () => {
    // The 2026-08-16 miss (CARD-0056) was a HEALTHY session the database had written off: the
    // operator's own working conversation. A one-click kill on this row would have ended it
    // mid-sentence, so the dialog has to say which session, and offer leaving it alone.
    const killed: string[] = []
    serve({
      items: [
        item({
          kind: 'SessionDisagreement',
          severity: 'Error',
          title: 'Antiphon-Opus',
          sessionId: 'cefed08a-1111-2222-3333-444444444444',
          evidence: 'Running since 2026-08-14 as pid 4120, in C:\\src\\Antiphon.',
          actions: ['KillSession'],
        }),
      ],
    })
    server.use(
      http.post('/api/sessions/cefed08a-1111-2222-3333-444444444444/kill', () => {
        killed.push('kill')
        return new HttpResponse(null, { status: 204 })
      }),
    )

    renderWithProviders(<AttentionPanel />)
    await userEvent.click(await screen.findByRole('button', { name: 'Kill session' }))

    // Nothing has been killed yet, and the dialog names the session it would end.
    expect(killed).toEqual([])
    expect(await screen.findByText('Kill session cefed08a?')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Leave it running' })).toBeInTheDocument()

    await userEvent.click(screen.getByRole('button', { name: 'Kill session cefed08a' }))
    await waitFor(() => expect(killed).toEqual(['kill']))
  })

  it('offers no verb it has no subject for', async () => {
    // The server names actions and ids in separate fields. A Retry button on a row with no taskId
    // would fail on click with a URL containing "null" — worse than not offering it.
    serve({
      items: [
        item({
          kind: 'RecentCriticalIncident',
          severity: 'Error',
          title: 'axc',
          agentId: 'agent-1',
          actions: ['OpenAgent', 'Retry'],
        }),
      ],
    })

    renderWithProviders(<AttentionPanel />)

    const row = await screen.findByTestId('attention-row-RecentCriticalIncident')
    expect(within(row).getByRole('button', { name: 'Open agent' })).toBeInTheDocument()
    expect(within(row).queryByRole('button', { name: 'Retry' })).not.toBeInTheDocument()
  })

  it('shows the spend even when it is zero', async () => {
    // $0 on a NeverStarted row is not noise — it is the row confirming the delegate never ran.
    serve({
      items: [
        item({ kind: 'NeverStarted', severity: 'Error', taskId: 't1', subtreeCostUsd: 0 }),
      ],
    })

    renderWithProviders(<AttentionPanel />)

    expect(await screen.findByText('$0')).toBeInTheDocument()
  })

  // ---- slice 5: the interpreter's reading -------------------------------------------------------

  it('renders the check interpreter’s reading verbatim, line breaks and all', async () => {
    // Slice 5 stores the specialist's 3-5 lines on the Check event, so the server can send THAT as
    // the evidence instead of six lines of raw counters. The panel must not reflow it: the reading's
    // shape is how it is read.
    serve({
      items: [
        item({
          kind: 'ChecksSpent',
          severity: 'Warning',
          title: 'Sweep the logs',
          taskId: 't1',
          evidence:
            'The last check read it as:\nSTALLED — three commits, then 40 minutes of nothing.\nThe delegate is idle at the prompt with a finished branch.',
          actions: ['OpenDrawer'],
        }),
      ],
    })

    renderWithProviders(<AttentionPanel />)

    expect(await screen.findByText(/STALLED — three commits/)).toBeInTheDocument()
    expect(screen.getByText(/The last check read it as:/)).toBeInTheDocument()
  })

  it('CARD-1079 draws the seat kinds and keeps a known row', async () => {
    serve({
      items: [
        item({ kind: 'ChecksSpent', title: 'Known row stays', headline: 'budget spent' }),
        item({ kind: 'SeatIdle' as AttentionKind, title: 'Idle on server2', headline: 'idle 40m' }),
        item({ kind: 'OccupancyDivergence' as AttentionKind, title: 'server2 divergence', headline: '10 in flight, 2 working' }),
        item({ kind: 'SlotOrphan' as AttentionKind, title: 'orphan seat', headline: 'occupying orphan' }),
      ],
    })
    renderWithProviders(<AttentionPanel />)
    expect(await screen.findByTestId('attention-row-ChecksSpent')).toHaveTextContent('Known row stays')
    expect(screen.getByTestId('attention-row-SeatIdle')).toHaveTextContent('Idle seat')
    expect(screen.getByTestId('attention-row-OccupancyDivergence')).toHaveTextContent('Seats above Working')
    expect(screen.getByTestId('attention-row-SlotOrphan')).toHaveTextContent('Orphan slot')
  })

  it('CARD-1079 draws an unknown future kind without dropping a known row', async () => {
    serve({
      items: [
        item({ kind: 'ChecksSpent', title: 'Known row stays' }),
        item({
          kind: 'FutureKind' as AttentionKind,
          title: 'Future kind row',
          headline: 'server sent a new kind',
        }),
      ],
    })
    renderWithProviders(<AttentionPanel />)
    expect(await screen.findByTestId('attention-row-ChecksSpent')).toHaveTextContent('Known row stays')
    const future = screen.getByTestId('attention-row-FutureKind')
    expect(future).toHaveTextContent('Unknown kind')
    expect(future).toHaveTextContent('Future kind row')
    expect(future).toHaveTextContent('server sent a new kind')
  })
})

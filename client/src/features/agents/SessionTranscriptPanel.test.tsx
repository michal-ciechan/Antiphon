import { HttpResponse, http } from 'msw'
import { describe, expect, it, vi } from 'vitest'
import { server } from '../../test/mocks/server'
import { renderWithProviders, screen, userEvent, waitFor, within } from '../../test/utils'
import type { TranscriptEntryDto } from '../../api/sessions'
import { SuggestionContext } from '../../shared/suggestions'
import { SessionTranscriptPanel } from './SessionTranscriptPanel'
import {
  buildTurns,
  computeTurnMetrics,
  formatDuration,
  formatTokens,
  isWorking,
  mergeTranscriptEntries,
} from './transcriptModel'

function entry(
  sequence: number,
  kind: string,
  text: string | null = null,
  extra: Partial<TranscriptEntryDto> = {},
): TranscriptEntryDto {
  return {
    sequence,
    kind,
    uuid: null,
    parentUuid: null,
    timestamp: null,
    role: null,
    text,
    toolName: null,
    toolInput: null,
    toolUseId: null,
    toolIsError: null,
    stopReason: kind === 'TurnEnd' ? 'end_turn' : null,
    ...extra,
  }
}

const hub = vi.hoisted(() => ({ reconnected: () => {} }))

vi.mock('@microsoft/signalr', () => {
  const connection = { on: () => {}, off: () => {}, onreconnected: (run: () => void) => { hub.reconnected = run }, start: async () => {}, stop: async () => {}, invoke: async () => {}, state: 'Connected' }
  const builder = { withUrl: () => builder, withAutomaticReconnect: () => builder, configureLogging: () => builder, build: () => connection }
  return { HubConnectionBuilder: function () { return builder }, HubConnectionState: { Connected: 'Connected' }, LogLevel: { Warning: 3 } }
})

const at = (seconds: number) => new Date(Date.UTC(2026, 6, 30, 10, 0, seconds)).toISOString()

// Compaction's own synthetic USER record (CARD-0041); the full wording is pinned by the headed
// canary, the prefix is what the rule matches.
const CONTINUATION =
  'This session is being continued from a previous conversation that ran out of context. ' +
  'The conversation is summarized below:'

describe('SessionTranscriptPanel', () => {
  // CARD-2940: a standing session has 80,000 lines, and every lost connection loaded them all again.
  it('after a lost connection it asks only for what came after the last stored line', async () => {
    Element.prototype.scrollTo ??= () => {} // jsdom has none
    const asked: (string | null)[] = []
    server.use(
      http.get('/api/sessions/s1/transcript', ({ request }) => {
        asked.push(new URL(request.url).searchParams.get('since'))
        return HttpResponse.json(asked.length === 1
          ? { sessionId: 's1', entries: [entry(41, 'UserPrompt', 'first question')], lastSequence: 41 }
          : { sessionId: 's1', entries: [entry(42, 'AssistantText', 'missed while away')], lastSequence: 42 })
      }),
    )
    renderWithProviders(<SessionTranscriptPanel sessionId="s1" />)
    await screen.findAllByText(/first question/)

    hub.reconnected()
    await screen.findAllByText(/missed while away/)
    hub.reconnected()
    await waitFor(() => expect(asked).toEqual(['0', '41', '42']))
    expect(screen.getAllByText(/first question/).length).toBeGreaterThan(0)
  })

  it('opens with the newest lines and brings the older ones on request', async () => {
    Element.prototype.scrollTo ??= () => {} // jsdom has none
    const asked: string[] = []
    let broken = false
    const lines = [1, 2, 3].flatMap((n) => [
      entry(n * 10, 'UserPrompt', `question ${n}`, { uuid: `q${n}` }), entry(n * 10 + 1, 'AssistantText', `reply ${n}`, { uuid: `a${n}` }),
      entry(n * 10 + 2, 'TurnEnd', null, { uuid: `e${n}` }),
    ])
    server.use(
      http.get('/api/sessions/s1/transcript', ({ request }) => {
        const { search, searchParams } = new URL(request.url)
        asked.push(search)
        if (broken) return new HttpResponse(null, { status: 500 })
        const since = searchParams.get('since')
        const before = Number(searchParams.get('before') ?? 99)
        const entries = since ? lines.filter((l) => l.sequence > Number(since)) : lines.filter((l) => l.sequence < before).slice(-3)
        return HttpResponse.json({
          sessionId: 's1', entries, lastSequence: 32, ...(!since && entries[0].sequence > 10 ? { hasEarlier: true } : {}),
        })
      }),
    )
    renderWithProviders(
      <SuggestionContext.Provider value={new Set(['session-newest-lines'])}><SessionTranscriptPanel sessionId="s1" /></SuggestionContext.Provider>,
    )
    await screen.findByText('Newest 1 turn')
    expect(screen.queryByTestId('reader-prompt')).not.toBeInTheDocument()

    hub.reconnected()
    await waitFor(() => expect(asked).toEqual(['?last=2000', '?since=32']))
    broken = true
    await userEvent.click(screen.getByRole('button', { name: 'Show older' }))
    const again = await screen.findByRole('button', { name: 'Could not load, try again' })
    broken = false
    await userEvent.click(again)
    await screen.findByText('Newest 2 turns')
    await userEvent.click(screen.getByRole('button', { name: 'Show older' }))
    await screen.findByText('3 turns')
    expect(asked.slice(2)).toEqual(['?last=2000&before=30', '?last=2000&before=30', '?last=2000&before=20'])
    expect(screen.queryByRole('button', { name: 'Show older' })).not.toBeInTheDocument()
    expect(screen.getByTestId('reader-prompt')).toHaveTextContent('question 1')
  })

  it('starts over when the session was numbered anew after its conversation was removed', async () => {
    Element.prototype.scrollTo ??= () => {} // jsdom has none
    let lines = [entry(41, 'UserPrompt', 'the removed question', { uuid: 'a' })]
    server.use(
      http.get('/api/sessions/s1/transcript', ({ request }) => {
        const since = Number(new URL(request.url).searchParams.get('since'))
        const last = lines.at(-1)!.sequence
        return HttpResponse.json({ sessionId: 's1', entries: lines.filter((l) => l.sequence > since), lastSequence: last })
      }),
    )
    renderWithProviders(<SessionTranscriptPanel sessionId="s1" />)
    await screen.findAllByText(/the removed question/)

    lines = [entry(1, 'UserPrompt', 'the new question', { uuid: 'b' })]
    hub.reconnected()
    await screen.findAllByText(/the new question/)
    expect(screen.queryByText(/the removed question/)).not.toBeInTheDocument()
  })

  it('unbound live session shows the banner and an Unbound badge, not Idle / No transcript yet', () => {
    renderWithProviders(
      <SessionTranscriptPanel
        sessionId="s1"
        initialEntries={[]}
        transcriptBinding="unbound"
        liveStatus="Running"
        agentId="a1"
      />,
    )
    expect(screen.getByTestId('unbound-banner')).toHaveTextContent(
      'This session has no transcript bound',
    )
    expect(screen.getByTestId('unbound-banner')).toHaveTextContent('See incidents.')
    expect(screen.getByTestId('unbound-badge')).toHaveTextContent('Unbound')
    expect(screen.queryByText(/No transcript yet/)).not.toBeInTheDocument()
    expect(screen.queryByText('Idle')).not.toBeInTheDocument()
  })

  it('awaiting input stays neutral and explains the first-prompt wait', () => {
    renderWithProviders(
      <SessionTranscriptPanel
        sessionId="s1"
        initialEntries={[]}
        transcriptBinding="awaiting-input"
        liveStatus="Running"
        startedAt="2026-07-30T09:58:00Z"
        agentId="a1"
      />,
    )
    expect(screen.getByTestId('awaiting-input-badge')).toHaveTextContent('Idle · no transcript yet')
    expect(screen.getByTestId('awaiting-input-message')).toHaveTextContent(
      'Nothing has been sent to this session since it started',
    )
    expect(screen.getByTestId('awaiting-input-message')).toHaveTextContent(
      'The transcript is created at the first prompt',
    )
    expect(screen.queryByTestId('unbound-badge')).not.toBeInTheDocument()
    expect(screen.queryByTestId('unbound-banner')).not.toBeInTheDocument()
  })
})

describe('SessionTranscriptPanel with lines', () => {
  const talk = [entry(1, 'UserPrompt', 'Fix the lease', { timestamp: at(0) }), entry(2, 'AssistantText', 'It is fixed.', { timestamp: at(5) }), entry(3, 'TurnEnd', null, { timestamp: at(6) })]

  it('shows the last answer first, and offers the tree only where the server keeps the lines', () => {
    const first = renderWithProviders(<SessionTranscriptPanel sessionId="s1" initialEntries={talk} />)
    expect(within(screen.getByTestId('reader-answer')).getByText('It is fixed.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Download transcript' })).toBeInTheDocument()
    expect(screen.queryByRole('radio', { name: 'Tree' })).toBeNull()
    first.unmount()
    renderWithProviders(<SessionTranscriptPanel sessionId="s1" initialEntries={talk} traceToggle />)
    expect(screen.getByRole('radio', { name: 'Tree' })).toBeInTheDocument()
  })

  it('keeps what is being typed when the first lines arrive', async () => {
    Object.defineProperty(HTMLElement.prototype, 'scrollTo', { configurable: true, value: vi.fn() })
    let send: ((entries: TranscriptEntryDto[]) => void) | null = null
    server.use(http.get('/api/sessions/:id/transcript', () => new Promise((done) => { send = (entries) => done(HttpResponse.json({ sessionId: 's1', entries })) })))
    renderWithProviders(<SessionTranscriptPanel sessionId="s1" withComposer />)
    await userEvent.type(screen.getByRole('textbox'), 'and the tests')
    await waitFor(() => expect(send).not.toBeNull())
    send!(talk)
    expect(await screen.findByTestId('session-reader')).toBeInTheDocument()
    expect(screen.getByRole('textbox')).toHaveValue('and the tests')
  })
})

describe('isWorking', () => {
  it('reads working while activity outranks the last turn end', () => {
    expect(
      isWorking([entry(1, 'UserPrompt'), entry(2, 'AssistantText'), entry(3, 'TurnEnd'), entry(4, 'AssistantText')]),
    ).toBe(true)
  })

  it('reads idle once the last meaningful entry is a turn end', () => {
    expect(isWorking([entry(1, 'UserPrompt'), entry(2, 'AssistantText'), entry(3, 'TurnEnd')])).toBe(false)
  })

  // CARD-0006 pins this deliberately, because it looks like a bug and is not: a session with NO
  // transcript reads IDLE. Every launch depends on it — the boot prompt and launch note are queued
  // WhenIdle BEFORE any transcript exists — and since the runner now REFUSES to bind a transcript
  // it cannot prove is the session's, a transcript-less session is a state operators will actually
  // see. "Empty means working" would deadlock those sessions instead of merely degrading them.
  it('reads idle with no entries at all (a session whose transcript never bound)', () => {
    expect(isWorking([])).toBe(false)
  })

  // The PR 6 pair: a compaction after the last turn end must NOT read as working — the server's
  // IsWorkingAsync has the same exclusion, and both sides drifting apart shows phantom activity.
  it('ignores compact boundary entries (compaction is housekeeping, not work)', () => {
    expect(
      isWorking([entry(1, 'UserPrompt'), entry(2, 'AssistantText'), entry(3, 'TurnEnd'), entry(4, 'CompactBoundary')]),
    ).toBe(false)
  })

  it('still ignores turn titles', () => {
    expect(isWorking([entry(1, 'AssistantText'), entry(2, 'TurnEnd'), entry(3, 'TurnTitle')])).toBe(false)
  })

  it('ignores queued user prompts for working state', () => {
    expect(
      isWorking([
        entry(1, 'TurnEnd', null, { timestamp: at(10) }),
        entry(2, 'QueuedUserPrompt', 'a completion note accepted into the composer queue', { timestamp: at(20) }),
      ]),
    ).toBe(false)
  })

  it('ignores queue-operation housekeeping rows for working state', () => {
    expect(
      isWorking([
        entry(1, 'TurnEnd', null, { timestamp: at(10) }),
        entry(2, 'QueueEnqueue', 'Hi', { timestamp: at(20) }),
        entry(3, 'QueueDequeue', 'Hi', { timestamp: at(21) }),
        entry(4, 'QueueRemove', 'Hi', { timestamp: at(22) }),
      ]),
    ).toBe(false)
  })

  // Live miss 2026-07-29: an interrupted turn (Esc / rejected tool call) writes the
  // "[Request interrupted..." USER marker and no TurnEnd — the marker is the turn's end. Counting
  // it as activity showed a phantom permanently-working agent and stranded WhenIdle deliveries.
  it('reads idle after an interrupt marker (aborted turns have no TurnEnd)', () => {
    expect(
      isWorking([
        entry(1, 'UserPrompt', 'do the thing'),
        entry(2, 'ToolCall'),
        entry(3, 'UserPrompt', '[Request interrupted by user for tool use]'),
      ]),
    ).toBe(false)
    expect(
      isWorking([entry(1, 'UserPrompt', 'count to 100'), entry(2, 'UserPrompt', '[Request interrupted by user]')]),
    ).toBe(false)
  })

  it('does not treat a real user message mentioning interruption as a turn end', () => {
    expect(
      isWorking([entry(1, 'TurnEnd'), entry(2, 'UserPrompt', 'why was my [Request interrupted] earlier?')]),
    ).toBe(true)
  })

  // Live miss 2026-07-31: /model (and /clear etc.) write <command-name>/<local-command-stdout>
  // USER records with NO TurnEnd — counting them as activity read "working" forever and stranded
  // a queued Telegram delivery. Must stay in lockstep with the server's IsWorkingAsync.
  it('ignores local slash-command records (/model, /clear) — housekeeping, not work', () => {
    expect(
      isWorking([
        entry(1, 'UserPrompt', 'hi'),
        entry(2, 'TurnEnd'),
        entry(3, 'UserPrompt', '<command-name>/model</command-name>\n<command-message>model</command-message>'),
        entry(4, 'UserPrompt', '<local-command-stdout>Set model to Opus 5</local-command-stdout>'),
      ]),
    ).toBe(false)
    expect(
      isWorking([entry(1, 'TurnEnd'), entry(2, 'UserPrompt', '<command-name>/clear</command-name>')]),
    ).toBe(false)
  })

  it('still treats a real prompt after a slash command as working', () => {
    expect(
      isWorking([
        entry(1, 'TurnEnd'),
        entry(2, 'UserPrompt', '<command-name>/clear</command-name>'),
        entry(3, 'UserPrompt', 'now do the thing'),
      ]),
    ).toBe(true)
  })

  // Live miss 2026-08-08: entries lost during a server restart were backfilled later and
  // sequence-rebased ABOVE the already-persisted TurnEnd — record timestamps prove they predate
  // it, so the session is idle. Must stay in lockstep with the server's IsWorkingAsync.
  it('reads idle when higher-sequence activity is older by timestamp than the last turn end', () => {
    expect(
      isWorking([
        entry(1, 'AssistantText', 'turn output', { timestamp: at(0) }),
        entry(2, 'TurnEnd', null, { timestamp: at(30) }),
        entry(3, 'ToolCall', 'backfilled', { timestamp: at(10) }),
        entry(4, 'ToolResult', 'backfilled', { timestamp: at(11) }),
      ]),
    ).toBe(false)
  })

  it('reads idle when one stale backfill follows a clean same-timestamp turn end', () => {
    expect(
      isWorking([
        entry(1, 'AssistantText', 'clean turn output', { timestamp: at(30) }),
        entry(2, 'TurnEnd', null, { timestamp: at(30) }),
        entry(3, 'ToolResult', 'stale backfill', { timestamp: at(10) }),
      ]),
    ).toBe(false)
  })

  it('keeps a mixed backfill shape working when real activity follows the turn end', () => {
    expect(
      isWorking([
        entry(1, 'AssistantText', 'clean turn output', { timestamp: at(30) }),
        entry(2, 'TurnEnd', null, { timestamp: at(30) }),
        entry(3, 'UserPrompt', 'new work', { timestamp: at(60) }),
        entry(4, 'ToolResult', 'stale backfill', { timestamp: at(10) }),
      ]),
    ).toBe(true)
  })

  it('keeps reading working when the newest activity is genuinely newer than the last end', () => {
    expect(
      isWorking([
        entry(1, 'AssistantText', 'turn output', { timestamp: at(0) }),
        entry(2, 'TurnEnd', null, { timestamp: at(30) }),
        entry(3, 'UserPrompt', 'next piece of work', { timestamp: at(60) }),
      ]),
    ).toBe(true)
  })

  // Live miss 2026-08-11 (CARD-0041): a compacted session badged Working for two days. Two
  // post-compaction records escaped the exclusions — the RAW typed "/compact …" prompt (recorded
  // in addition to the <command-name> wrapper) and compaction's synthetic continuation prompt —
  // and no TurnEnd was ever coming. A MANUAL boundary is the turn's end; the continuation is not
  // activity. The real timestamps are non-monotonic (the boundary is stamped LATER than the
  // continuation that follows it), so the backfill override must not be what decides this.
  it('reads idle after a manual compaction (the real stored shape, real timestamps)', () => {
    expect(
      isWorking([
        entry(1, 'AssistantText', 'done', { timestamp: at(22) }),
        entry(2, 'TurnEnd', null, { timestamp: at(22) }),
        entry(3, 'UserPrompt', '/compact This session is being handed NEW work', { timestamp: at(430) }),
        entry(4, 'CompactBoundary', 'Context compacted (manual)', { timestamp: at(484) }),
        entry(5, 'UserPrompt', CONTINUATION, { timestamp: at(474) }),
        entry(6, 'UserPrompt', '<command-name>/compact</command-name>', { timestamp: at(430) }),
        entry(7, 'UserPrompt', '<local-command-stdout>Compacted</local-command-stdout>', { timestamp: at(484) }),
      ]),
    ).toBe(false)
  })

  it('ignores the compaction continuation prompt even when it is stamped after the boundary', () => {
    expect(
      isWorking([
        entry(1, 'TurnEnd', null, { timestamp: at(22) }),
        entry(2, 'CompactBoundary', 'Context compacted (manual)', { timestamp: at(484) }),
        entry(3, 'UserPrompt', CONTINUATION, { timestamp: at(510) }),
      ]),
    ).toBe(false)
  })

  // The deliberate non-exclusion: a prompt may legitimately begin with a slash, so raw text is
  // never matched — without a boundary to outrank it, it is real activity.
  it('still reads working on a raw /-prefixed prompt with no boundary', () => {
    expect(
      isWorking([entry(1, 'TurnEnd'), entry(2, 'UserPrompt', '/compact keep the API contract notes')]),
    ).toBe(true)
  })

  // Auto-compaction fires when a request starts over the context threshold — MID-turn. Treating
  // it as an end would badge a genuinely working agent idle.
  it('does not treat an auto compaction boundary as a turn end', () => {
    expect(
      isWorking([
        entry(1, 'TurnEnd', null, { timestamp: at(22) }),
        entry(2, 'UserPrompt', 'now do the big thing', { timestamp: at(60) }),
        entry(3, 'CompactBoundary', 'Context compacted (auto)', { timestamp: at(90) }),
        entry(4, 'UserPrompt', CONTINUATION, { timestamp: at(95) }),
      ]),
    ).toBe(true)
  })

  const inventedPreamble =
    '<system-reminder>\n<made-up-notice/>\nInvented notice that is not a user prompt.\n'

  it('reads idle when a structural preamble precedes the continuation sentence', () => {
    expect(
      isWorking([
        entry(1, 'TurnEnd', null, { timestamp: at(22) }),
        entry(2, 'UserPrompt', inventedPreamble + CONTINUATION, { timestamp: at(90) }),
      ]),
    ).toBe(false)
  })

  it('reads idle when an artifact tag precedes the continuation sentence', () => {
    const preamble = '<artifact-content-authored-by-others/>\nInvented notice.\n'
    expect(
      isWorking([
        entry(1, 'TurnEnd', null, { timestamp: at(22) }),
        entry(2, 'UserPrompt', preamble + CONTINUATION, { timestamp: at(90) }),
      ]),
    ).toBe(false)
  })

  it('stays working when the continuation sentence is past the preamble limit', () => {
    const preamble = '<system-reminder>\n' + 'x'.repeat(600)
    expect(
      isWorking([
        entry(1, 'TurnEnd', null, { timestamp: at(22) }),
        entry(2, 'UserPrompt', preamble + CONTINUATION, { timestamp: at(90) }),
      ]),
    ).toBe(true)
  })

  it('stays working when the turn continues after an automatic compaction', () => {
    expect(
      isWorking([
        entry(1, 'TurnEnd', null, { timestamp: at(22) }),
        entry(2, 'UserPrompt', 'now do the big thing', { timestamp: at(60) }),
        entry(3, 'CompactBoundary', 'Context compacted (auto)', { timestamp: at(90) }),
        entry(4, 'UserPrompt', inventedPreamble + CONTINUATION, { timestamp: at(95) }),
        entry(5, 'AssistantText', 'still working on the turn', { timestamp: at(100) }),
      ]),
    ).toBe(true)
  })

  // A relaunch of a session whose process died mid-turn writes this server-synthesized record —
  // there is no TurnEnd and never will be, so the boundary IS the turn's end.
  it('reads idle after a session restart boundary', () => {
    expect(
      isWorking([
        entry(1, 'UserPrompt', 'do the thing', { timestamp: at(0) }),
        entry(2, 'ToolCall', null, { timestamp: at(1) }),
        entry(3, 'SessionRestartBoundary', 'Session relaunched', { timestamp: at(120) }),
      ]),
    ).toBe(false)
  })
})

describe('buildTurns', () => {
  it('folds the interrupt marker into the running turn as its end, not a new turn', () => {
    const turns = buildTurns([
      entry(1, 'UserPrompt', 'do the thing'),
      entry(2, 'ToolCall'),
      entry(3, 'UserPrompt', '[Request interrupted by user for tool use]'),
      entry(4, 'UserPrompt', 'ok try differently'),
    ])
    expect(turns).toHaveLength(2)
    expect(turns[0].ended?.text).toContain('[Request interrupted')
    expect(turns[1].prompt?.text).toBe('ok try differently')
  })
})

describe('computeTurnMetrics', () => {
  it('counts usage once per distinct apiCallId (lines of one call repeat identical usage)', () => {
    // One API call → thinking + 2 tool calls, all repeating the same usage, then a second call.
    const usage = { apiCallId: 'msg_1', inputTokens: 2, outputTokens: 372, cacheReadTokens: 100, cacheCreationTokens: 50 }
    const turns = buildTurns([
      entry(1, 'UserPrompt', 'go', { timestamp: at(0) }),
      entry(2, 'Thinking', 'hm', { ...usage, timestamp: at(2) }),
      entry(3, 'ToolCall', null, { ...usage, timestamp: at(2) }),
      entry(4, 'ToolCall', null, { ...usage, timestamp: at(2) }),
      entry(5, 'AssistantText', 'done', {
        apiCallId: 'msg_2',
        inputTokens: 5,
        outputTokens: 100,
        cacheReadTokens: 0,
        cacheCreationTokens: 0,
        timestamp: at(9),
      }),
      entry(6, 'TurnEnd', null, {
        apiCallId: 'msg_2',
        inputTokens: 5,
        outputTokens: 100,
        cacheReadTokens: 0,
        cacheCreationTokens: 0,
        timestamp: at(10),
      }),
    ])
    const [m] = computeTurnMetrics(turns)
    expect(m.apiCalls).toBe(2)
    expect(m.inputTokens).toBe(7)
    expect(m.outputTokens).toBe(472)
    expect(m.cacheReadTokens).toBe(100)
    expect(m.cacheCreationTokens).toBe(50)
    expect(m.durationMs).toBe(10_000)
  })

  it('computes the idle gap between the previous turn end and the next prompt', () => {
    const turns = buildTurns([
      entry(1, 'UserPrompt', 'one', { timestamp: at(0) }),
      entry(2, 'TurnEnd', null, { timestamp: at(5) }),
      entry(3, 'UserPrompt', 'two', { timestamp: at(65) }),
      entry(4, 'TurnEnd', null, { timestamp: at(70) }),
    ])
    const metrics = computeTurnMetrics(turns)
    expect(metrics[0].idleBeforeMs).toBeNull()
    expect(metrics[1].idleBeforeMs).toBe(60_000)
    expect(metrics[1].durationMs).toBe(5_000)
  })

  it('uses the interrupt marker timestamp as the end of an interrupted turn', () => {
    const turns = buildTurns([
      entry(1, 'UserPrompt', 'go', { timestamp: at(0) }),
      entry(2, 'ToolCall', null, { timestamp: at(3) }),
      entry(3, 'UserPrompt', '[Request interrupted by user]', { timestamp: at(8) }),
    ])
    const [m] = computeTurnMetrics(turns)
    expect(m.durationMs).toBe(8_000)
  })

  it('leaves duration null while a turn is still running', () => {
    const turns = buildTurns([
      entry(1, 'UserPrompt', 'go', { timestamp: at(0) }),
      entry(2, 'ToolCall', null, { timestamp: at(3) }),
    ])
    expect(computeTurnMetrics(turns)[0].durationMs).toBeNull()
  })
})

describe('mergeTranscriptEntries', () => {
  // The live-miss scenario (2026-07-30): a session with prior relaunches has stored sequences far
  // ahead of the runner tailer's per-lifetime numbering, so live payload sequences COLLIDE with
  // already-loaded ones. Dedup is by line uuid; colliding live sequences are rebased past the max.
  it('accepts a live entry whose runner sequence collides with a loaded stored sequence', () => {
    const seen = new Set<string>()
    const counter = { maxSeq: 0 }
    const backlog = mergeTranscriptEntries(
      [],
      [
        entry(240, 'UserPrompt', 'old', { uuid: 'u-old-1' }),
        entry(241, 'TurnEnd', null, { uuid: 'u-old-2' }),
      ],
      seen,
      counter,
      false,
    )!
    // Live push: the runner's current tailer generation numbers this line 180 — already "seen" as
    // a sequence, but a brand-new line uuid. It must append AFTER the backlog, not vanish.
    const next = mergeTranscriptEntries(
      backlog,
      [entry(180, 'UserPrompt', 'new prompt', { uuid: 'u-new-1' })],
      seen,
      counter,
      true,
    )
    expect(next).not.toBeNull()
    expect(next!.map((e) => e.text)).toEqual(['old', null, 'new prompt'])
    expect(next![2].sequence).toBe(242)
  })

  it('drops entries whose uuid+kind was already merged and returns null when nothing is new', () => {
    const seen = new Set<string>()
    const counter = { maxSeq: 0 }
    const first = mergeTranscriptEntries(
      [],
      [entry(1, 'AssistantText', 'hi', { uuid: 'u1' })],
      seen,
      counter,
      false,
    )!
    expect(
      mergeTranscriptEntries(first, [entry(7, 'AssistantText', 'hi', { uuid: 'u1' })], seen, counter, true),
    ).toBeNull()
  })

  it('keeps distinct kinds from the same line uuid (text + turn end share a uuid)', () => {
    const seen = new Set<string>()
    const counter = { maxSeq: 0 }
    const next = mergeTranscriptEntries(
      [],
      [entry(1, 'AssistantText', 'done', { uuid: 'u1' }), entry(2, 'TurnEnd', null, { uuid: 'u1' })],
      seen,
      counter,
      false,
    )
    expect(next).toHaveLength(2)
  })
})

describe('formatters', () => {
  it('formats durations across magnitudes', () => {
    expect(formatDuration(850)).toBe('850ms')
    expect(formatDuration(12_400)).toBe('12.4s')
    expect(formatDuration(65_000)).toBe('1m 05s')
    expect(formatDuration(3_720_000)).toBe('1h 02m')
  })

  it('formats token counts', () => {
    expect(formatTokens(412)).toBe('412')
    expect(formatTokens(1_234)).toBe('1.2k')
    expect(formatTokens(3_400_000)).toBe('3.40M')
  })
})

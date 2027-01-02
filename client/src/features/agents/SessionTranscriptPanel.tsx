import { Alert, Anchor, Badge, Box, Group, Loader, Stack, Text } from '@mantine/core'
import { HubConnectionBuilder, HubConnectionState, LogLevel } from '@microsoft/signalr'
import { useEffect, useRef, useState } from 'react'
import { Link } from 'react-router'
import { getSessionTranscript, type SessionTranscriptPayload, type TranscriptEntryDto } from '../../api/sessions'
import { SessionTranscriptReader } from './SessionTranscriptReader'
import { SmartComposer } from './SmartComposer'
import { useNow } from '../trace-viewer/useNow'
import { formatDuration, mergeTranscriptEntries } from './transcriptModel'

const HUB_URL = '/hubs/antiphon'

export function SessionTranscriptPanel({
  sessionId,
  withComposer = false,
  composerCollapsed = false,
  fitHeight = false,
  initialEntries = null,
  transcriptBinding = null,
  liveStatus = null,
  startedAt = null,
  agentId = null,
  traceToggle = initialEntries == null,
}: {
  sessionId: string
  /** Show a message-entry composer at the bottom (send now / queue when idle / raw keystrokes). */
  withComposer?: boolean
  /** Composer starts as a single action row — the textbox only appears when pressed. */
  composerCollapsed?: boolean
  /** Fill the parent's height (flex) instead of the fixed embedded height. */
  fitHeight?: boolean
  /** Storybook/screenshot hook: render these entries statically — no HTTP fetch, no SignalR. */
  initialEntries?: TranscriptEntryDto[] | null
  /** CARD-0180 S4 / CARD-0190: runner bind from the live session DTO. */
  transcriptBinding?: 'bound' | 'unbound' | 'awaiting-input' | null
  liveStatus?: string | null
  /** The live session's existing start timestamp, used only for the neutral waiting copy. */
  startedAt?: string | null
  agentId?: string | null
  /**
   * GitHub #147: offer the Tree (the stored transcript as spans). Off by default for static
   * `initialEntries`, which have no server behind them.
   */
  traceToggle?: boolean
}) {
  const [entries, setEntries] = useState<TranscriptEntryDto[]>(initialEntries ?? [])
  const [loading, setLoading] = useState(initialEntries == null)
  // Merge bookkeeping lives in refs (NOT inside a setEntries updater — StrictMode double-invokes
  // updaters, and a seen-set mutated twice drops every entry on the second pass).
  const entriesRef = useRef<TranscriptEntryDto[]>(initialEntries ?? [])
  const seenRef = useRef<Set<string>>(new Set())
  const counterRef = useRef({ maxSeq: 0 })
  const viewportRef = useRef<HTMLDivElement>(null)
  const didInitialScroll = useRef(false)
  // Whether the user is (still) reading the live edge. Updated from SCROLL events, not measured
  // when entries arrive — by then the new content has already grown scrollHeight and the "am I
  // near the bottom?" answer is always no (live miss 2026-07-30: the view stopped following the
  // stream the moment a turn taller than the threshold landed).
  const stickToBottom = useRef(true)

  useEffect(() => {
    if (initialEntries != null) return
    let disposed = false
    entriesRef.current = []
    seenRef.current = new Set()
    counterRef.current = { maxSeq: 0 }
    didInitialScroll.current = false
    stickToBottom.current = true
    setEntries([])
    setLoading(true)

    const merge = (incoming: TranscriptEntryDto[], rebaseLive: boolean) => {
      const next = mergeTranscriptEntries(
        entriesRef.current, incoming, seenRef.current, counterRef.current, rebaseLive)
      if (next) {
        entriesRef.current = next
        setEntries(next)
      }
    }

    // The last stored line read over HTTP. A reconnect asks for what came after it: a long session is 100 MB from the start.
    let stored = 0
    const load = async () => {
      try {
        let data = await getSessionTranscript(sessionId, stored)
        if (data.lastSequence < stored) {
          // Retention removed the conversation and the session began to count again: what we have is gone from the server.
          data = await getSessionTranscript(sessionId)
          if (disposed) return
          entriesRef.current = []
          seenRef.current = new Set()
          counterRef.current = { maxSeq: 0 }
          setEntries([])
        }
        if (disposed) return
        merge(data.entries, false)
        stored = data.lastSequence
      } catch {
        /* keep whatever streamed live */
      } finally {
        if (!disposed) setLoading(false)
      }
    }

    const groupName = `session-${sessionId}`
    const connection = new HubConnectionBuilder()
      .withUrl(HUB_URL)
      .withAutomaticReconnect([0, 2000, 5000, 10000])
      .configureLogging(LogLevel.Warning)
      .build()

    const onEntry = (payload: SessionTranscriptPayload) => {
      if (payload.sessionId === sessionId) merge([payload], true)
    }
    connection.on('SessionTranscript', onEntry)
    connection.onreconnected(() => {
      void connection.invoke('JoinGroup', groupName).then(load)
    })

    void (async () => {
      try {
        await connection.start()
        await connection.invoke('JoinGroup', groupName)
      } catch {
        /* backlog still loads over HTTP */
      }
      await load()
    })()

    return () => {
      disposed = true
      connection.off('SessionTranscript', onEntry)
      if (connection.state === HubConnectionState.Connected) {
        void connection.invoke('LeaveGroup', groupName).finally(() => void connection.stop())
      } else {
        void connection.stop()
      }
    }
  }, [sessionId, initialEntries])

  // The newest activity lives at the bottom: jump there once the backlog first renders, then keep
  // following the stream while the user was reading the live edge (never fight a deliberate
  // scroll back through history).
  useEffect(() => {
    const viewport = viewportRef.current
    if (!viewport || loading || entries.length === 0) return
    const firstLoad = !didInitialScroll.current
    didInitialScroll.current = true
    if (firstLoad || stickToBottom.current)
      requestAnimationFrame(() => viewport.scrollTo({ top: viewport.scrollHeight }))
  }, [loading, entries.length])

  const awaitingInput = transcriptBinding === 'awaiting-input' && liveStatus === 'Running'
  const unboundLive = transcriptBinding === 'unbound' && liveStatus === 'Running'
  const empty = entries.length === 0
  const statusBadge = unboundLive ? (
    <Badge color="orange" variant="light" style={{ flexShrink: 0 }} data-testid="unbound-badge">Unbound</Badge>
  ) : awaitingInput ? (
    <Badge color="gray" variant="light" style={{ flexShrink: 0 }} data-testid="awaiting-input-badge">Idle · no transcript yet</Badge>
  ) : (
    <Badge color="green" variant="light" style={{ flexShrink: 0 }}>Idle</Badge>
  )

  return (
    <Stack gap="xs" style={fitHeight ? { minHeight: 0, height: '100%', flexGrow: 1 } : { minHeight: 0 }}>
      {empty ? (
        <Box mih={fitHeight ? 0 : 120} style={fitHeight ? { flexGrow: 1, overflow: 'auto' } : undefined}>
          <NothingYet loading={loading} unbound={unboundLive} awaitingInput={awaitingInput} startedAt={startedAt} agentId={agentId} />
        </Box>
      ) : (
        <SessionTranscriptReader sessionId={sessionId} entries={entries} fitHeight={fitHeight} viewportRef={viewportRef} tree={traceToggle}
          onScroll={() => {
            const v = viewportRef.current
            if (v) stickToBottom.current = v.scrollHeight - v.scrollTop - v.clientHeight < 120
          }} />
      )}
      {/* One message box for both states: a second one would lose what is typed when the first line arrives. */}
      {withComposer ? (
        <SmartComposer sessionId={sessionId} defaultMode="send-now" collapsible={composerCollapsed} actions={empty ? statusBadge : undefined} />
      ) : (
        empty && <Group gap="xs">{statusBadge}</Group>
      )}
    </Stack>
  )
}

/** Why there is nothing to read. */
function NothingYet({ loading, unbound, awaitingInput, startedAt, agentId }: {
  loading: boolean; unbound: boolean; awaitingInput: boolean; startedAt: string | null; agentId: string | null
}) {
  const now = useNow(awaitingInput)
  if (loading) return <Group justify="center" py="xl"><Loader size="sm" /></Group>
  if (unbound)
    return (
      <Alert color="orange" variant="light" data-testid="unbound-banner">
        This session has no transcript bound. Messages are typed into the terminal but nothing
        can be read back — the agent will look idle with 0 turns regardless of what it does.{' '}
        {agentId ? <Anchor component={Link} to={`/agents?agent=${agentId}&incidents=1`} size="sm">See incidents.</Anchor> : 'See incidents.'}
      </Alert>
    )
  if (awaitingInput) {
    const age = startedAt && !Number.isNaN(Date.parse(startedAt)) ? formatDuration(Math.max(0, now - Date.parse(startedAt))) : null
    return (
      <Text size="sm" c="dimmed" ta="center" py="xl" data-testid="awaiting-input-message">
        Nothing has been sent to this session since it started{age ? ` (${age} ago)` : ''}.
        {' '}The transcript is created at the first prompt — send one and it will bind.
      </Text>
    )
  }
  return (
    <Text size="sm" c="dimmed" ta="center" py="xl">
      No transcript yet. Send the agent a prompt and the structured turn-by-turn flow appears here.
    </Text>
  )
}

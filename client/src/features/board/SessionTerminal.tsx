import '@xterm/xterm/css/xterm.css'
import { Box, Stack, Text } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { useCallback, useEffect, useRef, useState } from 'react'
import { HubConnectionBuilder, HubConnectionState, LogLevel } from '@microsoft/signalr'
import { FitAddon } from '@xterm/addon-fit'
import type { AgentSessionSummaryDto } from '../../api/boards'
import { getApiErrorMessage } from '../../api/client'
import { getSessionBuffer, resizeSession, sendSessionInput } from '../../api/sessions'
import { useSuggestion } from '../../shared/suggestions'
import { TerminalKeypad } from './TerminalKeypad'
import { createTerminalCopyKeyHandler } from './terminalCopy'
import { createMirrorTerminal } from './terminalMirror'

interface SessionTerminalProps {
  session: AgentSessionSummaryDto
  fill?: boolean
}

interface AgentTextDeltaPayload {
  sessionId: string
  sequence: number
  text: string
}

const HUB_URL = '/hubs/antiphon'

export function SessionTerminal({ session, fill = false }: SessionTerminalProps) {
  const hostRef = useRef<HTMLDivElement | null>(null)
  const sessionId = session.id
  const inputEnabled = session.status === 'Running'
  // Touch devices / narrow viewports can't produce TUI keys (arrows, esc, tab, ctrl) — give them buttons.
  const showKeypad = useMediaQuery('(max-width: 48em), (pointer: coarse)')
  const deliveryErrors = useSuggestion('delivery-errors')
  const [failed, setFailed] = useState<{ sessionId: string; at: number; message: string } | null>(null)

  const sendKeys = useCallback((input: string) => {
    const sent = sendSessionInput(sessionId, input)
    if (!deliveryErrors) return
    const at = Date.now()
    sent.then(
      // Only a key pressed after the hint takes it away, not an answer that was already on its way.
      () => setFailed((shown) => (shown && shown.at > at ? shown : null)),
      (error: unknown) => setFailed({ sessionId, at: Date.now(), message: getApiErrorMessage(error, 'The key may not have arrived') }),
    )
  }, [deliveryErrors, sessionId])

  useEffect(() => {
    const host = hostRef.current
    if (!host) return

    let disposed = false
    let joined = false
    let backlogLoaded = false
    let lastAppliedSequence = 0
    const pendingDeltas: AgentTextDeltaPayload[] = []
    const groupName = `session-${sessionId}`
    const terminal = createMirrorTerminal({
      disableStdin: !inputEnabled,
    })
    const fitAddon = new FitAddon()
    terminal.loadAddon(fitAddon)
    terminal.open(host)
    terminal.attachCustomKeyEventHandler(createTerminalCopyKeyHandler(terminal))
    fitAddon.fit()

    const dataDisposable = terminal.onData((input) => {
      if (!inputEnabled) return
      sendKeys(input)
    })
    const resizeDisposable = terminal.onResize(({ cols, rows }) => {
      if (cols > 0 && rows > 0) {
        void resizeSession(sessionId, cols, rows)
      }
    })

    const connection = new HubConnectionBuilder()
      .withUrl(HUB_URL)
      .withAutomaticReconnect([0, 2000, 5000, 10000])
      .configureLogging(LogLevel.Warning)
      .build()

    const join = async () => {
      if (disposed || connection.state !== HubConnectionState.Connected) return
      await connection.invoke('JoinGroup', groupName)
      joined = true
    }

    const applyDelta = (payload: AgentTextDeltaPayload) => {
      if (payload.sessionId !== sessionId || payload.sequence <= lastAppliedSequence) return

      terminal.write(payload.text)
      lastAppliedSequence = payload.sequence
    }

    const replayBacklog = async (replace: boolean) => {
      let buffer
      try {
        buffer = await getSessionBuffer(sessionId)
      } catch {
        return
      }
      if (disposed) return

      backlogLoaded = true
      if (buffer.buffer && (!replace || buffer.lastSequence > lastAppliedSequence)) {
        if (replace) {
          terminal.clear()
        }
        terminal.write(buffer.buffer)
      }
      lastAppliedSequence = Math.max(lastAppliedSequence, buffer.lastSequence)

      for (const delta of pendingDeltas.sort((a, b) => a.sequence - b.sequence)) {
        applyDelta(delta)
      }
      pendingDeltas.length = 0
    }

    const onDelta = (payload: AgentTextDeltaPayload) => {
      if (payload.sessionId !== sessionId) return

      if (!backlogLoaded) {
        pendingDeltas.push(payload)
        return
      }

      applyDelta(payload)
    }

    connection.on('AgentTextDelta', onDelta)
    connection.onreconnected(() => {
      void (async () => {
        await join()
        await replayBacklog(true)
      })()
    })

    const resizeObserver = new ResizeObserver(() => {
      fitAddon.fit()
      if (terminal.cols > 0 && terminal.rows > 0) {
        void resizeSession(sessionId, terminal.cols, terminal.rows)
      }
    })
    resizeObserver.observe(host)

    void (async () => {
      try {
        await connection.start()
        await join()
      } catch {
        // Backlog remains useful even if the live connection is unavailable.
      }

      await replayBacklog(false)
    })()

    return () => {
      disposed = true
      resizeObserver.disconnect()
      dataDisposable.dispose()
      resizeDisposable.dispose()
      connection.off('AgentTextDelta', onDelta)
      if (joined && connection.state === HubConnectionState.Connected) {
        void connection.invoke('LeaveGroup', groupName).finally(() => void connection.stop())
      } else {
        void connection.stop()
      }
      terminal.dispose()
    }
  }, [inputEnabled, sendKeys, sessionId])

  return (
    <Stack gap="xs" h={fill ? '100%' : undefined} style={{ minHeight: 0 }}>
    <Box
      data-testid="session-terminal"
      h={fill ? undefined : 420}
      bg="#111317"
      style={{
        position: 'relative',
        flex: fill ? 1 : undefined,
        minHeight: fill ? 0 : undefined,
        border: '1px solid var(--mantine-color-dark-4)',
        borderRadius: 6,
        overflow: 'hidden',
      }}
    >
      <Box ref={hostRef} h="100%" />
      {/* Over the oldest lines: a row of its own would resize the agent's terminal. */}
      {failed?.sessionId === sessionId && (
        <Text
          data-testid="session-terminal-input-error"
          role="status"
          size="xs"
          c="red.3"
          px={8}
          py={2}
          style={{ position: 'absolute', top: 0, left: 0, right: 0, backgroundColor: '#2b1719', pointerEvents: 'none' }}
        >
          {failed.message}
        </Text>
      )}
      {!inputEnabled && (
        <Box
          data-testid="session-terminal-inactive-overlay"
          style={{
            position: 'absolute',
            inset: 0,
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'center',
            backgroundColor: 'rgba(17, 19, 23, 0.72)',
            backdropFilter: 'blur(1px)',
            pointerEvents: 'auto',
          }}
        >
          <Stack gap={4} align="center" px="md">
            <Text fw={700} size="sm">Session is not running</Text>
            <Text size="xs" c="dimmed" ta="center">
              Terminal input is disabled for {session.status.toLowerCase()} sessions.
            </Text>
            {session.agentKind === 'ClaudeCode' && (
              <Text size="xs" c="dimmed" style={{ fontFamily: 'var(--mantine-font-family-monospace)' }}>
                {session.id}
              </Text>
            )}
          </Stack>
        </Box>
      )}
    </Box>
      {showKeypad && inputEnabled && (
        <TerminalKeypad onKey={sendKeys} />
      )}
    </Stack>
  )
}

import { useCallback, useEffect, useRef, useState } from 'react'
import { ActionIcon, Badge, Button, Group, Paper, Stack, Text, Tooltip } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { HubConnectionBuilder, HubConnectionState, LogLevel } from '@microsoft/signalr'
import { TbSend, TbTrash } from 'react-icons/tb'
import {
  cancelQueuedMessage,
  getSessionQueue,
  sendQueuedMessageNow,
  type SessionQueueDto,
} from '../../api/sessions'
import { getApiErrorMessage } from '../../api/client'
import { SmartComposer } from './SmartComposer'
import { AbandonMessageDialog } from './AbandonMessageDialog'

const HUB_URL = '/hubs/antiphon'

interface SessionMessageQueueProps {
  sessionId: string
}

/**
 * Compose-and-queue panel for a live agent session. A message is either sent immediately ("Now")
 * or held until the agent finishes its current turn ("When idle"), at which point the server flushes
 * the oldest queued message. Pending messages are listed with per-item "send now" and remove actions.
 */
export function SessionMessageQueue({ sessionId }: SessionMessageQueueProps) {
  const [queue, setQueue] = useState<SessionQueueDto>({ sessionId, messages: [], working: false })
  const [busy, setBusy] = useState(false)
  const [abandonId, setAbandonId] = useState<string | null>(null)
  const queueRef = useRef(queue)
  queueRef.current = queue
  // A read can take over a second, and a push or another answer can arrive before it. Each state gets a number when it is
  // asked for or pushed. One that is older than the state on screen is dropped.
  const lastAsked = useRef(0)
  const shown = useRef(0)
  const show = useCallback((number: number, data: SessionQueueDto) => {
    if (number < shown.current) return
    shown.current = number
    setQueue(data)
  }, [])

  useEffect(() => {
    let disposed = false
    const groupName = `session-${sessionId}`
    const connection = new HubConnectionBuilder()
      .withUrl(HUB_URL)
      .withAutomaticReconnect([0, 2000, 5000, 10000])
      .configureLogging(LogLevel.Warning)
      .build()

    const onQueueChanged = (payload: SessionQueueDto) => {
      if (payload.sessionId !== sessionId || disposed) return
      show(++lastAsked.current, payload)
      // The server does not look at the terminal for a push. Only a read says why a message is parked now.
      if (payload.messages.some((m) => m.parked)) void load()
    }
    // The queue empties (and Working flips) on finish too — refetch to reflect it.
    const onFinished = (payload: { sessionId: string }) => {
      if (payload.sessionId === sessionId) void load()
    }
    connection.on('SessionQueueChanged', onQueueChanged)
    connection.on('SessionFinished', onFinished)
    connection.onreconnected(() => {
      void connection.invoke('JoinGroup', groupName).then(load)
    })

    const load = async () => {
      const number = ++lastAsked.current
      try {
        const data = await getSessionQueue(sessionId)
        if (!disposed) show(number, data)
      } catch {
        /* keep whatever streamed live */
      }
    }

    void (async () => {
      try {
        await connection.start()
        await connection.invoke('JoinGroup', groupName)
      } catch {
        /* still load over HTTP */
      }
      await load()
    })()

    return () => {
      disposed = true
      connection.off('SessionQueueChanged', onQueueChanged)
      connection.off('SessionFinished', onFinished)
      if (connection.state === HubConnectionState.Connected) {
        void connection.invoke('LeaveGroup', groupName).finally(() => void connection.stop())
      } else {
        void connection.stop()
      }
    }
  }, [sessionId, show])

  // A push holds the first page only, so one that came while a later page was read does not replace that page.
  const run = async (action: () => Promise<SessionQueueDto>, fallback: string, laterPage = false) => {
    setBusy(true)
    const number = ++lastAsked.current
    try {
      const data = await action()
      show(laterPage ? ++lastAsked.current : number, data)
    } catch (error) {
      notifications.show({ color: 'red', message: getApiErrorMessage(error, fallback) })
    } finally {
      setBusy(false)
    }
  }

  const { messages, working, modalBlocked, modalBlockedReason } = queue
  const statusBadge = messages.some((m) => m.deliveryUnconfirmed || m.status === 'Sent')
    ? { color: 'orange', label: 'Unconfirmed input — operator decision' }
    : modalBlocked
    ? { color: 'orange', label: modalBlockedReason || 'Remote Control menu blocks input' }
    : working
      ? { color: 'yellow', label: 'Working…' }
      : messages.length > 0
        ? { color: 'blue', label: 'Idle — flushing queue' }
        : { color: 'green', label: 'Idle / waiting' }

  return (
    <Stack gap="sm">
      <Group justify="space-between">
        <Badge color={statusBadge.color} variant="light">
          {statusBadge.label}
        </Badge>
        <Text size="xs" c="dimmed">
          {queue.truncated || (queue.since ?? 0) > 0
            ? `${messages.length} messages on this page`
            : `${messages.length} messages`}
        </Text>
      </Group>

      <SmartComposer sessionId={sessionId} variant="messages" />

      {(queue.truncated || (queue.since ?? 0) > 0) && (
        <Group gap="xs">
          <Text size="xs" c="dimmed">Showing one page of messages.</Text>
          {(queue.since ?? 0) > 0 && <Button size="compact-xs" variant="subtle" disabled={busy}
            onClick={() => void run(() => getSessionQueue(sessionId), 'Could not load the first messages')}>First messages</Button>}
          {queue.truncated && <Button size="compact-xs" variant="subtle" disabled={busy}
            onClick={() => void run(() => getSessionQueue(sessionId, queue.nextSince), 'Could not load the next messages', true)}>Next messages</Button>}
        </Group>
      )}

      {messages.length > 0 && (
        <Stack gap={6}>
          {messages.map((m, i) => (
            <Paper key={m.id} withBorder p="xs" radius="sm">
              <Group justify="space-between" wrap="nowrap" align="flex-start">
                <Group gap="xs" wrap="nowrap" align="flex-start" style={{ minWidth: 0 }}>
                  <Badge size="xs" variant="default" color="gray">
                    {i + 1}
                  </Badge>
                  <Stack gap={4} style={{ minWidth: 0 }}>
                    {(m.deliveryUnconfirmed || m.status === 'Sent') && (
                      <>
                        <Badge size="xs" color="orange">Sent, delivery unconfirmed</Badge>
                        <Text size="xs" c="dimmed">attempts {m.deliveryAttempts} · last attempt {m.lastDeliveryStartedAt ? new Date(m.lastDeliveryStartedAt).toLocaleString() : 'unknown'}</Text>
                      </>
                    )}
                    {/* CARD-0055 shipped parking with no way to see it: a parked message stays Pending
                        and sits here looking exactly like one that
                        is about to go out, while every automatic path has already excluded it. The
                        chip is the whole difference between "queued" and "nothing will ever type
                        this again — send it yourself or drop it". */}
                    {m.origin === 'Scheduled' && (
                      <Badge size="xs" variant="light" color="violet" data-testid="scheduled-badge">
                        {m.noteHeader || 'Scheduled'}
                      </Badge>
                    )}
                    {m.parked && (
                      <Tooltip
                        multiline
                        w={280}
                        // An older server sends no text. Then nobody here knows the reason or what works.
                        label={m.parkedText
                          || 'Nothing shows that the agent got it. It will not be sent again by itself. Look at the session first.'}
                      >
                        <Badge size="xs" variant="light" color="red">
                          Parked
                        </Badge>
                      </Tooltip>
                    )}
                    {m.modalBlocked && (
                      <>
                        <Badge size="xs" variant="light" color="orange">
                          Modal blocked
                        </Badge>
                        <Text size="xs" c="dimmed">
                          attempts {m.deliveryAttempts}
                        </Text>
                      </>
                    )}
                    <Text size="sm" style={{ whiteSpace: 'pre-wrap', wordBreak: 'break-word' }}>
                      {m.body}
                    </Text>
                  </Stack>
                </Group>
                <Group gap={4} wrap="nowrap">
                  {(m.deliveryUnconfirmed || m.status === 'Sent') ? (
                    <Button size="compact-xs" color="red" variant="subtle" onClick={() => setAbandonId(m.id)}>Abandon message</Button>
                  ) : <>
                  <Tooltip label="Send now">
                    <ActionIcon
                      aria-label="Send now"
                      variant="subtle"
                      color="blue"
                      disabled={busy}
                      onClick={() =>
                        void run(() => sendQueuedMessageNow(sessionId, m.id), 'Could not send the message')
                      }
                    >
                      <TbSend size={15} />
                    </ActionIcon>
                  </Tooltip>
                  <Tooltip label="Remove">
                    <ActionIcon
                      aria-label="Remove"
                      variant="subtle"
                      color="red"
                      disabled={busy}
                      onClick={() =>
                        void run(() => cancelQueuedMessage(sessionId, m.id), 'Could not remove the message')
                      }
                    >
                      <TbTrash size={15} />
                    </ActionIcon>
                  </Tooltip>
                  </>}
                </Group>
              </Group>
            </Paper>
          ))}
        </Stack>
      )}
      {abandonId && <AbandonMessageDialog sessionId={sessionId} messageId={abandonId} opened
        onClose={() => setAbandonId(null)} onDone={async () => {
          const number = ++lastAsked.current
          show(number, await getSessionQueue(sessionId))
        }} />}
    </Stack>
  )
}

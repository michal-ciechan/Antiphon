import { useEffect, type RefObject } from 'react'
import type { HubConnection } from '@microsoft/signalr'
import { focusManager, useQueryClient } from '@tanstack/react-query'
import { keepSixKeys } from '../api/keepSix'
import { reviewRunChangedKeys } from '../api/reviewEngine'
import { useConnectionStore } from '../stores/connectionStore'
import { refreshShared } from '../api/sharedRefresh'

/**
 * SignalR event → TanStack Query invalidation mapping.
 * Subscribes to SignalR events and invalidates the corresponding query keys
 * so that all features benefit from real-time updates automatically.
 */

interface EventPayload {
  workflowId?: string
  boardId?: string
  cardId?: string
  agentId?: string
  taskId?: string
  sessionId?: string
  [key: string]: unknown
}

type InvalidationMapping = {
  event: string
  // `as const` query keys (keepSixKeys.list) are readonly tuples. A mutable
  // unknown[][] rejects them (TS4104 / TS2322).
  getKeys: (payload: EventPayload) => ReadonlyArray<readonly unknown[]>
}

const INVALIDATION_MAP: InvalidationMapping[] = [
  {
    event: 'WorkflowStatusChanged',
    getKeys: (p) => [['workflows'], ...(p.workflowId ? [['workflow', p.workflowId]] : [])],
  },
  {
    event: 'StageCompleted',
    getKeys: (p) => [
      ...(p.workflowId
        ? [['workflow', p.workflowId, 'stages'], ['workflow', p.workflowId]]
        : []),
    ],
  },
  {
    event: 'GateReady',
    getKeys: (p) => [['workflows'], ...(p.workflowId ? [['workflow', p.workflowId]] : [])],
  },
  {
    event: 'GateActioned',
    getKeys: (p) => [['workflows'], ...(p.workflowId ? [['workflow', p.workflowId]] : [])],
  },
  {
    event: 'ArtifactUpdated',
    getKeys: (p) => [...(p.workflowId ? [['workflow', p.workflowId, 'artifacts']] : [])],
  },
  {
    event: 'CascadeTriggered',
    getKeys: (p) => [
      ...(p.workflowId
        ? [['workflow', p.workflowId, 'stages'], ['workflow', p.workflowId]]
        : []),
    ],
  },
  {
    event: 'BoardChanged',
    getKeys: (p) => [['boards'], ['card-file-status'], ['projects'], ...(p.boardId ? [['boards', p.boardId]] : []), ['homeTasks']],
  },
  {
    event: 'WorkflowReloaded',
    getKeys: (p) => [
      ...(p.boardId ? [['boards', p.boardId], ['boards', p.boardId, 'workflow']] : []),
    ],
  },
  {
    event: 'CardChanged',
    // The thread projection is card-scoped but keyed by whichever identifier form the caller
    // used, so the prefix is the only safe invalidation target.
    getKeys: (p) => [
      ['boards'],
      ...(p.boardId ? [['boards', p.boardId]] : []),
      ['card-file-status'],
      // The full card is keyed ['cards', 'detail', id] (boardKeys.card), which ['cards', id] does
      // not prefix-match; without it an open card keeps a stale concurrency token (CARD-1256).
      ...(p.cardId ? [['private-notes', p.cardId], ['cards', p.cardId], ['cards', 'detail', p.cardId]] : []),
      ['cards', 'list'],
      ['cards', 'thread'],
      // A card parked for (or moved out of) a human decision changes the same attention feed as
      // delegated-task events. This makes the decision chip and panel update on the next paint.
      ['attention'],
      ['homeTasks'],
      ['agentTasks', 'pipeline'],
      keepSixKeys.list,
    ],
  },
  {
    event: 'RunAttemptChanged',
    getKeys: (p) => [
      ['orchestrator', 'state'],
      ['boards'],
      ...(p.boardId ? [['boards', p.boardId]] : []),
      ['cards', 'list'],
      ['homeTasks'],
    ],
  },
  {
    event: 'AgentChanged',
    getKeys: (p) => [
      ['agents', 'list'],
      ...(p.agentId ? [['agents', 'detail', p.agentId]] : []),
      // An agent's incidents and its session's fate both feed the attention projection.
      ['attention'],
      ['homeTasks'],
    ],
  },
  {
    event: 'AgentQueueChanged',
    getKeys: (p) => [
      ['agents', 'list'],
      ...(p.agentId ? [['agents', 'detail', p.agentId], ['agents', 'queue', p.agentId]] : []),
      ['boards'],
      ...(p.boardId ? [['boards', p.boardId]] : []),
      ['homeTasks'],
      ['agentTasks', 'pipeline'],
    ],
  },
  {
    event: 'SessionStarted',
    getKeys: (p) => [['boards'], ...(p.boardId ? [['boards', p.boardId]] : [])],
  },
  {
    event: 'SessionExited',
    getKeys: (p) => [['boards'], ...(p.boardId ? [['boards', p.boardId]] : [])],
  },
  {
    event: 'SessionFinished',
    getKeys: (p) => [
      ['agents', 'list'],
      ...(p.agentId ? [['agents', 'detail', p.agentId]] : []),
      ['boards'],
      ...(p.boardId ? [['boards', p.boardId]] : []),
      ['homeTasks'],
      ['agentTasks', 'pipeline'],
    ],
  },
  {
    event: 'OrchestratorTick',
    getKeys: () => [['orchestrator', 'state'], keepSixKeys.list],
  },
  {
    // Delegated tasks change from three directions — the dispatcher, the delegate's turn-end, and
    // the board's own actions — so the board is only ever live if it listens.
    event: 'AgentTaskChanged',
    getKeys: (p) => [
      ['agentTasks', 'list'],
      // CARD-2940: the layout's task summary (counts by status) had no event at all, only its 15 s poll.
      ['agentTasks', 'summary'],
      ...(p.taskId ? [['agentTasks', 'detail', p.taskId]] : []),
      // CARD-0035 §D5 rules out a new SignalR event for the attention projection: every condition
      // it computes is derived from state that already broadcasts, so it rides these.
      ['attention'],
      // The thread's task rows are correlated by citation, not by key, so no payload field can
      // narrow this — any task change may belong to any open thread.
      ['cards', 'thread'],
      ['homeTasks'],
      ['agentTasks', 'pipeline'],
      keepSixKeys.list,
    ],
  },
  {
    event: 'ChannelChanged',
    getKeys: () => [['channels']],
  },
  {
    event: 'RunnerDefaultsChanged',
    getKeys: () => [['runnerDefaults'], ['runnerDefaultRevisions']],
  },
  {
    // CARD-0506 D-9: every concurrency query key shares the 'dispatchConcurrency' prefix, and the
    // pipeline projection carries the same effective limits, so one event refreshes both. The payload
    // names a revision only; the data comes from the scope GET (useSignalRInvalidation.test.ts V07).
    event: 'DispatchConcurrencyChanged',
    getKeys: () => [['dispatchConcurrency'], ['agentTasks', 'pipeline']],
  },
  {
    // Review engine (docs/features/012-review-engine/api.md, SignalR section): one event per run
    // change refreshes the runs list, the run and its findings, the queue and the KPIs.
    event: 'ReviewRunChanged',
    getKeys: (p) => reviewRunChangedKeys(typeof p.runId === 'string' ? p.runId : undefined),
  },
  {
    event: 'ScheduleChanged',
    getKeys: (p) => [
      ['schedules'],
      ...(p.agentId ? [['schedules', 'agent', p.agentId]] : []),
      ...(p.cardId ? [['schedules', 'card', p.cardId]] : []),
      ['attention'],
    ],
  },
]

/** CARD-2940: the polled lists that events refresh, read again on every return to connected. */
export const EVENTED_AFTER_RETURN: readonly (readonly unknown[])[] = [
  ['agents'],
  ['homeTasks'],
  ['agentTasks', 'list'],
  ['agentTasks', 'summary'],
  ['agentTasks', 'pipeline'],
  ['attention'],
]

export function useSignalRInvalidation(connectionRef: RefObject<HubConnection | null>) {
  const queryClient = useQueryClient()

  useEffect(() => {
    const connection = connectionRef.current
    if (!connection) return

    const handlers: Array<{ event: string; handler: (payload: EventPayload) => void }> = []

    // Let a poll or earlier refresh publish its result. Events during that read share one follow-up per cache entry (with the
    // pages' own actions: refreshShared), so a parked page never holds up the main list.
    // CARD-2940: a hidden tab reads nothing on an event (the agent list alone is ~200 kB a read on a live server). It marks
    // the lists old and reads each marked list once when the tab is visible again; TanStack's own focus refetch of the
    // same query shares that read (both use cancelRefetch: false). The list is kept here, not read from isInvalidated,
    // because a read already running when the event came clears that flag with data older than the event.
    const owed = new Map<string, { queryKey: readonly unknown[]; exact: boolean }>()
    const markOld = (queryKey: readonly unknown[], exact = false) => {
      owed.set(JSON.stringify([queryKey, exact]), { queryKey, exact })
      void queryClient.invalidateQueries({ queryKey, exact, refetchType: 'none' })
    }
    const hidden = () => !focusManager.isFocused()
    const unsubscribeFocus = focusManager.subscribe((focused) => {
      if (!focused || owed.size === 0) return
      const due = [...owed.values()]
      owed.clear()
      for (const filters of due) void queryClient.refetchQueries({ ...filters, type: 'active' }, { cancelRefetch: false })
    })

    const refreshOnce = (key: readonly unknown[]) => (hidden() ? markOld(key) : void refreshShared(queryClient, key))

    for (const mapping of INVALIDATION_MAP) {
      const handler = (payload: EventPayload) => {
        const keys = mapping.getKeys(payload)
        for (const key of keys) {
          // CARD-2933 review: the agent lists share the attention queue, so mixed events never cancel and restart a read.
          if (key[0] === 'attention' || (key[0] === 'agents' && key[1] === 'list')) refreshOnce(key)
          else if (hidden()) markOld(key)
          else queryClient.invalidateQueries({ queryKey: key })
        }
      }
      connection.on(mapping.event, handler)
      handlers.push({ event: mapping.event, handler })
    }

    // CARD-2933: a session started or stopped working. The agent lists no longer poll every five seconds; they refresh
    // here, one follow-up per burst. Every mounted list refreshes (a session a list does not show yet may be a new
    // agent's), and a cached agent detail refreshes when the session is its own.
    const working = (payload: EventPayload) => {
      refreshOnce(['agents', 'list'])
      const sessionId = payload.sessionId
      if (!sessionId) return
      for (const query of queryClient.getQueryCache().findAll({ queryKey: ['agents', 'detail'] })) {
        const agent = query.state.data as { liveSession?: { id?: string } | null; persistentSessionId?: string | null } | undefined
        if (agent?.liveSession?.id !== sessionId && agent?.persistentSessionId !== sessionId) continue
        if (hidden()) markOld(query.queryKey, true)
        else void queryClient.invalidateQueries({ queryKey: query.queryKey, exact: true })
      }
    }
    connection.on('SessionWorkingChanged', working)
    handlers.push({ event: 'SessionWorkingChanged', handler: working })

    // Hints sent while the connection was down are lost: every return to connected refreshes the lists once, whether it
    // came back through SignalR's reconnect ('reconnecting') or through a fresh start after the retries ran out.
    // CARD-2940: after a loss (not the first connect, which follows the page's own first reads) every evented list reads
    // again, since the events missed meanwhile are never sent again.
    let connectedBefore = useConnectionStore.getState().status === 'connected'
    const unsubscribe = useConnectionStore.subscribe((state, previous) => {
      if (state.status !== 'connected' || previous.status === 'connected') return
      if (!connectedBefore) {
        connectedBefore = true
        refreshOnce(['agents', 'list'])
        return
      }
      for (const key of EVENTED_AFTER_RETURN) refreshOnce(key)
    })

    return () => {
      unsubscribe()
      unsubscribeFocus()
      for (const { event, handler } of handlers) {
        connection.off(event, handler)
      }
    }
  }, [connectionRef, queryClient])
}

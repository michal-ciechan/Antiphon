import type { TaskArchiveDto, TaskRestoreResultDto, TaskRetentionOverviewDto } from '../../api/taskRetention'

/**
 * CARD-2896: made-up but believable numbers for the task retention suggestions. An instance that has run Delete for three months:
 * 90-day window, 30 days of grace, archives kept a year. The counts follow the example log lines in docs/task-retention.md.
 */
export const RETENTION_NOW = '2026-12-31T09:12:00Z'

const tree = (n: number) => `${n.toString(16).padStart(8, '0')}-4c1e-4a7b-9d2f-6b1a3e5c${(n * 7919).toString(16).padStart(4, '0').slice(-4)}`

export const RETENTION_OVERVIEW: TaskRetentionOverviewDto = {
  at: RETENTION_NOW,
  mode: 'Delete',
  days: 90,
  graceDays: 30,
  archiveDays: 365,
  nextSweepAt: '2026-12-31T12:00:00Z',
  pastWindow: { trees: 412, tasks: 3810 },
  free: { trees: 377, tasks: 3402, bytes: 52_428_800 },
  marked: 377,
  due: 0,
  kept: [
    { reason: 'SessionQueuedMessages', trees: 20, only: 12 },
    { reason: 'live_member', trees: 9, only: 9 },
    { reason: 'AgentTaskDecisionQuestions', trees: 7, only: 4 },
    { reason: 'Diagnoses', trees: 5, only: 3 },
    { reason: 'legacy_rule', trees: 3, only: 3 },
    { reason: 'restored', trees: 2, only: 2 },
  ],
  next: [
    { rootTaskId: tree(0x3f531f98), cardIdentifier: 'CARD-2614', title: 'Telegram outbound: retry with jitter after a 429', members: 7, newestAt: '2026-09-30T17:40:00Z', markedAt: '2026-12-01T12:00:00Z', dueAt: '2026-12-31T12:00:00Z', estimatedBytes: 182_400 },
    { rootTaskId: tree(0x0a2b44c1), cardIdentifier: 'CARD-2588', title: 'Board columns: work-in-progress limits per column', members: 12, newestAt: '2026-09-28T09:15:00Z', markedAt: '2026-12-01T18:00:00Z', dueAt: '2026-12-31T18:00:00Z', estimatedBytes: 411_900 },
    { rootTaskId: tree(0x7c19e003), cardIdentifier: 'CARD-2601', title: 'Runner heartbeat: alert when a runner goes quiet', members: 5, newestAt: '2026-09-29T21:02:00Z', markedAt: '2026-12-02T00:00:00Z', dueAt: '2027-01-01T00:00:00Z', estimatedBytes: 96_700 },
    { rootTaskId: tree(0x51d0aa7e), cardIdentifier: 'CARD-2593', title: 'Plan artifacts: link the plan from the card thread', members: 9, newestAt: '2026-10-01T08:30:00Z', markedAt: '2026-12-02T06:00:00Z', dueAt: '2027-01-01T06:00:00Z', estimatedBytes: 230_100 },
    { rootTaskId: tree(0x2e6f9b10), cardIdentifier: 'CARD-2620', title: 'Review findings: group by file in the run view', members: 14, newestAt: '2026-10-02T14:11:00Z', markedAt: '2026-12-03T12:00:00Z', dueAt: '2027-01-02T12:00:00Z', estimatedBytes: 604_300 },
    { rootTaskId: tree(0x9ab3c7d2), cardIdentifier: null, title: 'Nightly: warm the impact index before the gate', members: 3, newestAt: '2026-10-02T23:59:00Z', markedAt: '2026-12-04T00:00:00Z', dueAt: '2027-01-03T00:00:00Z', estimatedBytes: 41_200 },
    { rootTaskId: tree(0x64e8f1a5), cardIdentifier: 'CARD-2631', title: 'Schedules: show the next five runs', members: 6, newestAt: '2026-10-04T10:45:00Z', markedAt: '2026-12-05T06:00:00Z', dueAt: '2027-01-04T06:00:00Z', estimatedBytes: 128_800 },
    { rootTaskId: tree(0x1fc2d836), cardIdentifier: 'CARD-2640', title: 'Agents page: filter by runner', members: 8, newestAt: '2026-10-06T16:20:00Z', markedAt: '2026-12-07T12:00:00Z', dueAt: '2027-01-06T12:00:00Z', estimatedBytes: 199_500 },
  ],
  lastSweep: { at: '2026-12-31T06:00:00Z', deleted: 11, deletedTasks: 96, kept: 1, gaveWay: 0, timedOut: 0, refused: 0, archivedBytes: 812_345 },
  removedLast7Days: { trees: 96, tasks: 884 },
  archives: { count: 1284, bytes: 186_204_160, restored: 3, pastArchiveDays: 0 },
}

const archive = (n: number, archivedAt: string, members: number, rows: number, payloadBytes: number, restored?: [string, string]): TaskArchiveDto => ({
  id: tree(n + 0x100), rootTaskId: tree(n), archivedAt, migrationId: '20261228093011_AddReviewTier', productVersion: '2026.12.28+ac343f9b88',
  members, rows, payloadBytes, restoredAt: restored?.[0] ?? null, restoredBy: restored?.[1] ?? null,
})

export const RETENTION_ARCHIVES: TaskArchiveDto[] = [
  archive(0x4d2a9e17, '2026-12-31T06:00:00Z', 9, 241, 61_440),
  archive(0x8b10c3f4, '2026-12-31T06:00:00Z', 4, 88, 19_210),
  archive(0x2c7e5a90, '2026-12-31T06:00:00Z', 16, 512, 140_800),
  archive(0x6f3d1b28, '2026-12-30T18:00:00Z', 7, 175, 44_030),
  archive(0x0e94c7ab, '2026-12-30T12:00:00Z', 11, 302, 77_900),
  archive(0x5a61f0d3, '2026-12-29T06:00:00Z', 6, 133, 30_120, ['2026-12-29T15:41:00Z', 'operator']),
  archive(0x93b8e245, '2026-12-28T00:00:00Z', 22, 870, 231_700),
  archive(0x37c4a6f1, '2026-12-27T18:00:00Z', 3, 52, 11_480),
]

/** What a dry run of each archive answers: the newest has links to fix, the restored one is refused. */
export function restorePreview(body: unknown): TaskRestoreResultDto {
  const { rootTaskId, archiveId } = (body ?? {}) as { rootTaskId: string; archiveId: string }
  const archive = RETENTION_ARCHIVES.find((a) => a.id === archiveId)
  const base = { archiveId, rootTaskId, dryRun: true, droppedColumns: [], restoredAt: null }
  if (archive?.restoredAt)
    return { ...base, status: 'AlreadyRestored', detail: `archive ${archiveId} was restored ${archive.restoredAt} by ${archive.restoredBy}`, steps: [], addedColumns: [], adjustments: [] }
  const members = archive?.members ?? 9
  // The archive's rows: its tasks, 16 rows in the other tables, and events for the rest.
  const events = (archive?.rows ?? 241) - members - 16
  const steps = [
    { step: 'tasks', table: 'AgentTasks', kind: 'insert', archived: members, restored: members, kept: 0 },
    { step: 'events', table: 'AgentTaskEvents', kind: 'insert', archived: events, restored: events, kept: 0 },
    { step: 'notes', table: 'AgentTaskNotes', kind: 'insert', archived: 6, restored: 6, kept: 0 },
    { step: 'decision-questions', table: 'AgentTaskDecisionQuestions', kind: 'insert', archived: 4, restored: 2, kept: 0 },
    { step: 'diagnoses', table: 'Diagnoses', kind: 'insert', archived: 1, restored: 1, kept: 0 },
    { step: 'card-thread-links', table: 'CardThreadEntries', kind: 'set-back', archived: 5, restored: 4, kept: 1 },
  ]
  const fresh = archive === RETENTION_ARCHIVES[0]
  return {
    ...base,
    status: 'WouldRestore',
    detail: null,
    steps: fresh ? steps : steps.map((s) => ({ ...s, restored: s.archived, kept: 0 })),
    addedColumns: ['AgentTasks.ReviewTier'],
    adjustments: fresh
      ? [
          { table: 'AgentTaskDecisionQuestions', constraint: 'FK_AgentTaskDecisionQuestions_AgentSessions_AgentSessionId', columns: 'AgentSessionId', target: 'AgentSessions', action: 'left-out', rows: 2 },
          { table: 'Diagnoses', constraint: 'FK_Diagnoses_AgentTasks_AuthorTaskId', columns: 'AuthorTaskId', target: 'AgentTasks', action: 'cleared', rows: 1 },
        ]
      : [],
  }
}

export const RETENTION_ROUTES = {
  'GET /api/task-retention/overview': RETENTION_OVERVIEW,
  'GET /api/operator/task-retention/archives': RETENTION_ARCHIVES,
  'POST /api/operator/task-retention/restore': ({ body }: { body: unknown }) => restorePreview(body),
}

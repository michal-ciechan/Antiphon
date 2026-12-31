import { useMutation, useQuery } from '@tanstack/react-query'
import { apiGet, apiPost } from './client'

/**
 * CARD-2896: task retention in the app. Waiting for a decision (Storybook suggestions `task-retention-*`): nothing in the app calls
 * these until a version is chosen.
 *
 * `TaskArchiveDto` and `TaskRestoreResultDto` are the answers of the operator routes that exist (docs/task-retention.md).
 * `TaskRetentionOverviewDto` is a proposal: no route sends it yet. It holds what the sweep's log lines say today.
 */

export type TaskRetentionMode = 'Off' | 'DryRun' | 'Mark' | 'Delete'

export interface TaskRetentionKeptDto {
  /** The table that still points at the trees, or `live_member`, `legacy_rule`, `restored`. */
  reason: string
  trees: number
  /** Trees kept for this reason alone. */
  only: number
}

export interface TaskRetentionTreeDto {
  rootTaskId: string
  cardIdentifier: string | null
  title: string
  members: number
  newestAt: string
  markedAt: string | null
  dueAt: string | null
  estimatedBytes: number
}

export interface TaskRetentionSweepDto {
  at: string
  deleted: number
  deletedTasks: number
  kept: number
  gaveWay: number
  timedOut: number
  refused: number
  archivedBytes: number
}

export interface TaskRetentionOverviewDto {
  /** Server time the numbers were read at; everything relative is counted from it. */
  at: string
  mode: TaskRetentionMode
  days: number
  graceDays: number
  archiveDays: number
  nextSweepAt: string | null
  pastWindow: { trees: number; tasks: number }
  free: { trees: number; tasks: number; bytes: number }
  marked: number
  due: number
  kept: TaskRetentionKeptDto[]
  /** Marked trees, soonest due first. */
  next: TaskRetentionTreeDto[]
  lastSweep: TaskRetentionSweepDto | null
  removedLast7Days: { trees: number; tasks: number }
  archives: { count: number; bytes: number; restored: number; pastArchiveDays: number }
}

export interface TaskArchiveDto {
  id: string
  rootTaskId: string
  archivedAt: string
  migrationId: string
  productVersion: string
  members: number
  rows: number
  payloadBytes: number
  restoredAt: string | null
  restoredBy: string | null
}

export type TaskRestoreStatus =
  | 'Restored' | 'WouldRestore' | 'NotFound' | 'AlreadyRestored' | 'IdsExist' | 'NewerMigration' | 'UnknownStep'
  | 'MissingReference' | 'Mismatch' | 'IncompatibleColumn'

export interface TaskRestoreStepDto {
  step: string
  table: string
  kind: string
  archived: number
  restored: number
  kept: number
}

export interface TaskRestoreAdjustmentDto {
  table: string
  constraint: string
  columns: string
  target: string
  action: 'cleared' | 'left-out'
  rows: number
}

export interface TaskRestoreResultDto {
  status: TaskRestoreStatus
  detail: string | null
  archiveId: string | null
  rootTaskId: string
  dryRun: boolean
  steps: TaskRestoreStepDto[]
  droppedColumns: string[]
  addedColumns: string[]
  adjustments: TaskRestoreAdjustmentDto[]
  restoredAt: string | null
}

export const taskRetentionKeys = {
  overview: ['task-retention', 'overview'] as const,
  archives: ['task-retention', 'archives'] as const,
}

export function useTaskRetentionOverview() {
  return useQuery({
    queryKey: taskRetentionKeys.overview,
    queryFn: () => apiGet<TaskRetentionOverviewDto>('/task-retention/overview'),
  })
}

export function useTaskArchives() {
  return useQuery({
    queryKey: taskRetentionKeys.archives,
    queryFn: () => apiGet<TaskArchiveDto[]>('/operator/task-retention/archives?limit=100'),
  })
}

/** A dry run: the server does the whole restore and rolls it back, so the answer is what would happen. */
export function useRestorePreview() {
  return useMutation({
    mutationFn: (archive: TaskArchiveDto) =>
      apiPost<TaskRestoreResultDto>('/operator/task-retention/restore', {
        rootTaskId: archive.rootTaskId, archiveId: archive.id, dryRun: true, again: false,
      }),
  })
}

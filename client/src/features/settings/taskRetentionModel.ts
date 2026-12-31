import { useSuggestion } from '../../shared/suggestions'

// CARD-2896: the task retention tab's versions, and the formatting its three suggested versions share.

export const TASK_RETENTION_VERSIONS = ['task-retention-numbers', 'task-retention-path', 'task-retention-find'] as const
export type TaskRetentionVersion = (typeof TASK_RETENTION_VERSIONS)[number]

/** The version switched on, or null: then Settings has no task retention tab. */
export function useTaskRetentionVersion(): TaskRetentionVersion | null {
  const numbers = useSuggestion('task-retention-numbers')
  const path = useSuggestion('task-retention-path')
  const find = useSuggestion('task-retention-find')
  return numbers ? 'task-retention-numbers' : path ? 'task-retention-path' : find ? 'task-retention-find' : null
}

export const count = (n: number) => n.toLocaleString('en-GB')

export function bytes(n: number): string {
  if (n >= 1024 ** 3) return `${(n / 1024 ** 3).toFixed(1)} GB`
  if (n >= 1024 ** 2) return `${(n / 1024 ** 2).toFixed(0)} MB`
  if (n >= 1024) return `${(n / 1024).toFixed(0)} KB`
  return `${n} bytes`
}

export const day = (iso: string) =>
  new Date(iso).toLocaleString('en-GB', { day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit', timeZone: 'UTC' })

/** `iso` relative to the server's `at`, so the page says the same thing whatever the browser's clock. */
export function fromNow(iso: string, at: string): string {
  const minutes = Math.round((new Date(iso).getTime() - new Date(at).getTime()) / 60_000)
  const size = Math.abs(minutes)
  const text = size < 60 ? `${size} min` : size < 48 * 60 ? `${Math.round(size / 60)} h` : `${Math.round(size / 1440)} days`
  return minutes >= 0 ? `in ${text}` : `${text} ago`
}

export const shortId = (id: string) => id.slice(0, 8)

const TABLES: Record<string, string> = {
  SessionQueuedMessages: 'A queued session message still names it',
  AgentTaskDecisionQuestions: 'An open decision question belongs to it',
  Diagnoses: 'A diagnosis points at one of its tasks',
  CardThreadEntries: 'The card thread links to one of its tasks',
}

/** The sweep's reason names in words. A table nobody described yet is shown by its name. */
export function reasonText(reason: string): string {
  if (reason === 'live_member') return 'A task in it is still running'
  if (reason === 'legacy_rule') return 'A rule from the old cleanup keeps it'
  if (reason === 'restored') return 'It was put back recently'
  return TABLES[reason] ?? `${reason} still points at it`
}

export const settingsLink = 'Change the mode and the days under Configuration (Retention:TaskRetention…).'

export function restoreCommand(rootTaskId: string) {
  return `scripts\\antiphon.cmd task-retention restore --root ${rootTaskId} --execute`
}

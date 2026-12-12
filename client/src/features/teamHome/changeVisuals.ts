import type { ChangeBuiltByDto, ChangeFixDto, ChangeWaitingOn } from '../../api/changes'

/** GitHub #236: how each "waiting on" reads and its colour. */
export const WAITING_ON_META: Record<ChangeWaitingOn, { label: string; color: string }> = {
  me: { label: 'Waiting on me', color: 'orange' },
  reviewer: { label: 'Waiting on a reviewer', color: 'grape' },
  review: { label: 'Antiphon reviewing', color: 'blue' },
  agent: { label: 'Agent fixing', color: 'cyan' },
  ci: { label: 'Waiting on CI', color: 'yellow' },
  merge: { label: 'Ready to merge', color: 'teal' },
  nobody: { label: 'Idle', color: 'gray' },
}

export function waitingOnMeta(waitingOn: string) {
  return WAITING_ON_META[waitingOn as ChangeWaitingOn] ?? { label: waitingOn, color: 'gray' }
}

/** A review stage as words: "AwaitingFixes" reads "Awaiting fixes". */
export function stageLabel(stage: string): string {
  const words = stage.replace(/([a-z])([A-Z])/g, '$1 $2').toLowerCase()
  return words.charAt(0).toUpperCase() + words.slice(1)
}

export const RUNNING_TASK_STATES = new Set(['Queued', 'Dispatched', 'Working', 'Blocked'])

/** The link for an agent task: its card thread when it has one, else the orchestrator. */
export function taskLink(taskId: string, cardId?: string | null): string {
  return cardId ? `/thread/${cardId}` : `/orchestrator?task=${taskId}`
}

/** "task: title (Working) · card ABC-12 · @owner", as plain parts. */
export function builtByParts(builtBy: ChangeBuiltByDto): string[] {
  const parts: string[] = []
  if (builtBy.taskTitle) parts.push(`${builtBy.taskTitle}${builtBy.taskStatus ? ` (${builtBy.taskStatus})` : ''}`)
  if (builtBy.cardIdentifier) parts.push(builtBy.cardIdentifier)
  if (builtBy.ownerLogin) parts.push(`@${builtBy.ownerLogin}`)
  return parts
}

/** One line for a fix: who started it (or the rule), what it got, and the agent's state. */
export function fixSummary(fix: ChangeFixDto): string {
  const who = fix.automatic ? 'Auto-fix' : `@${fix.startedBy}`
  const what = [
    fix.findingIds.length > 0 ? `${fix.findingIds.length} finding${fix.findingIds.length === 1 ? '' : 's'}` : null,
    fix.failedChecks.length > 0 ? `checks ${fix.failedChecks.join(', ')}` : null,
  ]
    .filter(Boolean)
    .join(' + ')
  const how = fix.mode === 'resumed' ? 'resumed the building agent' : 'started a new agent'
  return `${who} ${how} on round ${fix.round}${what ? ` for ${what}` : ''}${fix.agentTaskStatus ? ` · ${fix.agentTaskStatus}` : ''}`
}

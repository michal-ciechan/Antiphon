import type { AgentModelLevel } from '../../api/agents'
import type { AgentTaskStatus, AgentTaskSummaryDto, BlockedContextDto, WorkspaceMode } from '../../api/agentTasks'
import type { AgentKind } from '../../api/boards'

/**
 * Tier gets its OWN visual axis. It is a ladder, not a health signal, so it must never reuse
 * green/orange/red — a violet at four intensities (solid → tinted → outline → grey) reads as rank
 * and cannot be mistaken for "this task is fine / in trouble".
 */
export const TIER_VISUALS: Record<
  AgentModelLevel,
  { alias: string; variant: 'filled' | 'light' | 'outline'; color: string; rank: number }
> = {
  Frontier: { alias: 'fable', variant: 'filled', color: 'violet', rank: 0 },
  High: { alias: 'opus', variant: 'light', color: 'violet', rank: 1 },
  Medium: { alias: 'sonnet', variant: 'outline', color: 'violet', rank: 2 },
  Low: { alias: 'haiku', variant: 'outline', color: 'gray', rank: 3 },
}

/**
 * Grok's ladder is collapsed onto one id (CARD-0169; 2026-09-21 pin is grok-4.7). The rungs still
 * differ (a Medium task is cheaper and gets a fresh context plus a shallower reasoning effort),
 * which is why only the NAME collapses here and the violet intensity in TIER_VISUALS is left alone.
 */
const GROK_ALIASES: Record<AgentModelLevel, string> = {
  Frontier: 'grok-4.7',
  High: 'grok-4.7',
  Medium: 'grok-4.7',
  Low: 'grok-4.7',
}

/**
 * Codex's ladder — byte for byte `CodexModelLadder.ModelFor` (CARD-0099 S3 / CARD-0301 /
 * CARD-0396 / CARD-0611 / CARD-0903 / CARD-2437). Frontier is `gpt-6.3-astra`; High and Medium are
 * `gpt-6.2-sol` (codex-cli 0.169.1+), distinguished by reasoning effort; Low is
 * `gpt-5.6-luna`. There is no unversioned Codex launch alias (bare `astra` 400s).
 */
const CODEX_ALIASES: Record<AgentModelLevel, string> = {
  Frontier: 'gpt-6.3-astra',
  High: 'gpt-6.2-sol',
  Medium: 'gpt-6.2-sol',
  Low: 'gpt-5.6-luna',
}

/**
 * Label for a tier. The current alias mirrors `ModelLevelAliases.For(kind, level)`
 * (CARD-0084 S4): Grok reads `GROK_ALIASES`, Codex reads `CODEX_ALIASES` (CARD-0301), and a
 * kind other than those two — the default is ClaudeCode — reads the ladder word in
 * `TIER_VISUALS`. A Grok chip that showed `fable` was naming a model nobody was paying for.
 *
 * CARD-1009. When `effectiveModelId` trims to a non-blank value that differs from that
 * current alias, this returns the recorded value. Otherwise it returns the current alias
 * (omitted, null, blank after trim, or equal to the alias). That recorded check does not
 * branch on kind. Vitest pins the split for Codex. The Claude cases pass no recorded id
 * and expect the ladder word (`fable`, `opus`, `sonnet`, `haiku`, and `fable` when kind
 * is omitted). A Claude call whose recorded id trims to something other than that word
 * returns the recorded id; the Vitest file has no such call.
 */
export function tierAlias(
  level: AgentModelLevel,
  kind: AgentKind = 'ClaudeCode',
  effectiveModelId?: string | null,
): string {
  const current = kind === 'Grok'
    ? GROK_ALIASES[level]
    : kind === 'Codex'
      ? CODEX_ALIASES[level]
      : TIER_VISUALS[level].alias
  // CARD-1009. Prefer a trimmed recorded id when it differs from the current alias.
  // Otherwise show the alias. Claude takes this same branch.
  const recorded = effectiveModelId?.trim()
  if (recorded && recorded !== current) return recorded
  return current
}

/**
 * Tooltip for the tier badge. It uses the string `tierAlias` returned, so a recorded id
 * the helper preferred is what this text names. Claude, and a kind other than Grok or
 * Codex, is written `{level} tier — Claude {alias}` because those ladder words are bare
 * family names (`High tier — Claude opus` is the Vitest case with no recorded id). A
 * recorded Claude id that differs is prefixed the same way. Grok drops the extra vendor
 * word (`High tier — grok-4.7`; `Grok grok-4.7` would stutter). Codex keeps it
 * (`Frontier tier — Codex gpt-6.3-astra`) because the slug does not name the program.
 */
export function tierTooltip(
  level: AgentModelLevel,
  kind: AgentKind = 'ClaudeCode',
  effectiveModelId?: string | null,
): string {
  const alias = tierAlias(level, kind, effectiveModelId)
  if (kind === 'Grok') return `${level} tier — ${alias}`
  if (kind === 'Codex') return `${level} tier — Codex ${alias}`
  return `${level} tier — Claude ${alias}`
}

/** Health, on the app's semantic palette — deliberately disjoint from the tier axis above. */
export const STATUS_COLOR: Record<AgentTaskStatus, string> = {
  Queued: 'gray',
  Dispatched: 'active',
  Working: 'active',
  Blocked: 'warning',
  Succeeded: 'success',
  Failed: 'danger',
  Canceled: 'gray',
}

export type LaneKey = 'queued' | 'working' | 'blocked' | 'done'

/** Terminal statuses — the server's `since` clause, Home's `IsOpenBound`, and this board all agree. */
export const SETTLED_STATUSES: AgentTaskStatus[] = ['Succeeded', 'Failed', 'Canceled']

export function isReportBlock(blocked?: BlockedContextDto | null): boolean {
  return blocked?.kind === 'RunnerSync' || blocked?.kind === 'ReportCompleted'
}

export function isSettled(status: AgentTaskStatus): boolean {
  return SETTLED_STATUSES.includes(status)
}

export const LANES: Array<{ key: LaneKey; label: string; statuses: AgentTaskStatus[]; hint: string }> = [
  { key: 'queued', label: 'Queued', statuses: ['Queued'], hint: 'waiting for a dispatch slot' },
  { key: 'working', label: 'Working', statuses: ['Dispatched', 'Working'], hint: 'a delegate is on it' },
  { key: 'blocked', label: 'Blocked', statuses: ['Blocked'], hint: 'asked a question — answer it' },
  {
    key: 'done',
    label: 'Just settled',
    statuses: SETTLED_STATUSES,
    hint: 'settled in the last hour · older in History →',
  },
]

export function laneOf(status: AgentTaskStatus): LaneKey {
  return LANES.find((lane) => lane.statuses.includes(status))?.key ?? 'done'
}

export const WORKSPACE_LABEL: Record<WorkspaceMode, string> = {
  Shared: 'shared',
  Worktree: 'worktree',
  ReadOnly: 'read-only',
}

/**
 * How long the task has been the thing it currently is: running tasks count up from dispatch,
 * settled ones show what they took, and a queued task shows how long it has been waiting — which
 * is the number that tells you the concurrency cap is the bottleneck.
 */
export function elapsedSeconds(task: AgentTaskSummaryDto, now: number = Date.now()): number {
  const start = task.dispatchedAt ?? task.createdAt
  const end = task.completedAt ? Date.parse(task.completedAt) : now
  return Math.max(0, (end - Date.parse(start)) / 1000)
}

/** A recovery settlement has a timestamp, but it did not observe the delegate finish its work. */
export function completionObserved(task: AgentTaskSummaryDto): boolean {
  return task.recoveredAt == null
}

export function formatDuration(totalSeconds: number): string {
  const seconds = Math.max(0, Math.floor(totalSeconds))
  const minutes = Math.floor(seconds / 60)
  const hours = Math.floor(minutes / 60)
  const days = Math.floor(hours / 24)
  // A task that has been "working" for weeks is a stuck task, and "4450h49m" hides that behind
  // arithmetic nobody does in their head.
  if (days > 0) return `${days}d${hours % 24}h`
  if (hours > 0) return `${hours}h${String(minutes % 60).padStart(2, '0')}m`
  if (minutes > 0) return `${minutes}m${String(seconds % 60).padStart(2, '0')}`
  return `${seconds}s`
}

/** Sub-cent spend is normal for a haiku task; two decimals would render every one of them as $0.00. */
export function formatCost(costUsd: number): string {
  if (costUsd === 0) return '$0'
  return costUsd < 0.01 ? `$${costUsd.toFixed(4)}` : `$${costUsd.toFixed(2)}`
}

/**
 * Everything the model read this session. The three input counters are stored apart because they
 * are PRICED apart (CARD-0023) — but a human reading the board means their sum by "tokens in".
 */
export function totalTokens(task: AgentTaskSummaryDto): number {
  return task.tokensIn + task.cacheReadTokens + task.cacheCreationTokens + task.tokensOut
}

/**
 * A cost figure written by the pre-CARD-0023 model: cache reads billed as fresh input against a
 * stale rate table, so roughly an order of magnitude high. Those rows are labelled rather than
 * silently trusted — the per-root ceiling still sums them.
 */
export function isLegacyCostEstimate(task: AgentTaskSummaryDto): boolean {
  return task.costPricingVersion === 0 && task.costUsd > 0
}

export function shortId(id: string): string {
  return id.replace(/-/g, '').slice(0, 8)
}

export interface TaskNode {
  task: AgentTaskSummaryDto
  children: TaskNode[]
}

/**
 * The fan-out, as a tree. Rows arrive flat (one query for the whole run), and a task whose parent
 * is missing from the set is treated as a root so a filtered view can never silently drop work.
 */
export function buildTaskForest(tasks: AgentTaskSummaryDto[]): TaskNode[] {
  const nodes = new Map<string, TaskNode>()
  for (const task of tasks) nodes.set(task.id, { task, children: [] })

  const roots: TaskNode[] = []
  for (const node of nodes.values()) {
    const parent = node.task.parentTaskId ? nodes.get(node.task.parentTaskId) : undefined
    if (parent) parent.children.push(node)
    else roots.push(node)
  }

  const byCreated = (a: TaskNode, b: TaskNode) => Date.parse(a.task.createdAt) - Date.parse(b.task.createdAt)
  const sortDeep = (list: TaskNode[]) => {
    list.sort(byCreated)
    for (const node of list) sortDeep(node.children)
  }
  sortDeep(roots)
  // Newest run first: a board is read from the top, and the run you started last is the live one.
  roots.reverse()
  return roots
}

/** Every task id under a node, including its own — what "only this run" filters against. */
export function subtreeIds(node: TaskNode): Set<string> {
  const ids = new Set<string>()
  const walk = (current: TaskNode) => {
    ids.add(current.task.id)
    for (const child of current.children) walk(child)
  }
  walk(node)
  return ids
}

export function countSubtree(node: TaskNode): number {
  return subtreeIds(node).size
}

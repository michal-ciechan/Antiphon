import type { AgentSummaryDto, AgentModelLevel } from '../../../api/agents'
import type { AgentTaskDetailDto, AgentTaskPipelineDto, AgentTaskRole, AgentTaskSummaryDto } from '../../../api/agentTasks'
import type { AttentionItemDto } from '../../../api/attention'
import type { AgentKind } from '../../../api/boards'
import type { HomeTaskItemDto } from '../../../api/homeTasks'
import { elapsedSeconds, formatDuration, tierAlias } from '../../delegations/taskVisuals'
import { displayRunner } from '../../delegations/placementModel'
import { compactQueueReason } from '../../orchestrator/pipelineStageModel'
import { isUnreadDeliverable } from '../taskReview'
import { livenessFor, pipelineRowFor, questionFor, queueReasonFor, readinessFor, readyLine } from '../tasks/homeTasksModel'

/** One piece of work with everything the cockpit knows about it, joined from the lists the page already loads. */
export interface Job {
  key: string
  item: HomeTaskItemDto
  /** The task doing the work: the job itself, or the card's newest worker. */
  taskId: string | null
  task: AgentTaskSummaryDto | null
  agent: AgentSummaryDto | null
  /** Also set when the list of agents does not hold it. */
  agentId: string | null
  kind: AgentKind | null
  level: AgentModelLevel | null
  model: string | null
  role: AgentTaskRole | null
  host: string | null
  /** The platform the work asks for and the one it was seen on. */
  platform: string | null
  cost: number | null
  time: JobTime | null
  question: string | null
  liveness: AttentionItemDto | null
  /** Why a queued job waits, or what it is ready for: a few words and the whole line. */
  waits: { short: string; line: string } | null
  unread: boolean
  lastActivityAt: string | null
}

export interface JobTime {
  short: string
  line: string
  /** Share of the expected time used, when the job runs. */
  used: number | null
}

const ACTIVE: ReadonlySet<string> = new Set(['Dispatched', 'Working', 'Blocked'])

/** Whole minutes only: seconds are noise in a list. */
export function shortDuration(seconds: number): string {
  if (seconds < 60) return '<1m'
  const minutes = Math.floor(seconds / 60)
  return minutes < 60 ? `${minutes}m` : formatDuration(seconds)
}

export const ago = (iso: string, now: number) => shortDuration(Math.max(0, (now - Date.parse(iso)) / 1000))
const clock = (iso: string) => new Date(iso).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })

export function timeOf(item: HomeTaskItemDto, task: AgentTaskSummaryDto | null, now: number): JobTime | null {
  if (task && ACTIVE.has(task.status)) {
    const seconds = elapsedSeconds(task, now)
    const used = task.expectedDurationMinutes > 0 ? seconds / 60 / task.expectedDurationMinutes : null
    const expected = task.expectedDurationMinutes > 0 ? ` of about ${shortDuration(task.expectedDurationMinutes * 60)}` : ''
    const check = task.nextCheckAt ? `, next check ${clock(task.nextCheckAt)}` : ''
    return { short: shortDuration(seconds), line: `Running ${shortDuration(seconds)}${expected}${check}`, used }
  }
  if (item.group === 'Next') return { short: ago(item.createdAt, now), line: `Waiting for ${ago(item.createdAt, now)}`, used: null }
  const end = task?.completedAt ?? item.completedAt ?? item.worker?.completedAt
  if (!end) return null
  const took = task ? `, took ${shortDuration(elapsedSeconds(task, now))}` : ''
  return { short: `${ago(end, now)} ago`, line: `Finished ${ago(end, now)} ago${took}`, used: null }
}

export interface JobContext {
  tasks: Map<string, AgentTaskSummaryDto>
  agents: AgentSummaryDto[]
  attention: AttentionItemDto[]
  pipeline: AgentTaskPipelineDto | null
  now: number
}

function waitsOf(item: HomeTaskItemDto, pipeline: AgentTaskPipelineDto | null, now: number): Job['waits'] {
  if (item.group !== 'Next' || !pipeline) return null
  const queued = queueReasonFor(item, pipeline)
  if (queued) {
    const stage = pipeline.stages.find((s) => s.queued.some((row) => row.taskId === (item.worker?.taskId ?? item.id)))
    const row = stage?.queued.find((q) => q.taskId === (item.worker?.taskId ?? item.id))
    return { short: stage && row ? compactQueueReason(row, stage, pipeline) : 'queued', line: queued.line }
  }
  const ready = readinessFor(item, pipeline)
  return ready ? { short: 'ready', line: readyLine(ready, now) } : null
}

export function toJob(item: HomeTaskItemDto, { tasks, agents, attention, pipeline, now }: JobContext): Job {
  const worker = item.worker
  const taskId = item.source === 'Delegation' ? item.id : (worker?.taskId ?? null)
  const task = taskId ? (tasks.get(taskId) ?? null) : null
  const agentId = task?.agentId ?? worker?.agentId ?? item.agentId ?? item.ownerAgentId
  const kind = task?.agentKind ?? worker?.agentKind ?? item.agentKind
  const level = task?.modelLevel ?? worker?.modelLevel ?? item.modelLevel
  const runnerId = task?.runnerId ?? worker?.runnerId ?? item.runnerId
  const wants = task?.requiredPlatform ?? worker?.requiredPlatform ?? item.requiredPlatform
  const seen = task?.observedPlatform ?? worker?.observedPlatform ?? item.observedPlatform
  const row = pipelineRowFor(item, pipeline)
  return {
    key: item.key, item, taskId, task, agentId, kind, level,
    agent: agents.find((a) => a.id === agentId) ?? null,
    model: level ? tierAlias(level, kind ?? 'ClaudeCode', task?.effectiveModelId) : null,
    role: task?.role ?? worker?.role ?? item.role,
    host: taskId ? displayRunner(runnerId) : null,
    platform: wants ? `needs ${wants === 'Any' ? 'any platform' : wants}${seen ? `, runs on ${seen}` : ''}` : null,
    cost: task?.costUsd ?? worker?.costUsd ?? item.costUsd,
    time: timeOf(item, task, now),
    question: questionFor(item, attention),
    liveness: item.group === 'Running' ? livenessFor(item, attention) : null,
    waits: waitsOf(item, pipeline, now),
    unread: item.source === 'Delegation' && isUnreadDeliverable({
      status: item.state as AgentTaskSummaryDto['status'], role: item.role ?? 'Custom', readAt: item.readAt, completedAt: item.completedAt,
    }, now),
    lastActivityAt: row && 'lastActivityAt' in row ? row.lastActivityAt : null,
  }
}

export type AgentPlace = 'busy' | 'trouble' | 'idle'

/** Where an agent with no job of its own in the list belongs. */
export function placeOf(agent: AgentSummaryDto): AgentPlace {
  if (agent.status === 'Failed' || agent.status === 'Disconnected') return 'trouble'
  if (agent.working || agent.status === 'WaitingForHumanReview') return 'busy'
  return 'idle'
}

/** What an agent is for, in one line: the first sentence of its standing job, or its name. */
export function purposeOf(agent: AgentSummaryDto): string {
  const first = agent.details.trim().split('\n')[0].split(/(?<=[.!?])\s/)[0].replace(/\.$/, '')
  return first || agent.name
}

/** What the last check-in on a running task said, and when. */
export function lastCheck(detail: AgentTaskDetailDto | undefined): { text: string; at: string } | null {
  const checks = (detail?.events ?? []).filter((event) => event.type === 'Check')
  if (checks.length === 0) return null
  const last = checks.reduce((a, b) => (Date.parse(b.at) >= Date.parse(a.at) ? b : a))
  return { text: last.detail, at: last.at }
}

/** The page to read a finished job's document on. */
export function readTarget(item: HomeTaskItemDto): string | null {
  if (!item.deliverablePath) return null
  const params = new URLSearchParams({ file: item.deliverablePath, task: item.id })
  if (item.deliverableRef) params.set('ref', item.deliverableRef)
  return `/plans?${params.toString()}`
}

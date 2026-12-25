import type { AgentModelLevel } from '../../api/agents'
import type {
  AgentTaskPipelineDto,
  AgentTaskPipelineInFlightDto,
  AgentTaskPipelineQueuedDto,
  AgentTaskPipelineQueueReason,
  AgentTaskPipelineStageDto,
  AgentTaskRole,
} from '../../api/agentTasks'
import type { AgentKind } from '../../api/boards'
import type { DoneCards } from './pipelineStageModel'

/**
 * Story data for CARD-2733: a busy night, 25 tasks over six stages, long titles, one blocked. The
 * done numbers are made up; no route sends them yet.
 */
export const BUSY_NIGHT_NOW = Date.parse('2026-12-24T23:40:00Z')
export const BUSY_NIGHT_DONE: DoneCards = { last24h: 9, last7d: 47 }

let seq = 0
const id = () => `b0000000-0000-0000-0000-${String(++seq).padStart(12, '0')}`
const card = (n: number, title: string) => ({ id: `c0000000-0000-0000-0000-${String(n).padStart(12, '0')}`, identifier: `CARD-${n}`, title })
const ago = (minutes: number) => new Date(BUSY_NIGHT_NOW - minutes * 60_000).toISOString()

function running(n: number, title: string, minutes: number, agentKind: AgentKind = 'ClaudeCode', modelLevel: AgentModelLevel = 'High'): AgentTaskPipelineInFlightDto {
  const taskId = id()
  return {
    taskId, shortId: taskId.slice(-8), title, status: 'Working', card: card(n, title), agentName: null,
    dispatchedAt: ago(minutes), lastActivityAt: ago(1), agentKind, modelLevel, workspace: 'Worktree',
  }
}

function waiting(n: number, title: string, queueReason: AgentTaskPipelineQueueReason, minutes = 12): AgentTaskPipelineQueuedDto {
  const taskId = id()
  return {
    taskId, shortId: taskId.slice(-8), title, card: card(n, title), createdAt: ago(minutes), queueReason, heldBy: [],
    agentKind: 'ClaudeCode', modelLevel: 'High', workspace: 'Worktree',
  }
}

function stage(role: AgentTaskRole, recommended: number, parts: Partial<AgentTaskPipelineStageDto>): AgentTaskPipelineStageDto {
  const inFlight = parts.inFlight ?? []
  return {
    role, recommendedInFlight: recommended, inFlightCount: inFlight.length, atOrAboveRecommendation: inFlight.length >= recommended,
    inFlight, queued: [], blocked: [], ready: [], routingPin: null, ...parts,
  }
}

const idle = (role: AgentTaskRole) => stage(role, 1, {})

export const BUSY_NIGHT: AgentTaskPipelineDto = {
  asOf: ago(0),
  recommendationsAreAdvisory: true,
  maxConcurrentTasks: 14,
  inFlightAgainstCap: 14,
  investigateBacklog: {
    total: 34,
    items: [
      ['Telegram replies lose their thread when the gateway restarts during a long answer', 3],
      ['Runner seats stay occupied after a pty host exits without a final status line', 4],
      ['Plan reader shows the old file after a branch is pushed again', 6],
      ['Review findings list jumps to the top when a new judge reply arrives', 7],
      ['Nightly watchdog misses a chunk that never writes its first line', 9],
    ].map(([title, rank], i) => ({
      cardId: card(2740 + i, '').id, boardId: 'b1000000-0000-0000-0000-000000000001', identifier: `CARD-${2740 + i}`,
      title: title as string, rank: rank as number, position: i + 1,
    })),
  },
  stages: [
    idle('Custom'),
    stage('Plan', 2, {
      inFlight: [
        running(2711, 'Hosts page: show build-slot waiters next to the runner they are waiting for', 34, 'ClaudeCode', 'Frontier'),
        running(2716, 'Move the land queue to the repository lease so two batches never race', 12, 'Codex', 'Frontier'),
      ],
      queued: [waiting(2719, 'Session runner restarts keep warm pooled delegates instead of killing them', 'concurrencyCap')],
    }),
    stage('Code', 4, {
      inFlight: [
        running(2701, 'Card drawer: keep the reply box open while the transcript reloads on a phone', 58),
        running(2704, 'Checkpoint runner: write the receipt before cleanup so a stop keeps green rows', 41, 'Codex', 'High'),
        running(2706, 'Attention feed: one row per stalled delivery instead of one per retry attempt', 27, 'Grok', 'Frontier'),
        running(2709, 'Storybook: phone frames for the whole orchestrator page and its drawers', 9),
      ],
      blocked: [{
        taskId: id(), shortId: 'blk2702', title: 'Decide whether a canceled card keeps its open land request',
        card: card(2702, 'Decide whether a canceled card keeps its open land request'), createdAt: ago(95), agentKind: 'ClaudeCode', modelLevel: 'High',
      }],
      queued: [
        waiting(2712, 'Remote runner drain: show which seats still hold unpublished work', 'concurrencyCap'),
        waiting(2714, 'Board search: match card numbers typed without the leading zeros', 'hostBudget'),
        waiting(2717, 'Pipeline list: short busy stages and one line of totals at the top', 'concurrencyCap', 3),
      ],
    }),
    stage('Review', 3, {
      inFlight: [
        running(2690, 'Keep-six reminder names the stage that is short instead of the total', 22),
        running(2693, 'Transcript viewer: copy a whole tool result without its line numbers', 16, 'Codex', 'High'),
        running(2695, 'Release gates: refuse an rc cut while a migration is only on master', 6),
      ],
      queued: [
        waiting(2697, 'Grok pool sign-in check before a task is queued, not after it starts', 'concurrencyCap'),
        waiting(2698, 'Settlement note quotes the first line of the report, not the verdict token', 'awaitingDispatch', 2),
      ],
      ready: [{
        card: card(2688, 'Desktop maintenance marker survives a reboot of the host'), sourcePlanTaskId: id(), sourcePlanShortId: 'rdy2688',
        readySince: ago(48), deliverablePath: '', deliverableRef: null, sourceRole: 'Review', handoff: null, rank: 5,
      }],
    }),
    // The server's stage order; idle stages fold into one "idle stages" line.
    ...(['Debug', 'Coverage', 'Docs', 'Commit', 'Test', 'Deploy', 'Merge'] as AgentTaskRole[]).map(idle),
    stage('Investigate', 2, {
      inFlight: [
        running(2721, 'Why server2 builds slow down after the third concurrent Antiphon.Tests build', 19, 'ClaudeCode', 'Medium'),
        running(2723, 'Where the extra second goes when a session reconnects after a runner restart', 7, 'Grok', 'High'),
      ],
    }),
    stage('TestDesign', 1, {
      inFlight: [running(2700, 'Test design for the reply durability route across a server restart', 25)],
      ready: [{
        card: card(2696, 'Hangfire retention: keep failed jobs for a week, succeeded ones for a day'), sourcePlanTaskId: id(),
        sourcePlanShortId: 'rdy2696', readySince: ago(31), deliverablePath: 'docs/superpowers/plans/2026-12-24-card-2696-hangfire-retention-plan.md',
        deliverableRef: null, sourceRole: 'Plan', handoff: null, rank: 6,
      }],
    }),
    stage('Mutation', 2, {
      inFlight: [
        running(2680, 'Mutation: land refusal stays open when the receipt arrives twice', 44, 'Codex', 'Medium'),
        running(2684, 'Mutation: worktree residue scan never deletes a path it did not list', 13, 'ClaudeCode', 'Medium'),
      ],
      queued: [
        waiting(2686, 'Mutation: delivery verdict needs a transcript UserPrompt, not a screen redraw', 'concurrencyCap'),
        waiting(2687, 'Mutation: build slot lease is released when the wrapped command is killed', 'concurrencyCap'),
      ],
    }),
  ],
}

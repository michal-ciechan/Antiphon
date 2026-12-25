import type { NodeExecutionDto, ReviewGateDto, ReviewRunDetailDto, ReviewStage, ReviewViewerDto } from '../../../api/reviewEngine'
import { fmtDuration, personLabel, sameTeam } from '../reviewFormat'
import { BOT_ROUND_LIMIT, displayedRunStatus } from '../reviewMeta'
import { openGate } from './gateRules'
import { failedExecution, groupByItem } from './workflow/overlay'

/** Whose move it is on a review, in one sentence. A review can wait for a person while Antiphon still works, so there can be two. */
export type MoveBy = 'you' | 'team' | 'person' | 'author' | 'antiphon' | 'checks' | 'stopped' | 'done'

export interface Move {
  by: MoveBy
  /** The short label: "Your move", "Your team", "Hugo Martin". */
  who: string
  text: string
  since: string | null
  /** The open decision this is about, so its reasons can be shown. */
  gate?: ReviewGateDto
}

const plural = (n: number, one: string, many = `${one}s`) => `${n} ${n === 1 ? one : many}`

type Viewer = Pick<ReviewViewerDto, 'login' | 'teams'> | null | undefined

const isMe = (viewer: Viewer, login: string | null) => !!viewer && !!login && viewer.login.toLowerCase() === login.toLowerCase()

/** Decisions named before the review is ready for them do not wait for anyone yet. */
export function decisionIsDue(run: ReviewRunDetailDto, gate: ReviewGateDto): boolean {
  return gate.kind === 'DisputedFindings' || run.status === 'AtGate' || run.waitingOn === 'Humans' ||
    (gate.kind === 'MergeGate' && run.status !== 'Running')
}

function whyDecide(run: ReviewRunDetailDto, gate: ReviewGateDto): string {
  const open = run.openFindings > 0 ? `${plural(run.openFindings, 'finding')} still open` : 'no findings open'
  if (gate.kind === 'DisputedFindings') {
    const keys = [...new Set((gate.reasonDetails ?? []).filter((r) => !r.settled).map((r) => r.findingKey).filter(Boolean))]
    return `The author and the review disagree${keys.length ? ` on ${keys.join(', ')}` : ' on a finding'}.`
  }
  if (gate.kind === 'MergeGate') return 'It is approved. Someone has to confirm the merge.'
  if (gate.kind === 'ReviewGate' &&
    run.botOnlyRounds >= BOT_ROUND_LIMIT) return `The bots used all ${BOT_ROUND_LIMIT} of their rounds, with ${open}.`
  if (gate.kind === 'ApprovalGate' && run.openFindings === 0) return 'The review is clean, but this change needs a person to approve it.'
  return `${gate.reasons[0] ?? 'A person has to decide'}, with ${open}.`
}

function decisionMove(run: ReviewRunDetailDto, gate: ReviewGateDto, viewer: Viewer): Move {
  const why = whyDecide(run, gate)
  const base = { since: gate.openedAt, gate }
  if (isMe(viewer, gate.assigneeLogin)) return { by: 'you', who: 'Your move', text: `Needs your decision. ${why}`, ...base }
  if (gate.assigneeLogin) {
    return { by: 'person', who: personLabel(gate.assigneeLogin, gate.assigneeDisplayName), text: `Waiting for their decision. ${why}`,
      ...base }
  }
  const mine = !!gate.teamKey && !!viewer?.teams.some((t) => sameTeam(t, gate.teamKey!))
  return {
    by: 'team',
    who: mine ? 'Your team' : (gate.teamKey ?? 'No team'),
    text: `Nobody has taken this decision yet. ${why}`,
    ...base,
  }
}

/** What Antiphon is doing in the current round. */
function workingText(run: ReviewRunDetailDto, now: number, brief: boolean): string {
  const round = `round ${run.round}`
  const live = currentReviewers(run)
  const busy = live.filter((r) => r.status === 'Running')
  if (busy.length > 0) {
    const names = busy.map((r) => `${r.name} (${fmtDuration(r.startedAt, null, now)})`).join(', ')
    const done = `Reviewing ${round}: ${live.length - busy.length} of ${live.length} reviewers done`
    return brief ? `${done}.` : `${done}, still running ${names}.`
  }
  const step = ROUND_STEPS[roundStepOf(run.stage)]
  return `Working on ${round}: ${step.doing}.`
}

/** `brief` leaves out what the live panel already shows. */
export function movesOf(run: ReviewRunDetailDto, viewer: Viewer, now: number, brief = false): Move[] {
  const status = displayedRunStatus(run)
  const gate = openGate(run)
  const s = run.subject
  const author = personLabel(s.authorLogin, s.authorDisplayName)
  const authorMove = (text: string, since: string | null): Move =>
    isMe(viewer, s.authorLogin) ? { by: 'you', who: 'Your move', text, since } : { by: 'author', who: author, text, since }
  const moves: Move[] = []
  const due = !!gate && decisionIsDue(run, gate)
  if (gate && due) moves.push(decisionMove(run, gate, viewer))
  const waited = run.nodes.findLast((n) => n.status === 'Waiting')?.startedAt ?? run.updatedAt

  switch (status) {
    case 'Queued':
      moves.push({
        by: 'antiphon', who: 'In line',
        text: run.queue ? `Number ${run.queue.position} in line, ${run.queue.waiting}.` : 'Waiting for a free place to start.',
        since: run.startedAt,
      })
      break
    case 'Running':
      moves.push({ by: 'antiphon', who: 'Antiphon', text: workingText(run, now, brief),
        since: run.iterations.at(-1)?.startedAt ?? run.startedAt })
      break
    case 'AwaitingFixes':
      if (run.stoppedRound) {
        const { round, by, at, reason } = run.stoppedRound
        moves.push({ by: 'stopped', who: 'Stopped', since: at,
          text: `${by} stopped round ${round}${reason ? `: “${reason}”` : ''}. Its changes are reviewed with the next push, or when somebody asks for another round.` })
      } else if (!due) moves.push(authorMove(`Fix or answer ${plural(run.openFindings, 'finding')}${blockersText(run)}.`, waited))
      break
    case 'AwaitingChecks':
      moves.push({ by: 'checks', who: 'CI', text: `The review is clean. ${checksText(run)}`, since: waited })
      break
    case 'Approved':
    case 'AwaitingMerge':
      if (!due) moves.push(authorMove('Approved and ready to merge.', waited))
      break
    case 'Failed': {
      const failed = failedExecution(run)
      const reason = failed ? failureText(failed) : (run.failureReason ?? 'No step gave a reason').replace(/[.\s]+$/, '')
      moves.push({ by: 'stopped', who: 'Stopped', text: `${reason}. Trying again reviews the same commit.`,
        since: failed?.completedAt ?? run.updatedAt })
      break
    }
    case 'SkippedBudget':
      moves.push({ by: 'done', who: 'Skipped', text: 'The spending limit was reached before this one started.', since: run.updatedAt })
      break
    case 'Merged':
      moves.push({ by: 'done', who: 'Merged', text: 'Nothing left to do.', since: run.updatedAt })
      break
    case 'Closed':
      moves.push({ by: 'done', who: 'Closed',
        text: run.dryRun ? 'A dry run: nothing was sent to the code host.' : 'Closed without a merge.', since: run.updatedAt })
      break
    default:
      if (moves.length === 0) moves.push({ by: 'person', who: 'Waiting', text: 'Waiting for a person.', since: waited })
  }
  if (gate && !due) {
    const who = isMe(viewer, gate.assigneeLogin) ? 'You'
      : gate.assigneeLogin ? personLabel(gate.assigneeLogin, gate.assigneeDisplayName) : (gate.teamKey ?? 'A person')
    moves[moves.length - 1] = { ...moves[moves.length - 1],
      text: `${moves[moves.length - 1].text} After that, ${who === 'You' ? 'you decide' : `${who} decides`}.` }
  }
  return moves
}

/** "The runner reviewer: seat lost after 2 repair attempts", without a full stop. */
export function failureText(failed: Pick<NodeExecutionDto, 'nodeId' | 'itemKey' | 'summary'>): string {
  const said = (failed.summary ?? 'it gave no reason').replace(/[.\s]+$/, '')
  if (!failed.itemKey) return `Step ${failed.nodeId}: ${said}`
  return `The ${failed.itemKey} reviewer: ${said.startsWith(`${failed.itemKey}: `) ? said.slice(failed.itemKey.length + 2) : said}`
}

const blockersText = (run: ReviewRunDetailDto) => (run.openBlockers > 0 ? `, ${run.openBlockers} blocking` : '')

export function checksText(run: ReviewRunDetailDto): string {
  const c = run.checks
  if (!c) return 'Waiting for the required checks.'
  const failed = c.checks.filter((x) => x.state === 'failed').map((x) => x.name)
  // GitHub #337: a check that waits for approvals says how many are missing, so nobody has to open the code host to find out.
  const pending = c.checks.filter((x) => x.state === 'pending')
    .map((x) => (x.waitsForApprovals && x.description ? `${x.name} (${x.description})` : x.name))
  if (failed.length) return `${failed.join(', ')} failed${pending.length ? `, ${pending.join(', ')} still running` : ''}.`
  return pending.length ? `Waiting for ${pending.join(', ')}.` : `All ${c.total} required checks passed.`
}

export type StepState = 'done' | 'now' | 'later' | 'skip' | 'bad'
export interface Step {
  name: string
  state: StepState
  note: string
}

/** Where the pull request stands, from its first review to its merge. Reviews go round, so the round is said on the first step. */
export function journeyOf(run: ReviewRunDetailDto): Step[] {
  const status = displayedRunStatus(run)
  const gate = openGate(run)
  const reviewing = status === 'Queued' || status === 'Running'
  const approved = status === 'Approved' || status === 'AwaitingMerge' || status === 'Merged'
  const deciding = !!gate && decisionIsDue(run, gate)
  const decided = run.gates.some((g) => g.status === 'Done' && g.decision === 'Approve' && !g.undoneAt)
  const checks = run.checks
  const over = status === 'Merged' || status === 'Closed' || status === 'SkippedBudget'
  const rounds = plural(run.round, 'round')
  return [
    {
      name: 'Review',
      state: status === 'Failed' ? 'bad' : reviewing ? 'now' : 'done',
      note: status === 'Failed' ? `stopped in round ${run.round}` : reviewing ? `round ${run.round}` : rounds,
    },
    {
      name: 'Fixes',
      state: status === 'AwaitingFixes' ? 'now' : run.openFindings > 0 ? 'bad' : reviewing || status === 'Failed' ? 'later' : 'done',
      note: run.openFindings > 0 ? `${run.openFindings} open` : 'none open',
    },
    {
      name: 'Decision',
      state: deciding ? 'now' : approved ? (decided ? 'done' : 'skip') : 'later',
      note: deciding ? 'needed' : decided && approved
        ? 'approved' : run.needsHumanApproval === false || approved ? 'not needed' : run.needsHumanApproval ? 'will be needed' : 'maybe',
    },
    {
      name: 'CI checks',
      state: status === 'AwaitingChecks' ? (checks?.state === 'failed' ? 'bad' : 'now')
        : checks?.state === 'passed' || status === 'Merged' ? 'done' : checks?.state === 'failed' ? 'bad' : 'later',
      note: checks ? `${checks.passed}/${checks.total} passed` : 'not read yet',
    },
    {
      name: 'Merge',
      state: status === 'Merged' ? 'done' : approved ? 'now' : over ? 'skip' : 'later',
      note: status === 'Merged' ? 'merged' : approved ? 'ready' : over ? 'closed' : '',
    },
  ]
}

/** The five plain steps of one round, over the engine's own steps. */
export const ROUND_STEPS: { name: string; doing: string; nodes: string[]; stages: ReviewStage[] }[] = [
  { name: 'Read the change', doing: 'reading the change', nodes: ['intake', 'delta'], stages: ['Intake'] },
  { name: 'Pick what to check', doing: 'picking what to check', nodes: ['categorise', 'select', 'group', 'packs'],
    stages: ['Categorise', 'Select'] },
  { name: 'Review', doing: 'reviewing', nodes: ['review', 'reviewer'], stages: ['Review'] },
  { name: 'Double-check', doing: 'double-checking what was found', nodes: ['collate', 'verify'], stages: ['Collate', 'Verify'] },
  { name: 'Post and decide', doing: 'posting the result', nodes: ['publish', 'route', 'needs-human-approval', 'bot-approve'],
    stages: ['Publish'] },
]

/** The step a stage belongs to; a stage after the round counts as the last one. */
export function roundStepOf(stage: ReviewStage): number {
  const i = ROUND_STEPS.findIndex((s) => s.stages.includes(stage))
  return i < 0 ? ROUND_STEPS.length - 1 : i
}

const latestIteration = (run: ReviewRunDetailDto) =>
  Math.max(0, ...run.iterations.map((i) => i.iteration), ...run.nodes.map((n) => n.iteration))

/** Seconds from first start to last finish of the matching finished executions of one iteration. */
function spanSeconds(run: ReviewRunDetailDto, iteration: number, nodes: readonly string[]): number | null {
  const mine = run.nodes.filter((n) => n.iteration === iteration && nodes.includes(n.nodeId) && n.startedAt)
  if (mine.length === 0 || mine.some((n) => !n.completedAt)) return null
  return (Math.max(...mine.map((n) => Date.parse(n.completedAt!))) - Math.min(...mine.map((n) => Date.parse(n.startedAt!)))) / 1000
}

const median = (xs: number[]): number | null => {
  if (xs.length === 0) return null
  const s = [...xs].sort((a, b) => a - b)
  const mid = Math.floor(s.length / 2)
  return s.length % 2 ? s[mid] : (s[mid - 1] + s[mid]) / 2
}

export function roundStepsOf(run: ReviewRunDetailDto, now: number): Step[] {
  const iteration = latestIteration(run)
  const current = roundStepOf(run.stage)
  const reviewers = currentReviewers(run)
  return ROUND_STEPS.map((step, i) => {
    const seconds = spanSeconds(run, iteration, step.nodes)
    const running = run.nodes.filter((n) => n.iteration === iteration && step.nodes.includes(n.nodeId) && n.status === 'Running')
    const state: StepState = i < current ? 'done' : i === current ? 'now' : 'later'
    const note =
      state === 'done' ? secondsText(seconds)
        : state === 'later' ? ''
          : step.name === 'Review' && reviewers.length ? `${reviewers.filter((r) => r.completedAt).length} of ${reviewers.length} done`
            : running[0]?.startedAt ? fmtDuration(running[0].startedAt, null, now) : 'starting'
    return { name: step.name, state, note }
  })
}

export function secondsText(seconds: number | null): string {
  if (seconds === null) return ''
  if (seconds < 60) return `${Math.max(1, Math.round(seconds))}s`
  return `${Math.round(seconds / 60)}m`
}

export interface LiveReviewer {
  id: string
  name: string
  status: string
  model: string | null
  startedAt: string | null
  completedAt: string | null
  tokens: number
  costUsd: number
  /** What it last said about itself, without its own name in front. */
  says: string
  /** How long this reviewer took in earlier rounds of this review, else the other reviewers' usual time; null when nothing is known. */
  usualSeconds: number | null
}

export function currentReviewers(run: ReviewRunDetailDto): LiveReviewer[] {
  const iteration = latestIteration(run)
  const all = run.nodes.filter((n) => n.nodeId === 'reviewer' && n.itemKey)
  const seconds = (n: (typeof all)[number]) => (Date.parse(n.completedAt!) - Date.parse(n.startedAt!)) / 1000
  const earlier = all.filter((n) => n.iteration < iteration && n.status === 'Succeeded' && n.startedAt && n.completedAt)
  return groupByItem(all.filter((n) => n.iteration === iteration)).map(({ itemKey, execs }) => {
    const e = execs.at(-1)!
    const own = earlier.filter((n) => n.itemKey === itemKey).map(seconds)
    const prefix = `${itemKey}: `
    return {
      id: e.id,
      name: itemKey!,
      status: e.status,
      model: e.model,
      startedAt: e.startedAt,
      completedAt: e.completedAt,
      tokens: execs.reduce((sum, x) => sum + x.inputTokens + x.outputTokens, 0),
      costUsd: execs.reduce((sum, x) => sum + x.costUsd, 0),
      says: e.summary?.startsWith(prefix) ? e.summary.slice(prefix.length) : (e.summary ?? ''),
      usualSeconds: median(own.length ? own : earlier.map(seconds)),
    }
  })
}

export type TimeLeft = { kind: 'left'; seconds: number } | { kind: 'late'; usualSeconds: number } | { kind: 'unknown' }

/**
 * A guess from past rounds: how long the unfinished parts of this round usually take, less the time already spent. `usualRoundSeconds` is
 * the
 * repository's usual round, for a first round with nothing of its own to compare with.
 */
export function timeLeft(run: ReviewRunDetailDto, now: number, usualRoundSeconds?: number | null): TimeLeft {
  const iteration = latestIteration(run)
  const info = run.iterations.find((i) => i.iteration === iteration)
  const spent = info ? (now - Date.parse(info.startedAt)) / 1000 : 0
  const past = run.iterations.filter((i) => i.iteration < iteration)
    .map((i) => spanSeconds(run, i.iteration, ROUND_STEPS.flatMap((s) => s.nodes))).filter((x): x is number => x !== null)
  const usual = median(past) ?? usualRoundSeconds ?? null
  if (usual === null) return { kind: 'unknown' }
  return spent < usual ? { kind: 'left', seconds: usual - spent } : { kind: 'late', usualSeconds: usual }
}

export interface ModelCost {
  model: string
  calls: number
  tokens: number
  costUsd: number
}

/** What each model cost over the whole review, dearest first. */
export function costByModel(run: ReviewRunDetailDto): ModelCost[] {
  const by = new Map<string, ModelCost>()
  for (const n of run.nodes) {
    if (!n.model) continue
    const row = by.get(n.model) ?? { model: n.model, calls: 0, tokens: 0, costUsd: 0 }
    row.calls++
    row.tokens += n.inputTokens + n.outputTokens
    row.costUsd += n.costUsd
    by.set(n.model, row)
  }
  return [...by.values()].sort((a, b) => b.costUsd - a.costUsd)
}

export function costByRound(run: ReviewRunDetailDto): { round: number; costUsd: number }[] {
  const roundOf = new Map(run.iterations.map((i) => [i.iteration, i.round]))
  const by = new Map<number, number>()
  for (const n of run.nodes) by.set(roundOf.get(n.iteration) ?? n.iteration,
    (by.get(roundOf.get(n.iteration) ?? n.iteration) ?? 0) + n.costUsd)
  return [...by].map(([round, costUsd]) => ({ round, costUsd })).sort((a, b) => a.round - b.round)
}

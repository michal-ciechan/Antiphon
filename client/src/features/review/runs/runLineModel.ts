import { createContext, useContext } from 'react'
import type { QueueItemDto, ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { fmtWorkingShort } from '../reviewFormat'
import { claimedBy, currentChecks, unownedReason } from './runSectionModel'

/** What the viewer's part in a run is, where the section says so. */
export type RunPart = 'decide' | 'fix' | 'unowned' | null

/**
 * Suggestion `runs-rows`: two lines per review inside the section cards. Provided, the cards show them; absent, they show today's one line.
 * `items` holds the working-time ages by gate id: they are on the queue's items, not on the runs.
 */
export const RunLinesContext = createContext<{ items: ReadonlyMap<string, QueueItemDto>; now: number } | null>(null)
export const useRunLines = () => useContext(RunLinesContext)

/** In "waiting for me": a decision that names the viewer, or their own pull request to fix. */
export function partInMine(run: ReviewRunSummaryDto, login: string): RunPart {
  const me = login.toLowerCase()
  return claimedBy(run)?.toLowerCase() === me || (run.openGate?.addressedPersonally ?? []).some((l) => l.toLowerCase() === me) ? 'decide' : 'fix'
}

/** A review waits too long after this much working time (the owner's answer: 4 working hours). */
export const LATE_MINUTES = 240
const WARN_MINUTES = LATE_MINUTES * 0.75

/** When the present wait began: the open decision's time, else the last change. */
export const waitingSince = (run: ReviewRunSummaryDto) => run.openGate?.openedAt ?? run.updatedAt

/** The viewer's own work: decisions before fixes, and in each the longest wait first. */
export const byMine = (runs: ReviewRunSummaryDto[], login: string) => [...runs].sort((a, b) =>
  Number(partInMine(a, login) === 'fix') - Number(partInMine(b, login) === 'fix') || waitingSince(a).localeCompare(waitingSince(b)))

/** Not taken before taken, and in each the longest wait first. */
export const byNeed = (runs: ReviewRunSummaryDto[]) => [...runs].sort((a, b) =>
  Number(!!claimedBy(a)) - Number(!!claimedBy(b)) || waitingSince(a).localeCompare(waitingSince(b)))

export type WaitTone = 'late' | 'soon' | 'ok' | 'none'

export interface Wait {
  text: string
  tone: WaitTone
  /** 0 to 1 of the time allowed, when it counts against one. */
  ratio: number | null
  /** Working minutes, when the server said. */
  minutes: number | null
}

function shortAge(ms: number): string {
  const minutes = Math.max(0, Math.round(ms / 60_000))
  return minutes >= 48 * 60 ? `${Math.round(minutes / 1440)}d` : fmtWorkingShort(minutes)
}

/** How long the run has waited: working time against 4 hours where a person must act, else plain time since the last change. */
export function waitOf(run: ReviewRunSummaryDto, item: QueueItemDto | undefined, now: number): Wait {
  if (!item) return { text: shortAge(now - Date.parse(waitingSince(run))), tone: 'none', ratio: null, minutes: null }
  const minutes = item.ageWorkingMinutes
  const tone = minutes >= LATE_MINUTES ? 'late' : minutes >= WARN_MINUTES ? 'soon' : 'ok'
  return { text: fmtWorkingShort(minutes), tone, ratio: Math.min(1, minutes / LATE_MINUTES), minutes }
}

/** One line on why the run is where it is; null when the chips already say it. */
export function whyText(run: ReviewRunSummaryDto, item: QueueItemDto | undefined, part: RunPart): string | null {
  if (part === 'unowned') return unownedReason(run)
  if (run.eval) return `${run.eval.case}${run.eval.repeat > 1 ? `, repeat ${run.eval.repeat}` : ''}`
  if (run.status === 'Failed') return run.failureReason ?? 'no reason recorded'
  if (run.status === 'Running') {
    const steps = (run.activeExecutions ?? []).map((e) => (e.itemKey ? `${e.nodeId} (${e.itemKey})` : e.nodeId))
    return steps.length > 0 ? `now: ${steps.join(', ')}` : `now: ${run.stage.toLowerCase()}`
  }
  if (run.status === 'Queued') return run.queue ? `number ${run.queue.position} in the queue, waiting for ${run.queue.waiting}`
    : 'in the queue'
  const parts: string[] = []
  if (run.behindHeadSha)
    parts.push(run.behindCommits ? `${run.behindCommits} new ${run.behindCommits === 1 ? 'commit' : 'commits'} since this review`
      : 'new commits since this review')
  if (run.paused) parts.push('automatic rounds are paused')
  parts.push(...(item?.gate.reasons ?? (run.openGate?.reasonDetails ?? []).map((r) => r.text)))
  return parts.length > 0 ? parts.join(' · ') : null
}

/** What the viewer does about their own pull request, and the tab it is on. */
export function fixAction(run: ReviewRunSummaryDto): { label: string; tab: string } {
  if (currentChecks(run)?.state?.toLowerCase() === 'failed' && run.openFindings === 0) return { label: 'See checks', tab: '' }
  if (run.behindHeadSha && run.openFindings === 0) return { label: 'Open', tab: '' }
  return { label: 'See findings', tab: '?tab=findings' }
}

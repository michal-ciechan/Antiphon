import type { QueueItemDto, ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { fmtWorkingShort } from '../reviewFormat'
import { claimedBy, currentChecks, sectionRuns, unownedReason, type RunSectionsViewer } from './runSectionModel'

/** Suggestion `runs-groups`: the runs list grouped by whose move it is, and by whether somebody has taken it. */
export type RunGroupKey =
  | 'decide' | 'fix' | 'mine-open' | 'mine-taken' | 'team-open' | 'team-taken' | 'unowned' | 'fixes' | 'antiphon' | 'ready' | 'failed'
  | 'other-teams' | 'evals' | 'finished'

export interface RunGroupMeta {
  key: RunGroupKey
  title: string
  hint: string
  color: string
  /** Starts folded. */
  closed?: boolean
}

export const RUN_GROUPS: RunGroupMeta[] = [
  { key: 'decide', title: 'Yours: needs your decision', hint: 'you took it, or it names you', color: 'pink' },
  { key: 'fix', title: 'Yours: needs a fix', hint: 'your pull requests, back with you', color: 'orange' },
  { key: 'mine-open', title: 'Your pull requests: nobody has taken them', hint: 'waiting for a reviewer', color: 'yellow' },
  { key: 'mine-taken', title: 'Your pull requests: with a reviewer', hint: 'somebody has it', color: 'grape' },
  { key: 'team-open', title: 'Your team: nobody has taken these', hint: 'anyone in the team can', color: 'yellow' },
  { key: 'team-taken', title: 'Your team: taken', hint: 'a teammate has it', color: 'indigo' },
  { key: 'unowned', title: 'Nobody to ask', hint: 'no owner team, or the author is unknown', color: 'yellow' },
  { key: 'failed', title: 'Failed', hint: 'the review stopped', color: 'red' },
  { key: 'fixes', title: 'With the author', hint: 'fixes to push', color: 'violet', closed: true },
  { key: 'antiphon', title: 'Antiphon is working', hint: 'running, queued or waiting for checks', color: 'blue', closed: true },
  { key: 'ready', title: 'Approved', hint: 'waiting for a merge', color: 'green', closed: true },
  { key: 'other-teams', title: 'Other teams', hint: 'waiting for a team you are not in', color: 'gray', closed: true },
  { key: 'evals', title: 'Evals and dry runs', hint: 'nothing is posted', color: 'cyan', closed: true },
  { key: 'finished', title: 'Finished', hint: 'merged, closed or skipped', color: 'gray', closed: true },
]

/** A review waits too long after this much working time (the owner's answer: 4 working hours). */
export const LATE_MINUTES = 240
const WARN_MINUTES = LATE_MINUTES * 0.75

/** When the present wait began: the open decision's time, else the last change. */
export const waitingSince = (run: ReviewRunSummaryDto) => run.openGate?.openedAt ?? run.updatedAt

const longestFirst = (a: ReviewRunSummaryDto, b: ReviewRunSummaryDto) => waitingSince(a).localeCompare(waitingSince(b))
const workOrder = (run: ReviewRunSummaryDto) => (run.status === 'Running' ? 0 : run.status === 'Queued' ? 2 + (run.queue?.position ?? 0)
  : 1)

export function groupRuns(runs: ReviewRunSummaryDto[], viewer: RunSectionsViewer): Record<RunGroupKey, ReviewRunSummaryDto[]> {
  const s = sectionRuns(runs, viewer)
  const me = viewer.login.toLowerCase()
  const asksMe = (run: ReviewRunSummaryDto) =>
    claimedBy(run)?.toLowerCase() === me || (run.openGate?.addressedPersonally ?? []).some((login) => login.toLowerCase() === me)
  // A run owned by two teams is in both sections; here it is one row that names both.
  const once = (teams: { runs: ReviewRunSummaryDto[] }[]) => [...new Map(teams.flatMap((t) => t.runs).map((run) => [run.id, run])).values()]
  const team = once(s.teams)
  const antiphonHasIt = (run: ReviewRunSummaryDto) => run.waitingOn === 'Bot' || run.status === 'AwaitingChecks'
  const groups: Record<RunGroupKey, ReviewRunSummaryDto[]> = {
    decide: s.me.filter(asksMe),
    fix: s.me.filter((run) => !asksMe(run)),
    'mine-open': s.myPrs.filter((run) => !claimedBy(run)),
    'mine-taken': s.myPrs.filter((run) => claimedBy(run)),
    'team-open': team.filter((run) => !claimedBy(run)),
    'team-taken': team.filter((run) => claimedBy(run)),
    unowned: s.anyone,
    fixes: s.fixes,
    antiphon: [...s.running, ...s.queued, ...s.rest.filter(antiphonHasIt)],
    ready: s.rest.filter((run) => !antiphonHasIt(run)),
    failed: s.failed,
    'other-teams': once(s.otherTeams),
    evals: s.evals,
    finished: s.finished,
  }
  for (const [key, list] of Object.entries(groups)) if (key !== 'evals') list.sort(longestFirst)
  groups.antiphon.sort((a, b) => workOrder(a) - workOrder(b))
  groups.finished.reverse()
  return groups
}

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
export function whyText(run: ReviewRunSummaryDto, item: QueueItemDto | undefined, group: RunGroupKey | null): string | null {
  if (group === 'unowned') return unownedReason(run)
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

const STORAGE_KEY = 'antiphon.review.runs.groups'

/** Which groups the person folded or hid, by login, in this browser. */
export interface GroupPrefs {
  closed: Record<string, boolean>
  hidden: string[]
}

export function readGroupPrefs(login: string): GroupPrefs {
  try {
    const mine = (JSON.parse(window.localStorage.getItem(STORAGE_KEY) ?? '{}') as Record<string, Partial<GroupPrefs>>)[login.toLowerCase()]
    return { closed: mine?.closed ?? {}, hidden: mine?.hidden ?? [] }
  } catch {
    return { closed: {}, hidden: [] }
  }
}

export function storeGroupPrefs(login: string, prefs: GroupPrefs): void {
  try {
    const all = JSON.parse(window.localStorage.getItem(STORAGE_KEY) ?? '{}') as Record<string, GroupPrefs>
    window.localStorage.setItem(STORAGE_KEY, JSON.stringify({ ...all, [login.toLowerCase()]: prefs }))
  } catch {
    // Blocked storage: the choice lasts for this page only.
  }
}

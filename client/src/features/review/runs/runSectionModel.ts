import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { sameTeam } from '../reviewFormat'

/**
 * GitHub #226, #361: the runs list split by who must act, for the signed-in person:
 *
 * - **me** ("Mine: waiting for me", GitHub #361): a gate assigned to them (claimed, or picked for them), a gate whose ask names them for
 *   themselves (`addressedPersonally`: assigned, or a named code owner), or their own PR (its resolved author, #346) that needs them: it
 *   waits on its author, awaits fixes, its current checks failed, or it is behind with no round queued. A team member's ask or the
 *   starter fallback (`addressedTo` alone) is not personal;
 * - **myPrs** ("Mine: waiting for approval", GitHub #288): their own PRs that wait on someone else (`author:@me`, waiting on a person);
 * - **anyone** ("Unauthored or unowned", GitHub #361): runs that wait on a person that nobody owns: the author is unresolved behind a
 *   service account (`authorResolvedBy: unknown`), or there is no owner team and no gate team;
 * - **teams**: one group per team of theirs the run waits on (the gate's team, else the resolved owner teams): runs that wait on a human
 *   and that no one has claimed yet, plus runs another person claimed, shown as claimed. A run owned by two of their teams is in both;
 * - **otherTeams** (GitHub #285): one group per such team that is not theirs, for runs that wait on a human and none of their teams has;
 * - GitHub #285 splits what is left by state: **fixes** (waiting for its author's push or recheck), **running**, **queued**, **failed**,
 *   **finished** (merged, closed or skipped) and **rest** (waiting on the bot otherwise, waiting for checks, approved);
 * - **evals** (GitHub #285): eval case runs and dry runs, before anything else, so no live section shows them.
 *
 * Every run is in exactly one of these (a run in two of the viewer's or two other teams is in both team groups). The run's `viewerTeams`
 * (from the server: the viewer's configured teams, else the code host's team membership) says which owner teams are theirs; without it
 * the viewer's `teams` are matched here, and with no membership known at all the team groups are every team owner, without the filter.
 * The server's `groupBy=sections` places runs the same way (ReviewRunSections).
 */
export interface RunSections {
  me: ReviewRunSummaryDto[]
  myPrs: ReviewRunSummaryDto[]
  teams: TeamSection[]
  otherTeams: TeamSection[]
  anyone: ReviewRunSummaryDto[]
  fixes: ReviewRunSummaryDto[]
  running: ReviewRunSummaryDto[]
  queued: ReviewRunSummaryDto[]
  failed: ReviewRunSummaryDto[]
  evals: ReviewRunSummaryDto[]
  rest: ReviewRunSummaryDto[]
  finished: ReviewRunSummaryDto[]
}

/** GitHub #285: `eval` (an eval case run), `dry-run` (a dry run that is not an eval) or `live`, as the `kind:` qualifier reads it. */
export function runKind(run: ReviewRunSummaryDto): 'eval' | 'dry-run' | 'live' {
  return run.eval ? 'eval' : run.dryRun ? 'dry-run' : 'live'
}

export interface TeamSection {
  /** The owner team as the run lists it (for example `@org/platform`). */
  team: string
  runs: ReviewRunSummaryDto[]
}

export interface RunSectionsViewer {
  login: string
  teams: string[]
}

const FINISHED = new Set(['Merged', 'Closed', 'SkippedBudget', 'Failed'])
const DONE = new Set(['Merged', 'Closed', 'SkippedBudget'])

const same = (a: string | null | undefined, b: string | null | undefined) =>
  !!a && !!b && a.replace(/^@/, '').toLowerCase() === b.replace(/^@/, '').toLowerCase()

/**
 * A team owner (`@org/platform`) matches a viewer team written `org/platform`, `@org/platform` or `platform`, by the chip team
 * rule (CARD-2631: `sameTeam`, so a display name, surrounding whitespace or a bare owner against `org/slug` match too).
 */
export function teamMatches(owner: string, viewerTeam: string): boolean {
  return sameTeam(owner, viewerTeam)
}

/** Whether the run waits on a person: at a gate, or the engine says it waits on humans. */
export function waitsOnHuman(run: ReviewRunSummaryDto): boolean {
  return !FINISHED.has(run.status) && (run.status === 'AtGate' || run.waitingOn === 'Humans' || !!run.openGate)
}

/** Who claimed the run's open gate, or null. */
export function claimedBy(run: ReviewRunSummaryDto): string | null {
  return run.openGate?.assigneeLogin ?? null
}

/** GitHub #333: the checks that say where CI stands: the latest head's when the reviewed head's could not be read, else the run's. */
export function currentChecks(run: ReviewRunSummaryDto) {
  const checks = run.checks
  return checks?.unknown && checks.latest ? checks.latest : (checks ?? null)
}

/**
 * GitHub #226/#361: "Mine: waiting for me": a gate assigned to the viewer or asking them for themselves (`addressedPersonally`), or the
 * viewer's own PR that needs them: waiting on its author or awaiting fixes, failed checks, or behind with no round queued.
 */
export function forMe(run: ReviewRunSummaryDto, me: string): boolean {
  if (FINISHED.has(run.status) || !me.trim()) return false
  const gate = run.openGate
  if (gate && (same(gate.assigneeLogin, me) || (gate.addressedPersonally ?? []).some((login) => same(login, me)))) return true
  if (!same(run.subject.authorLogin, me)) return false
  return (
    run.waitingOn === 'Author' ||
    run.status === 'AwaitingFixes' ||
    currentChecks(run)?.state?.toLowerCase() === 'failed' ||
    (!!run.behindHeadSha && run.pendingRound == null && run.status !== 'Running' && run.status !== 'Queued')
  )
}

/** GitHub #361: the run's author is still unresolved behind a service account. */
export function authorUnknown(run: ReviewRunSummaryDto): boolean {
  return (run.subject.authorResolvedBy ?? '').toLowerCase() === 'unknown'
}

/** GitHub #361: no owner team resolved and the gate names no team. */
export function noOwnerTeam(run: ReviewRunSummaryDto): boolean {
  return !(run.subject.owners ?? []).some((o) => o.kind === 'Team') && !run.openGate?.teamKey?.trim()
}

/** GitHub #361: nobody owns the run: its author is unresolved, or it has no owner team (nor gate team). */
export function unowned(run: ReviewRunSummaryDto): boolean {
  return authorUnknown(run) || noOwnerTeam(run)
}

/** GitHub #361: why a run is in "Unauthored or unowned", each with how to fix it. */
export function unownedReason(run: ReviewRunSummaryDto): string {
  const reasons: string[] = []
  if (authorUnknown(run)) reasons.push('Author unknown: add a `Requested by: @login` line to the PR')
  if (noOwnerTeam(run)) reasons.push('No owner team: add a CODEOWNERS line or a Review:Owners fallback')
  return reasons.join('; ')
}

type Simple = 'me' | 'myPrs' | 'anyone' | 'fixes' | 'running' | 'queued' | 'failed' | 'evals' | 'rest' | 'finished'

/** The section a run takes before the team sections, or null when it waits on a person (GitHub #226, #285). */
function simpleSection(run: ReviewRunSummaryDto, me: string): Simple | null {
  if (runKind(run) !== 'live') return 'evals'
  if (forMe(run, me)) return 'me'
  if (run.status === 'Failed') return 'failed'
  if (DONE.has(run.status)) return 'finished'
  if (waitsOnHuman(run)) return same(run.subject.authorLogin, me) ? 'myPrs' : null
  if (run.status === 'AwaitingFixes') return 'fixes'
  if (run.status === 'Running') return 'running'
  if (run.status === 'Queued') return 'queued'
  return run.waitingOn === 'Author' ? 'fixes' : 'rest'
}

export function sectionRuns(runs: ReviewRunSummaryDto[], viewer: RunSectionsViewer): RunSections {
  const simple: Record<Simple, ReviewRunSummaryDto[]> = {
    me: [], myPrs: [], anyone: [], fixes: [], running: [], queued: [], failed: [], evals: [], rest: [], finished: [],
  }
  const teams = new Map<string, TeamSection>()
  const otherTeams = new Map<string, TeamSection>()
  const membershipKnown = viewer.teams.length > 0
  for (const run of runs) {
    const section = simpleSection(run, viewer.login)
    if (section) {
      simple[section].push(run)
      continue
    }
    // GitHub #361: a run nobody owns (no owner team and no gate team, or its author unresolved) is "Unauthored or unowned".
    if (unowned(run)) {
      simple.anyone.push(run)
      continue
    }
    // GitHub #361: the gate's team first (the team its ask went to), else the owner teams.
    const gateTeam = run.openGate?.teamKey || null
    const owners = gateTeam ? [gateTeam] : (run.subject.owners ?? []).filter((o) => o.kind === 'Team').map((o) => o.name)
    // The server says which teams are the viewer's (configured teams, else the code host's membership); else match here.
    const known =
      gateTeam && run.viewerTeams
        ? run.viewerTeams.some((t) => teamMatches(gateTeam, t) || teamMatches(t, gateTeam)) ? [gateTeam] : []
        : run.viewerTeams
    const mine = known ?? (membershipKnown ? owners.filter((o) => viewer.teams.some((t) => teamMatches(o, t))) : owners)
    // GitHub #285: a run waiting on an owner team the viewer is not in goes under that team's name.
    const into = mine.length > 0 ? teams : otherTeams
    for (const owner of mine.length > 0 ? mine : owners) {
      const key = owner.replace(/^@/, '').toLowerCase()
      const group = into.get(key) ?? { team: owner, runs: [] }
      group.runs.push(run)
      into.set(key, group)
    }
  }
  // Unclaimed first in each team; teams by name. Awaiting fixes by author (GitHub #285), then the oldest first.
  const sorted = (groups: Map<string, TeamSection>) =>
    [...groups.values()]
      .map((t) => ({ ...t, runs: [...t.runs].sort((a, b) => Number(!!claimedBy(a)) - Number(!!claimedBy(b))) }))
      .sort((a, b) => a.team.localeCompare(b.team))
  const fixes = [...simple.fixes].sort(
    (a, b) => a.subject.authorLogin.localeCompare(b.subject.authorLogin) || (a.updatedAt ?? '').localeCompare(b.updatedAt ?? ''),
  )
  return { ...simple, fixes, teams: sorted(teams), otherTeams: sorted(otherTeams) }
}

/** GitHub #285: the eval and dry runs grouped by eval (suite) and variant, each with its run count and total cost; dry runs last. */
export interface EvalGroup {
  key: string
  title: string
  runs: ReviewRunSummaryDto[]
  costUsd: number
}

export function evalGroups(runs: ReviewRunSummaryDto[]): EvalGroup[] {
  const groups = new Map<string, EvalGroup>()
  for (const run of runs) {
    const e = run.eval
    const key = e ? `${e.evalId}|${e.variant ?? ''}` : 'dry-run'
    const title = e ? `${e.suite || 'Eval'} · eval ${e.evalId}${e.variant ? ` · ${e.variant}` : ''}` : 'Dry runs'
    const group = groups.get(key) ?? { key, title, runs: [], costUsd: 0 }
    group.runs.push(run)
    group.costUsd += run.costUsd ?? 0
    groups.set(key, group)
  }
  return [...groups.values()].sort((a, b) => Number(a.key === 'dry-run') - Number(b.key === 'dry-run') || a.title.localeCompare(b.title))
}

/**
 * GitHub #226: the runs list's view (sections or the flat grid), kept per person in this browser. GitHub #281: which sections are collapsed
 * or hidden is kept per person on the server and in the URL (queue/queueSections.ts).
 */
export interface RunSectionsPrefs {
  flat: boolean
}

export const RUN_SECTIONS_STORAGE_KEY = 'antiphon.review.runs.sections'
const DEFAULT_PREFS: RunSectionsPrefs = { flat: false }

export function readSectionsPrefs(login: string): RunSectionsPrefs {
  try {
    const all = JSON.parse(window.localStorage.getItem(RUN_SECTIONS_STORAGE_KEY) ?? '{}') as Record<string, RunSectionsPrefs>
    const mine = all[login.toLowerCase()]
    return mine ? { flat: !!mine.flat } : DEFAULT_PREFS
  } catch {
    return DEFAULT_PREFS
  }
}

export function storeSectionsPrefs(login: string, prefs: RunSectionsPrefs): void {
  try {
    const all = JSON.parse(window.localStorage.getItem(RUN_SECTIONS_STORAGE_KEY) ?? '{}') as Record<string, RunSectionsPrefs>
    all[login.toLowerCase()] = prefs
    window.localStorage.setItem(RUN_SECTIONS_STORAGE_KEY, JSON.stringify(all))
  } catch {
    // Blocked storage: the choice lasts for this page only.
  }
}

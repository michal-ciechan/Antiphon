import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'

/**
 * GitHub #226: the review runs list split by who must act, for the signed-in person:
 *
 * - **me**: a gate assigned to them (claimed, or picked for them), a gate whose ask is addressed to them by name, or a run on
 *   their own PR that waits on its author (findings to fix, a question to answer);
 * - **teams**: one group per team of theirs that owns the change (the run's resolved code owners): runs that wait on a human and
 *   that no one has claimed yet, plus runs another person claimed, shown as claimed. A run owned by two of their teams is in both;
 * - **anyone**: runs that wait on a human with no owner team of theirs (the fallback queue);
 * - **rest**: runs waiting on the bot or an author who is not them, running, or finished.
 *
 * Every run is in exactly one of me, teams (one or more groups), anyone and rest. The run's `viewerTeams` (from the server: the
 * viewer's configured teams, else the code host's team membership) says which owner teams are theirs; without it the viewer's
 * `teams` are matched here, and with no membership known at all the team groups are every team owner, without the filter.
 */
export interface RunSections {
  me: ReviewRunSummaryDto[]
  teams: TeamSection[]
  anyone: ReviewRunSummaryDto[]
  rest: ReviewRunSummaryDto[]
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

const same = (a: string | null | undefined, b: string | null | undefined) =>
  !!a && !!b && a.replace(/^@/, '').toLowerCase() === b.replace(/^@/, '').toLowerCase()

/** A team owner (`@org/platform`) matches a viewer team written `org/platform`, `@org/platform` or `platform`. */
export function teamMatches(owner: string, viewerTeam: string): boolean {
  if (same(owner, viewerTeam)) return true
  const short = owner.replace(/^@/, '').split('/').pop() ?? ''
  return same(short, viewerTeam)
}

/** Whether the run waits on a person: at a gate, or the engine says it waits on humans. */
export function waitsOnHuman(run: ReviewRunSummaryDto): boolean {
  return !FINISHED.has(run.status) && (run.status === 'AtGate' || run.waitingOn === 'Humans' || !!run.openGate)
}

/** Who claimed the run's open gate, or null. */
export function claimedBy(run: ReviewRunSummaryDto): string | null {
  return run.openGate?.assigneeLogin ?? null
}

function forMe(run: ReviewRunSummaryDto, me: string): boolean {
  if (FINISHED.has(run.status)) return false
  const gate = run.openGate
  if (gate && (same(gate.assigneeLogin, me) || (gate.addressedTo ?? []).some((login) => same(login, me)))) return true
  return run.waitingOn === 'Author' && same(run.subject.authorLogin, me)
}

export function sectionRuns(runs: ReviewRunSummaryDto[], viewer: RunSectionsViewer): RunSections {
  const me: ReviewRunSummaryDto[] = []
  const anyone: ReviewRunSummaryDto[] = []
  const rest: ReviewRunSummaryDto[] = []
  const teams = new Map<string, TeamSection>()
  const membershipKnown = viewer.teams.length > 0
  for (const run of runs) {
    if (forMe(run, viewer.login)) {
      me.push(run)
      continue
    }
    if (!waitsOnHuman(run)) {
      rest.push(run)
      continue
    }
    const owners = run.subject.owners.filter((o) => o.kind === 'Team').map((o) => o.name)
    // The server says which owner teams are the viewer's (configured teams, else the code host's membership); else match here.
    const mine = run.viewerTeams ?? (membershipKnown ? owners.filter((o) => viewer.teams.some((t) => teamMatches(o, t))) : owners)
    if (mine.length === 0) {
      anyone.push(run)
      continue
    }
    for (const owner of mine) {
      const key = owner.replace(/^@/, '').toLowerCase()
      const section = teams.get(key) ?? { team: owner, runs: [] }
      section.runs.push(run)
      teams.set(key, section)
    }
  }
  // Unclaimed first in each team; teams by name.
  const sorted = [...teams.values()]
    .map((t) => ({ ...t, runs: [...t.runs].sort((a, b) => Number(!!claimedBy(a)) - Number(!!claimedBy(b))) }))
    .sort((a, b) => a.team.localeCompare(b.team))
  return { me, teams: sorted, anyone, rest }
}

/** GitHub #226: the runs list's view (sections or the flat grid) and collapsed sections, kept per person in this browser. */
export interface RunSectionsPrefs {
  flat: boolean
  collapsed: Record<string, boolean>
}

export const RUN_SECTIONS_STORAGE_KEY = 'antiphon.review.runs.sections'
const DEFAULT_PREFS: RunSectionsPrefs = { flat: false, collapsed: { rest: true } }

export function readSectionsPrefs(login: string): RunSectionsPrefs {
  try {
    const all = JSON.parse(window.localStorage.getItem(RUN_SECTIONS_STORAGE_KEY) ?? '{}') as Record<string, RunSectionsPrefs>
    const mine = all[login.toLowerCase()]
    return mine ? { flat: !!mine.flat, collapsed: { ...DEFAULT_PREFS.collapsed, ...(mine.collapsed ?? {}) } } : DEFAULT_PREFS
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

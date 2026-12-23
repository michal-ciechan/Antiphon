import { describe, expect, it } from 'vitest'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { evalGroups, sectionRuns, teamMatches } from './runSectionModel'

type Opts = {
  status?: ReviewRunSummaryDto['status']
  waitingOn?: ReviewRunSummaryDto['waitingOn']
  author?: string
  teams?: string[]
  assignee?: string | null
  addressedTo?: string[]
  addressedPersonally?: string[]
  teamKey?: string | null
  openedBy?: string
  resolvedBy?: string | null
  checks?: 'passed' | 'failed' | 'pending'
  behind?: string | null
  gate?: boolean
  eval?: { evalId: string; suite: string; case: string; variant: string | null; repeat: number }
  dryRun?: boolean
  cost?: number
  updatedAt?: string
}

const run = (id: string, o: Opts = {}): ReviewRunSummaryDto =>
  ({
    id,
    status: o.status ?? 'AtGate',
    waitingOn: o.waitingOn === undefined ? 'Humans' : o.waitingOn,
    subject: {
      authorLogin: o.author ?? 'dana',
      openedByLogin: o.openedBy ?? o.author ?? 'dana',
      authorResolvedBy: o.resolvedBy ?? null,
      owners: (o.teams ?? []).map((name) => ({ kind: 'Team', name })),
    },
    checks: o.checks ? { headSha: 'abc', state: o.checks, passed: 0, total: 1, summary: '', readAt: '', checks: [] } : null,
    behindHeadSha: o.behind ?? null,
    pendingRound: null,
    eval: o.eval ?? null,
    dryRun: !!o.dryRun || !!o.eval,
    costUsd: o.cost ?? 0,
    updatedAt: o.updatedAt ?? '2026-12-15T09:00:00Z',
    openGate:
      o.gate === false
        ? null
        : { id: `g-${id}`, kind: 'ApprovalGate', nodeId: null, title: 'Approval gate', assignee: o.assignee ?? null, openedAt: '', assigneeLogin: o.assignee ?? null,
            addressedTo: o.addressedTo ?? o.addressedPersonally ?? [], addressedPersonally: o.addressedPersonally ?? [], teamKey: o.teamKey ?? null },
  }) as unknown as ReviewRunSummaryDto

const lee = { login: 'lee', teams: ['platform', 'org/deploy'] }
const ids = (runs: ReviewRunSummaryDto[]) => runs.map((r) => r.id)

// GitHub #226 acceptance criteria.
describe('sectionRuns', () => {
  it('puts a run whose gate asks the viewer for themselves under "Mine: waiting for me" and nowhere else', () => {
    const s = sectionRuns([run('a', { addressedPersonally: ['Lee'], teams: ['@org/platform'] })], lee)
    expect(ids(s.me)).toEqual(['a'])
    expect(s.teams).toEqual([])
    expect(s.anyone).toEqual([])
    expect(s.rest).toEqual([])
  })

  it('lists a run owned by two of the viewer\'s teams in both team sections', () => {
    const s = sectionRuns([run('b', { teams: ['@org/platform', '@org/deploy', '@org/other'] })], lee)
    expect(s.teams.map((t) => [t.team, ids(t.runs)])).toEqual([
      ['@org/deploy', ['b']],
      ['@org/platform', ['b']],
    ])
    expect(s.me).toEqual([])
  })

  it('moves a picked-up run to the claimer\'s "Mine: waiting for me" and marks it claimed for the rest of the team', () => {
    const claimed = run('c', { teams: ['@org/platform'], assignee: 'lee' })
    expect(ids(sectionRuns([claimed], lee).me)).toEqual(['c'])
    const forKim = sectionRuns([claimed, run('d', { teams: ['@org/platform'] })], { login: 'kim', teams: ['platform'] })
    expect(forKim.teams[0].runs.map((r) => [r.id, r.openGate?.assigneeLogin])).toEqual([
      ['d', null],
      ['c', 'lee'],
    ])
  })

  it('GH288_puts_the_viewers_own_prs_waiting_on_others_under_my_prs_not_under_their_team', () => {
    const s = sectionRuns(
      [
        run('own', { author: 'Lee', teams: ['@org/platform'] }),
        run('own-fixes', { author: 'lee', status: 'AwaitingFixes', waitingOn: 'Author', gate: false }),
        run('theirs', { teams: ['@org/platform'] }),
      ],
      lee,
    )
    expect(ids(s.myPrs)).toEqual(['own'])
    expect(ids(s.me)).toEqual(['own-fixes'])
    expect(s.teams.map((t) => [t.team, ids(t.runs)])).toEqual([['@org/platform', ['theirs']]])
  })

  it('GH285_names_the_other_team_a_run_waits_on_and_keeps_only_runs_with_no_owner_team_under_unauthored_or_unowned', () => {
    const s = sectionRuns([run('e', { teams: ['@org/billing'] }), run('f'), run('e2', { teams: ['@org/billing', '@org/risk'] })], lee)
    expect(s.otherTeams.map((t) => [t.team, ids(t.runs)])).toEqual([
      ['@org/billing', ['e', 'e2']],
      ['@org/risk', ['e2']],
    ])
    expect(ids(s.anyone)).toEqual(['f'])
    expect(s.teams).toEqual([])
  })

  it('GH285_splits_what_is_left_by_state_and_lists_awaiting_fixes_by_author', () => {
    const s = sectionRuns(
      [
        run('g', { status: 'Running', waitingOn: 'Bot', gate: false, teams: ['@org/platform'] }),
        run('q', { status: 'Queued', waitingOn: 'Bot', gate: false }),
        run('h', { status: 'Merged', waitingOn: null, gate: false, author: 'lee' }),
        run('s', { status: 'SkippedBudget', waitingOn: null, gate: false, author: 'lee' }),
        run('x', { status: 'Failed', waitingOn: null, gate: false, author: 'lee' }),
        run('i', { status: 'AwaitingFixes', waitingOn: 'Author', gate: false, author: 'zed' }),
        run('i2', { status: 'AwaitingFixes', waitingOn: 'Author', gate: false, author: 'amy' }),
        run('c', { status: 'AwaitingChecks', waitingOn: 'Bot', gate: false }),
      ],
      lee,
    )
    expect(ids(s.running)).toEqual(['g'])
    expect(ids(s.queued)).toEqual(['q'])
    expect(ids(s.finished)).toEqual(['h', 's'])
    expect(ids(s.failed)).toEqual(['x'])
    expect(ids(s.fixes)).toEqual(['i2', 'i'])
    expect(ids(s.rest)).toEqual(['c'])
    expect(s.me.length + s.teams.length + s.otherTeams.length + s.anyone.length).toBe(0)
  })

  it('GH285_puts_eval_and_dry_runs_only_in_evals_grouped_by_eval_and_variant_with_their_cost', () => {
    const e = (variant: string | null, c: string) => ({ evalId: 'ab12', suite: 'golden', case: c, variant, repeat: 1 })
    const s = sectionRuns(
      [
        run('a', { eval: e('baseline', 'one'), cost: 0.5, assignee: 'lee' }),
        run('b', { eval: e('candidate', 'one'), cost: 0.25, teams: ['@org/platform'] }),
        run('c', { eval: e('candidate', 'two'), cost: 0.75, status: 'Running', waitingOn: 'Bot', gate: false }),
        run('d', { dryRun: true, cost: 1, status: 'Failed', waitingOn: null, gate: false }),
        run('live'),
      ],
      lee,
    )
    expect(ids(s.evals)).toEqual(['a', 'b', 'c', 'd'])
    expect(ids(s.anyone)).toEqual(['live'])
    expect(s.me.length + s.teams.length + s.running.length + s.failed.length).toBe(0)
    expect(evalGroups(s.evals).map((g) => [g.title, ids(g.runs), g.costUsd])).toEqual([
      ['golden · eval ab12 · baseline', ['a'], 0.5],
      ['golden · eval ab12 · candidate', ['b', 'c'], 1],
      ['Dry runs', ['d'], 1],
    ])
  })

  it('puts a run on the viewer\'s own PR waiting on its author under "Mine: waiting for me"', () => {
    const s = sectionRuns([run('j', { status: 'AwaitingFixes', waitingOn: 'Author', gate: false, author: 'LEE' })], lee)
    expect(ids(s.me)).toEqual(['j'])
  })

  it('falls back to every owner team when the viewer\'s membership is unknown', () => {
    const s = sectionRuns([run('k', { teams: ['@org/billing'] })], { login: 'lee', teams: [] })
    expect(s.teams.map((t) => t.team)).toEqual(['@org/billing'])
    expect(s.anyone).toEqual([])
  })

  it('section counts equal the rows: each run is counted once per section it is shown in', () => {
    const runs = [run('a', { assignee: 'lee' }), run('b', { teams: ['@org/platform'] }), run('c'), run('d', { status: 'Running', waitingOn: 'Bot', gate: false }),
      run('e', { teams: ['@org/billing'] }), run('f', { status: 'Failed', waitingOn: null, gate: false }), run('g', { dryRun: true })]
    const s = sectionRuns(runs, lee)
    const teamRuns = [...s.teams, ...s.otherTeams].reduce((n, t) => n + t.runs.length, 0)
    const flat = s.me.length + s.anyone.length + s.fixes.length + s.running.length + s.queued.length + s.failed.length + s.evals.length
      + s.rest.length + s.finished.length
    expect(teamRuns + flat).toBe(runs.length)
  })
})

// GitHub #361 acceptance: personal sections split by what the viewer must do.
describe('GH361 sections', () => {
  it('GH361_own_awaiting_fixes_pr_is_mine_waiting_for_me', () => {
    const s = sectionRuns([run('a', { author: 'lee', status: 'AwaitingFixes', waitingOn: 'Bot', gate: false, teams: ['@org/platform'] })], lee)
    expect(ids(s.me)).toEqual(['a'])
    expect(s.fixes).toEqual([])
  })

  it('GH361_own_clean_pr_at_an_approval_gate_is_mine_waiting_for_approval', () => {
    const s = sectionRuns([run('b', { author: 'lee', teams: ['@org/platform'], checks: 'passed' })], lee)
    expect(ids(s.myPrs)).toEqual(['b'])
    expect(s.me).toEqual([])
  })

  it('GH361_a_gate_on_my_team_asked_of_me_as_a_team_member_is_my_team_not_me', () => {
    const s = sectionRuns([run('c', { teamKey: '@org/platform', addressedTo: ['lee', 'kim'], addressedPersonally: [], teams: ['@org/platform'] })], lee)
    expect(s.me).toEqual([])
    expect(s.teams.map((t) => [t.team, ids(t.runs)])).toEqual([['@org/platform', ['c']]])
  })

  it('GH361_a_gate_addressed_to_me_personally_is_me', () => {
    const s = sectionRuns([run('d', { teamKey: '@org/platform', addressedTo: ['lee', 'kim'], addressedPersonally: ['@LEE'], teams: ['@org/platform'] })], lee)
    expect(ids(s.me)).toEqual(['d'])
    expect(s.teams).toEqual([])
  })

  it('GH361_a_bot_pr_whose_author_is_unknown_is_unauthored_even_with_an_owner_team', () => {
    const s = sectionRuns([run('e', { author: 'deps[bot]', openedBy: 'deps[bot]', resolvedBy: 'unknown', teams: ['@org/platform'] })], lee)
    expect(ids(s.anyone)).toEqual(['e'])
    expect(s.teams).toEqual([])
  })

  it('GH361_a_pr_with_no_owners_that_reached_me_only_as_the_starter_is_unowned', () => {
    const s = sectionRuns([run('f', { addressedTo: ['lee'], addressedPersonally: [] })], lee)
    expect(ids(s.anyone)).toEqual(['f'])
    expect(s.me).toEqual([])
  })

  it('GH361_a_bot_pr_resolved_to_me_waiting_on_its_author_is_mine_waiting_for_me', () => {
    const s = sectionRuns(
      [run('g', { author: 'lee', openedBy: 'release-bot[bot]', resolvedBy: 'requested-by', waitingOn: 'Author', status: 'AwaitingFixes', gate: false })],
      lee,
    )
    expect(ids(s.me)).toEqual(['g'])
  })

  it('GH361_own_pr_with_failed_checks_is_me', () => {
    const s = sectionRuns([run('h', { author: 'lee', status: 'AwaitingChecks', waitingOn: 'Bot', gate: false, checks: 'failed' })], lee)
    expect(ids(s.me)).toEqual(['h'])
  })

  it('GH361_own_pr_behind_with_no_round_queued_is_me_but_not_while_running', () => {
    const s = sectionRuns(
      [
        run('i', { author: 'lee', status: 'Approved', waitingOn: null, gate: false, behind: 'ef50a8c' }),
        run('j', { author: 'lee', status: 'Running', waitingOn: 'Bot', gate: false, behind: 'ef50a8c' }),
      ],
      lee,
    )
    expect(ids(s.me)).toEqual(['i'])
    expect(ids(s.running)).toEqual(['j'])
  })

  it('GH361_a_gate_team_the_viewer_is_not_in_goes_under_that_team_even_when_an_owner_team_is_theirs', () => {
    const r = { ...run('k', { teamKey: '@org/billing', teams: ['@org/platform'] }), viewerTeams: ['@org/platform'] } as ReviewRunSummaryDto
    const s = sectionRuns([r], lee)
    expect(s.teams).toEqual([])
    expect(s.otherTeams.map((t) => [t.team, ids(t.runs)])).toEqual([['@org/billing', ['k']]])
  })
})

describe('teamMatches', () => {
  it('matches a full or short team name, with or without @', () => {
    expect(teamMatches('@org/platform', 'platform')).toBe(true)
    expect(teamMatches('@org/platform', 'org/platform')).toBe(true)
    expect(teamMatches('@org/platform', '@ORG/Platform')).toBe(true)
    expect(teamMatches('@org/platform', 'deploy')).toBe(false)
  })
})

describe('server membership', () => {
  it('uses the run\'s viewerTeams (code host membership) over matching the viewer\'s configured teams', () => {
    const r = { ...run('m', { teams: ['@org/platform', '@org/billing'] }), viewerTeams: ['@org/billing'] } as ReviewRunSummaryDto
    const s = sectionRuns([r, { ...run('n', { teams: ['@org/platform'] }), viewerTeams: [] } as ReviewRunSummaryDto], { login: 'lee', teams: [] })
    expect(s.teams.map((t) => [t.team, ids(t.runs)])).toEqual([['@org/billing', ['m']]])
    // GitHub #285: none of the viewer's teams owns `n`, so it waits under its owner team's name, not "Unauthored or unowned".
    expect(s.otherTeams.map((t) => [t.team, ids(t.runs)])).toEqual([['@org/platform', ['n']]])
    expect(s.anyone).toEqual([])
  })
})

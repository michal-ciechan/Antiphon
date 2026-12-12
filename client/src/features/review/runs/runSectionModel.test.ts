import { describe, expect, it } from 'vitest'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { sectionRuns, teamMatches } from './runSectionModel'

type Opts = {
  status?: ReviewRunSummaryDto['status']
  waitingOn?: ReviewRunSummaryDto['waitingOn']
  author?: string
  teams?: string[]
  assignee?: string | null
  addressedTo?: string[]
  gate?: boolean
}

const run = (id: string, o: Opts = {}): ReviewRunSummaryDto =>
  ({
    id,
    status: o.status ?? 'AtGate',
    waitingOn: o.waitingOn === undefined ? 'Humans' : o.waitingOn,
    subject: { authorLogin: o.author ?? 'dana', owners: (o.teams ?? []).map((name) => ({ kind: 'Team', name })) },
    openGate:
      o.gate === false
        ? null
        : { id: `g-${id}`, kind: 'ApprovalGate', nodeId: null, title: 'Approval gate', assignee: o.assignee ?? null, openedAt: '', assigneeLogin: o.assignee ?? null, addressedTo: o.addressedTo ?? [] },
  }) as unknown as ReviewRunSummaryDto

const lee = { login: 'lee', teams: ['platform', 'org/deploy'] }
const ids = (runs: ReviewRunSummaryDto[]) => runs.map((r) => r.id)

// GitHub #226 acceptance criteria.
describe('sectionRuns', () => {
  it('puts a run whose gate is addressed to the viewer under "Waiting for me" and nowhere else', () => {
    const s = sectionRuns([run('a', { addressedTo: ['Lee'], teams: ['@org/platform'] })], lee)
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

  it('moves a picked-up run to the claimer\'s "Waiting for me" and marks it claimed for the rest of the team', () => {
    const claimed = run('c', { teams: ['@org/platform'], assignee: 'lee' })
    expect(ids(sectionRuns([claimed], lee).me)).toEqual(['c'])
    const forKim = sectionRuns([claimed, run('d', { teams: ['@org/platform'] })], { login: 'kim', teams: ['platform'] })
    expect(forKim.teams[0].runs.map((r) => [r.id, r.openGate?.assigneeLogin])).toEqual([
      ['d', null],
      ['c', 'lee'],
    ])
  })

  it('puts a human-waiting run with no owner team of the viewer under "Waiting for anyone"', () => {
    const s = sectionRuns([run('e', { teams: ['@org/billing'] }), run('f')], lee)
    expect(ids(s.anyone)).toEqual(['e', 'f'])
  })

  it('keeps bot-waiting, running and finished runs in "Everything else" only', () => {
    const s = sectionRuns(
      [
        run('g', { status: 'Running', waitingOn: 'Bot', gate: false, teams: ['@org/platform'] }),
        run('h', { status: 'Merged', waitingOn: null, gate: false, author: 'lee' }),
        run('s', { status: 'SkippedBudget', waitingOn: null, gate: false, author: 'lee' }),
        run('i', { status: 'AwaitingFixes', waitingOn: 'Author', gate: false, author: 'dana' }),
      ],
      lee,
    )
    expect(ids(s.rest)).toEqual(['g', 'h', 's', 'i'])
    expect(s.me.length + s.teams.length + s.anyone.length).toBe(0)
  })

  it('puts a run on the viewer\'s own PR waiting on its author under "Waiting for me"', () => {
    const s = sectionRuns([run('j', { status: 'AwaitingFixes', waitingOn: 'Author', gate: false, author: 'LEE' })], lee)
    expect(ids(s.me)).toEqual(['j'])
  })

  it('falls back to every owner team when the viewer\'s membership is unknown', () => {
    const s = sectionRuns([run('k', { teams: ['@org/billing'] })], { login: 'lee', teams: [] })
    expect(s.teams.map((t) => t.team)).toEqual(['@org/billing'])
    expect(s.anyone).toEqual([])
  })

  it('section counts equal the rows: each run is counted once per section it is shown in', () => {
    const runs = [run('a', { assignee: 'lee' }), run('b', { teams: ['@org/platform'] }), run('c'), run('d', { status: 'Running', waitingOn: 'Bot', gate: false })]
    const s = sectionRuns(runs, lee)
    expect(s.me.length + s.teams.reduce((n, t) => n + t.runs.length, 0) + s.anyone.length + s.rest.length).toBe(runs.length)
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
    expect(ids(s.anyone)).toEqual(['n'])
  })
})

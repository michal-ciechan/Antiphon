import { describe, expect, it } from 'vitest'
import { ALICE, DANA, HUGO, NOW, requiredChecks, seededFindings, seededRun } from './runStorySeed'
import { costByModel, costByRound, currentReviewers, journeyOf, movesOf, roundStepsOf, timeLeft } from './runMove'
import { newsOf, roundAt, stillOpen } from './sinceModel'

const brief = (n: number, viewer: typeof ALICE) => movesOf(seededRun(n), viewer, NOW).map((m) => [m.by, m.who])

describe('whose move it is', () => {
  it('is yours only when the decision is assigned to you', () => {
    expect(brief(612, HUGO)).toEqual([['you', 'Your move']])
    expect(brief(612, ALICE)).toEqual([['person', 'Hugo Martin']])
  })

  it('is your team while nobody has taken it, and names the team for others', () => {
    expect(brief(609, ALICE)).toEqual([['team', 'Your team']])
    expect(brief(609, DANA)).toEqual([['team', 'payments-core']])
  })

  it('says both when a review runs and a person has to decide', () => {
    expect(brief(618, ALICE)).toEqual([['team', 'Your team'], ['antiphon', 'Antiphon']])
  })

  it('does not call on someone who was only named in advance', () => {
    const moves = movesOf(seededRun(1842), ALICE, NOW)
    expect(moves.map((m) => m.by)).toEqual(['antiphon'])
    expect(moves[0].text).toContain('After that, Gita Rao decides.')
  })

  it('never says gate', () => {
    for (const n of [612, 618, 609, 1842, 1851])
      for (const viewer of [ALICE, HUGO,
        DANA]) expect(movesOf(seededRun(n), viewer, NOW).map((m) => m.text).join(' ')).not.toMatch(/\bgate\b/i)
  })

  it('names the checks a clean review waits for', () => {
    const run = seededRun(612,
      { status: 'AwaitingChecks', gates: [], openGate: null, checks: requiredChecks('3b81f0d', { pending: ['openapi-lint'] }) })
    expect(movesOf(run, ALICE, NOW).map((m) => m.text)).toEqual(['The review is clean. Waiting for openapi-lint.'])
    expect(journeyOf(run).find((s) => s.name === 'CI checks')).toMatchObject({ state: 'now', note: '3/4 passed' })
  })
})

describe('a running round', () => {
  it('has five steps, with the reviewers counted on the third', () => {
    const steps = roundStepsOf(seededRun(618), NOW)
    expect(steps.map((s) => s.state)).toEqual(['done', 'done', 'now', 'later', 'later'])
    expect(steps[2].note).toBe('3 of 4 done')
    expect(currentReviewers(seededRun(618)).filter((r) => r.status === 'Running').map((r) => r.name)).toEqual(['concurrency'])
  })

  it('guesses from earlier rounds, else from the usual round, else not at all', () => {
    expect(timeLeft(seededRun(618), NOW).kind).toBe('late')
    const first = seededRun(1842)
    expect(timeLeft(first, NOW)).toEqual({ kind: 'unknown' })
    expect(timeLeft(first, NOW, 60 * 60)).toMatchObject({ kind: 'left' })
    expect(timeLeft(first, NOW, 60)).toEqual({ kind: 'late', usualSeconds: 60 })
  })
})

it('splits the whole cost by model and by round', () => {
  const run = seededRun(612)
  const sum = (xs: { costUsd: number }[]) => xs.reduce((total, x) => total + x.costUsd, 0)
  expect(sum(costByModel(run))).toBeCloseTo(run.costUsd, 6)
  expect(sum(costByRound(run))).toBeCloseTo(run.costUsd, 6)
  expect(costByRound(run).map((r) => r.round)).toEqual([1, 2, 3])
})

describe('since you were here', () => {
  it('tells the story newest first, back to the start', () => {
    const run = seededRun(612)
    const news = newsOf(run, seededFindings(612))
    const times = news.map((n) => Date.parse(n.at))
    expect(times).toEqual([...times].sort((a, b) => b - a))
    expect(news.filter((n) => n.kind === 'opened')).toHaveLength(1)
    expect(news.filter((n) => n.kind === 'push' || n.kind === 'opened')).toHaveLength(run.iterations.length)
    expect(new Set(news.map((n) => n.id)).size).toBe(news.length)
  })

  it('counts what a round found when none of it is posted: a dry run, or a change with no pull request', () => {
    const findings = seededFindings(612).map((f) => ({ ...f, posted: false }))
    const rounds = newsOf(seededRun(612), findings).filter((n) => n.kind === 'round')
    expect(rounds.flatMap((n) => n.findings)).toHaveLength(findings.length)
    expect(rounds.at(-1)?.text).toMatch(/^Round 1 found [1-9]/)
  })

  it('knows the round of a moment, and lists what is open worst first', () => {
    const run = seededRun(612)
    expect(roundAt(run, run.iterations[1].startedAt)).toBe(run.iterations[1].round)
    expect(roundAt(run, '2020-01-01T00:00:00Z')).toBeNull()
    const open = stillOpen(seededFindings(612))
    expect(open[0].severity).toBe('Blocker')
    expect(open.every((f) => ['Open', 'WillFix', 'Disputed'].includes(f.status))).toBe(true)
  })
})

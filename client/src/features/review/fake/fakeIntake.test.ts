import { describe, expect, it } from 'vitest'
import { ApiError } from '../../../api/client'
import { FAKE_ENTERPRISE_URL, FAKE_INTAKE_MODEL, fakeIntakeUsedModel, resolveFakeIntake } from './fakeIntake'
import { createFakeReviewApi } from './fakeReviewApi'
import { createSeed, runIdFor } from './seed'

const NOW = Date.parse('2026-11-22T12:00:00Z')
const runs = createSeed(NOW).runs
const read = (text: string) => resolveFakeIntake(text, runs)
const stepNames = (text: string) => read(text).steps.map((s) => `${s.name}:${s.outcome}`)

describe('fake intake resolver', () => {
  it('reads a github.com pull request link by pattern, whatever follows the number', () => {
    for (const tail of ['', '/files', '?diff=split', '#discussion_r1', '/commits/abc123']) {
      const r = read(`https://github.com/lumen/payments-api/pull/612${tail}`)
      expect(r).toMatchObject({
        status: 'Resolved',
        source: 'Pattern',
        kind: 'GitHubPullRequest',
        hostUrl: 'https://github.com',
        enterprise: false,
        request: { host: 'GitHub', repo: 'lumen/payments-api', prNumber: 612 },
        repo: 'lumen/payments-api',
        prNumber: 612,
        title: 'Refunds: idempotency keys and partial refunds',
        titleSource: 'PullRequest',
        authorLogin: 'asmith',
        state: 'Open',
        baseRef: 'main',
        headRef: 'asmith/refund-idempotency',
        existingRunId: runIdFor(612),
        ai: null,
      })
      // the pull request's own title is the server default, so the request leaves it out
      expect(r.request).not.toHaveProperty('title')
    }
    expect(stepNames('https://github.com/lumen/payments-api/pull/612')).toEqual(['Known links:Matched', 'Pull request lookup:Matched', 'Title:Info', 'Earlier reviews:Info'])
  })

  it('reads the same link shape on the configured Enterprise URL and names the setting', () => {
    const r = read(`${FAKE_ENTERPRISE_URL}/platform/ledger-service/pull/88`)
    expect(r).toMatchObject({
      status: 'Resolved',
      source: 'Pattern',
      enterprise: true,
      hostUrl: FAKE_ENTERPRISE_URL,
      request: { host: 'GitHub', repo: 'platform/ledger-service', prNumber: 88 },
      existingRunId: null,
    })
    expect(r.title).toBeTruthy()
    expect(r.steps[0].detail).toContain('Review:CodeHosts:Hosts:github:BaseUrl')
  })

  it('reads owner/repo#N, and repo#N when one known repo has that name', () => {
    expect(read('lumen/web-portal#2284')).toMatchObject({ status: 'Resolved', source: 'Pattern', request: { repo: 'lumen/web-portal', prNumber: 2284 }, existingRunId: runIdFor(2284) })
    expect(read('payments-api#633')).toMatchObject({ status: 'Resolved', source: 'Pattern', request: { repo: 'lumen/payments-api', prNumber: 633 }, existingRunId: null, state: 'Open' })
    // a closed pull request still resolves, with a warning
    expect(read('web-portal#2270')).toMatchObject({ status: 'Resolved', state: 'Closed' })
    expect(read('web-portal#2270').problem).toMatch(/closed/)
  })

  it('answers Unresolved for a pull request number the code host does not have', () => {
    const r = read('lumen/payments-api#9001')
    // the repo and the number parsed, so they are filled even though there is nothing to start
    expect(r).toMatchObject({
      status: 'Unresolved',
      kind: 'GitHubPullRequest',
      request: null,
      repo: 'lumen/payments-api',
      prNumber: 9001,
      problem: 'GitHub has no pull request #9001 in lumen/payments-api.',
    })
    expect(stepNames('lumen/payments-api#9001')).toEqual(['Known links:Matched', 'Pull request lookup:Failed'])
  })

  it('reads a configured folder: branch against origin/master, and a title written by the model', () => {
    for (const text of ['C:\\src\\antiphon', 'c:/src/antiphon/', 'C:\\src\\antiphon\\client', 'antiphon']) {
      const r = read(text)
      expect(r).toMatchObject({
        status: 'Resolved',
        source: 'Pattern',
        kind: 'LocalFolder',
        repo: 'antiphon',
        prNumber: null,
        baseRef: 'origin/master',
        headRef: 'review-intake-textbox',
        local: { folder: 'C:\\src\\antiphon', branch: 'review-intake-textbox', compareTo: 'origin/master', ahead: 4, behind: 2, uncommittedFiles: 2 },
        titleSource: 'Ai',
        titleAi: { model: FAKE_INTAKE_MODEL },
        ai: null,
      })
      expect(r.request).toEqual({ host: 'Local', repo: 'antiphon', baseSha: 'origin/master', headSha: 'review-intake-textbox', title: r.title })
      expect(fakeIntakeUsedModel(r)).toBe(true)
    }
    const steps = read('C:\\src\\antiphon').steps
    expect(steps.map((s) => s.name)).toEqual(['Known links', 'Local folder', 'Branch', 'Title'])
    expect(steps[1].detail).toContain("server's machine")
    expect(steps[2].detail).toContain('4 commits ahead of origin/master and 2 behind')
    expect(steps[3].detail).toContain('4 commit messages')
  })

  it('answers Unresolved for a folder with nothing to review, one that is not a repo, and one that is not configured', () => {
    const onMaster = read('C:\\src\\payments-api')
    expect(onMaster).toMatchObject({
      status: 'Unresolved',
      kind: 'LocalFolder',
      request: null,
      repo: 'payments-api',
      prNumber: null,
      baseRef: 'origin/master',
      headRef: 'master',
      local: { branch: 'master', ahead: 0 },
    })
    expect(onMaster.problem).toMatch(/no change to review/)

    expect(read('C:\\src\\scratch-notes').problem).toMatch(/not a git repository/)

    const other = read('/home/mc/src/billing')
    expect(other).toMatchObject({ status: 'Unresolved', kind: 'LocalFolder', local: null, repo: null })
    expect(other.problem).toContain('not one of the configured local repos')
    expect(other.problem).toContain('antiphon (C:\\src\\antiphon)')
    expect(other.problem).toContain("server's machine")
  })

  it('sends anything else to the model: a clear winner resolves', () => {
    const r = read("Lena's webhook retry change")
    expect(r).toMatchObject({
      status: 'Resolved',
      source: 'Ai',
      request: { host: 'GitHub', repo: 'lumen/payments-api', prNumber: 604 },
      titleSource: 'PullRequest',
      existingRunId: runIdFor(604),
      ai: { model: FAKE_INTAKE_MODEL, confidence: 'High' },
    })
    expect(r.ai!.reason).toContain('Lena Novak is the author')
    expect(r.ai!.costUsd).toBeGreaterThan(0)
    expect(stepNames("Lena's webhook retry change").slice(0, 3)).toEqual(['Known links:NoMatch', 'Local folder:NoMatch', `Asked ${FAKE_INTAKE_MODEL}:Matched`])
    expect(fakeIntakeUsedModel(r)).toBe(true)
  })

  it('resolves a branch link through the model to the pull request with that head branch', () => {
    const r = read('https://github.com/lumen/payments-api/tree/asmith/refund-idempotency')
    expect(r).toMatchObject({ status: 'Resolved', source: 'Ai', request: { repo: 'lumen/payments-api', prNumber: 612 }, ai: { confidence: 'High' } })
    expect(read('https://github.com/lumen/payments-api/tree/nobody/nothing')).toMatchObject({ status: 'Unresolved', source: 'Ai', request: null })
  })

  it('answers Ambiguous on a near tie and on a bare number, with candidates that resolve by pattern', () => {
    const tie = read('the partial refunds PR')
    // every candidate is a pull request, so the kind is theirs; nothing was picked yet
    expect(tie).toMatchObject({ status: 'Ambiguous', source: 'Ai', kind: 'GitHubPullRequest', request: null, repo: null, prNumber: null })
    expect(tie.candidates.map((c) => c.text).sort()).toEqual(['lumen/payments-api#612', 'lumen/payments-api#618'])

    const bare = read('77')
    expect(bare.status).toBe('Ambiguous')
    expect(bare.candidates).toHaveLength(3)
    for (const candidate of [...tie.candidates, ...bare.candidates]) {
      expect(read(candidate.text)).toMatchObject({ status: 'Resolved', source: 'Pattern' })
    }

    // a number only one recent run has is not ambiguous
    expect(read('#612')).toMatchObject({ status: 'Resolved', source: 'Ai', request: { repo: 'lumen/payments-api', prNumber: 612 }, ai: { confidence: 'Medium' } })
  })

  it('answers Unresolved for a link on an unknown host and for words that match nothing', () => {
    const link = read('https://gitlab.com/lumen/payments-api/-/merge_requests/41')
    expect(link).toMatchObject({ status: 'Unresolved', source: 'Ai', kind: 'Unknown', request: null, repo: null, prNumber: null, candidates: [] })
    expect(link.problem).toContain('gitlab.com')

    const words = read('something about quarterly planning')
    expect(words).toMatchObject({ status: 'Unresolved', source: 'Ai', kind: 'Unknown' })
    expect(words.problem).toBeTruthy()
  })
})

describe('fake review API resolveIntake', () => {
  it('rejects empty text with a 422 on `text`, and answers through the resolver otherwise', async () => {
    const api = createFakeReviewApi({ now: () => NOW, latencyMs: 0 })
    try {
      const refused = await api.resolveIntake('   ').catch((e: unknown) => e)
      expect(refused).toBeInstanceOf(ApiError)
      expect(refused).toMatchObject({ status: 422, body: { errors: { text: [expect.any(String)] } } })
      await expect(api.resolveIntake('payments-api#612')).resolves.toMatchObject({ status: 'Resolved', request: { repo: 'lumen/payments-api', prNumber: 612 } })
    } finally {
      api.dispose()
    }
  })
})

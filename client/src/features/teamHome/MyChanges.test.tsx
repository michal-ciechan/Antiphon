import { describe, expect, it } from 'vitest'
import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { server } from '../../test/mocks/server'
import { renderWithProviders } from '../../test/utils'
import type { ChangeFixDto, MyChangeDto, RunChangeDto } from '../../api/changes'
import { ChangeLinksLine } from './ChangeLinksLine'
import { MyChangesPane } from './MyChangesPane'
import { RunChangePanel } from './RunChangePanel'
import { fixSummary, stageLabel, waitingOnMeta } from './changeVisuals'

const NOW = Date.parse('2026-12-12T12:00:00Z')

function change(overrides: Partial<MyChangeDto> = {}): MyChangeDto {
  return {
    repo: 'acme/widgets', prNumber: 42, title: 'Flush before release', url: 'https://github.com/acme/widgets/pull/42', runId: 'r1',
    stage: 'AwaitingFixes', status: 'AwaitingFixes', waitingOn: 'me', waitingOnDetail: '2 open finding(s)', openFindings: 2, openBlockers: 1,
    failedChecks: ['build'], pendingChecks: 0, authored: false,
    builtBy: { taskId: 't1', taskTitle: 'Fix the flush', taskStatus: 'Succeeded', cardId: null, cardIdentifier: null, cardTitle: null, boardId: null, ownerLogin: 'alice', source: 'detected' },
    latestFix: null, canFix: true, updatedAt: '2026-12-12T11:00:00Z', ...overrides,
  }
}

function fix(overrides: Partial<ChangeFixDto> = {}): ChangeFixDto {
  return {
    id: 'f1', runId: 'r1', round: 2, headSha: 'abc', findingIds: ['x', 'y'], failedChecks: [], startedBy: 'alice', automatic: false,
    reason: 'Sent by alice', agentTaskId: 't2', agentTaskTitle: 'Fix review findings on acme/widgets#42', agentTaskStatus: 'Working',
    mode: 'resumed', createdAt: '2026-12-12T11:30:00Z', ...overrides,
  }
}

describe('GitHub #236: My changes', () => {
  it('lists a change with who it waits on, findings, failed checks and the agent that built it, and sends an agent to fix it', async () => {
    let posted: unknown = null
    server.use(
      http.get('/api/my-changes', () => HttpResponse.json({ login: 'alice', items: [change()], generatedAt: '2026-12-12T12:00:00Z' })),
      http.post('/api/review-runs/r1/fix', async ({ request }) => {
        posted = await request.json()
        return HttpResponse.json({ fix: fix(), alreadyRunning: false }, { status: 201 })
      }),
    )
    renderWithProviders(<MyChangesPane now={NOW} />)
    const row = await screen.findByTestId('my-change-row')
    expect(within(row).getByText('Flush before release')).toHaveAttribute('href', '/reviews/r1')
    expect(within(row).getByText('Waiting on me')).toBeInTheDocument()
    expect(within(row).getByText('2 open · 1 blocker')).toBeInTheDocument()
    expect(within(row).getByText('1 failed check')).toBeInTheDocument()
    expect(within(row).getByText('Fix the flush (Succeeded) · @alice')).toHaveAttribute('href', '/orchestrator?task=t1')
    await userEvent.click(within(row).getByTestId('send-to-fix-r1'))
    await waitFor(() => expect(posted).toEqual({}))
  })

  it('shows a running fix instead of offering another', async () => {
    server.use(
      http.get('/api/my-changes', () =>
        HttpResponse.json({ login: 'alice', items: [change({ waitingOn: 'agent', canFix: false, latestFix: fix() })], generatedAt: '2026-12-12T12:00:00Z' })),
    )
    renderWithProviders(<MyChangesPane now={NOW} />)
    const row = await screen.findByTestId('my-change-row')
    expect(within(row).getByText('Agent fixing')).toBeInTheDocument()
    expect(within(row).getByTestId('send-to-fix-r1')).toBeDisabled()
    expect(within(row).getByText('@alice resumed the building agent on round 2 for 2 findings · Working')).toBeInTheDocument()
  })

  it.each([
    ['an http URL', 'acme/widgets', 'http://evil.example/x', 'https://github.com/acme/widgets/pull/42'],
    ['another repo', 'acme/widgets', 'https://github.com/evil/widgets/pull/42', 'https://github.com/acme/widgets/pull/42'],
    ['a javascript: URL with no owner to fall back to', 'widgets', 'javascript:alert(1)', null],
  ])('CARD-2537 D-5: a change with no run never links its title to %s', async (_name, repo, url, expected) => {
    server.use(
      http.get('/api/my-changes', () =>
        HttpResponse.json({ login: 'alice', items: [change({ repo, url, runId: null })], generatedAt: '2026-12-12T12:00:00Z' })),
    )
    renderWithProviders(<MyChangesPane now={NOW} />)
    const row = await screen.findByTestId('my-change-row')
    const title = within(row).getByText('Flush before release')
    if (expected) expect(title).toHaveAttribute('href', expected)
    else expect(title.closest('a')).toBeNull()
  })

  it('says so when there are no changes', async () => {
    renderWithProviders(<MyChangesPane now={NOW} />)
    expect(await screen.findByText(/No open changes/)).toBeInTheDocument()
  })
})

describe('GitHub #236: a run’s change', () => {
  it('shows who built the change and the fixes sent, with the rule’s reason, and why a fix cannot start', async () => {
    const data: RunChangeDto = {
      runId: 'r1', repo: 'acme/widgets', prNumber: 42, headRef: 'antiphon/t1',
      builtBy: { taskId: 't1', taskTitle: 'Fix the flush', taskStatus: 'Succeeded', cardId: 'c1', cardIdentifier: 'CARD-7', cardTitle: 'Flush', boardId: 'b1', ownerLogin: 'alice', source: 'opened' },
      fixes: [fix({ automatic: true, startedBy: 'auto-fix', reason: 'Repo rule Review:Polling:Repos[acme/widgets].AutoFix: 1 new Blocker finding(s) in round 2' })],
      openFindings: 2, canFix: false, cannotFixReason: 'A fix is already running (Fix review findings on acme/widgets#42).',
    }
    server.use(http.get('/api/review-runs/r1/change', () => HttpResponse.json(data)))
    renderWithProviders(<RunChangePanel runId="r1" now={NOW} />)
    const panel = await screen.findByTestId('run-change-panel')
    expect(within(panel).getByText('Fix the flush (Succeeded) · CARD-7 · @alice')).toHaveAttribute('href', '/thread/c1')
    expect(within(panel).getByText('Auto-fix resumed the building agent on round 2 for 2 findings · Working')).toBeInTheDocument()
    expect(within(panel).getByText('rule').closest('[title]')).toHaveAttribute('title', expect.stringContaining('AutoFix: 1 new Blocker'))
    expect(within(panel).getByTestId('send-to-fix-r1')).toBeDisabled()
  })

  it('stays hidden for a run that is not a pull request', async () => {
    renderWithProviders(<RunChangePanel runId="r9" now={NOW} />)
    await waitFor(() => expect(screen.queryByTestId('run-change-panel')).toBeNull())
  })
})

describe('GitHub #236: PR links on a task or card', () => {
  it('lists the PR with its review stage, linked to the run', async () => {
    server.use(
      http.get('/api/changes/links', ({ request }) => {
        expect(new URL(request.url).searchParams.get('taskId')).toBe('t1')
        return HttpResponse.json([{ repo: 'acme/widgets', prNumber: 42, url: 'https://github.com/acme/widgets/pull/42', headRef: 'antiphon/t1',
          runId: 'r1', stage: 'AwaitingFixes', status: 'AwaitingFixes', taskId: 't1', cardId: null, ownerLogin: 'alice', source: 'detected' }])
      }),
    )
    renderWithProviders(<ChangeLinksLine taskId="t1" />)
    const line = await screen.findByTestId('change-links')
    expect(within(line).getByText('acme/widgets#42')).toHaveAttribute('href', 'https://github.com/acme/widgets/pull/42')
    expect(within(line).getByText('review: Awaiting fixes').closest('a')).toHaveAttribute('href', '/reviews/r1')
  })
})

describe('GitHub #236: change visuals', () => {
  it('labels who a change waits on and summarises a fix', () => {
    expect(waitingOnMeta('ci').label).toBe('Waiting on CI')
    expect(waitingOnMeta('unknown').label).toBe('unknown')
    expect(stageLabel('AwaitingFixes')).toBe('Awaiting fixes')
    expect(stageLabel('HumanGate')).toBe('Human gate')
    expect(fixSummary(fix({ mode: 'fresh', findingIds: [], failedChecks: ['build', 'lint'], agentTaskStatus: null }))).toBe(
      '@alice started a new agent on round 2 for checks build, lint')
  })
})

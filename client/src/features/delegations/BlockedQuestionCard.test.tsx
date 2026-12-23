import { HttpResponse, http } from 'msw'
import { describe, expect, it, vi } from 'vitest'
import type { AgentTaskDetailDto, AgentTaskSummaryDto, BlockedContextDto } from '../../api/agentTasks'
import { renderWithProviders, screen, userEvent, waitFor } from '../../test/utils'
import { server } from '../../test/mocks/server'
import { BlockedQuestionCard } from './BlockedQuestionCard'
import { TaskDrawer } from './TaskDrawer'

vi.mock('@mantine/notifications', () => ({ notifications: { show: vi.fn() } }))

const TASK_ID = '77777777-7777-7777-7777-777777777777'

function blocked(overrides: Partial<BlockedContextDto> = {}): BlockedContextDto {
  return {
    kind: 'Question',
    round: 1,
    blockedAt: '2026-08-07T14:02:00Z',
    question: 'Should I accept negative inputs?',
    context: 'Added Fizz(int).',
    priorRounds: [],
    progress: {
      branch: 'task/77777777',
      commits: ['abc1234 pin the parser'],
      changedFiles: 2,
      untrackedFiles: 0,
      lastCheckDigest: 'still working',
      lastCheckAt: '2026-08-07T13:50:00Z',
      unavailable: null,
    },
    canAnswer: true,
    cannotAnswerReason: null,
    mergeTaskId: null,
    ...overrides,
  }
}

function detail(blockedOverrides: Partial<BlockedContextDto> = {}): AgentTaskDetailDto {
  const summary: AgentTaskSummaryDto = {
    id: TASK_ID,
    rootTaskId: TASK_ID,
    parentTaskId: null,
    depth: 0,
    title: 'Find out why the suite hangs',
    kind: 'Worker',
    role: 'Debug',
    agentKind: 'ClaudeCode',
    modelLevel: 'High',
    escalatedFrom: null,
    status: 'Blocked',
    workspace: 'Worktree',
    workingDirectory: 'C:/src/antiphon',
    repoPath: 'C:/src/antiphon',
    scope: null,
    agentId: 'agent-9',
    agentName: 'task-77777777',
    agentSessionId: 'session-9',
    attempt: 1,
    createdAt: '2026-08-07T10:00:00Z',
    dispatchedAt: '2026-08-07T10:00:00Z',
    completedAt: null,
    recoveredAt: null,
    tokensIn: 12_000,
    cacheReadTokens: 0,
    cacheCreationTokens: 0,
    tokensOut: 800,
    costUsd: 1.37,
    costPricingVersion: 2,
    subtreeCostUsd: 1.37,
    worktreePath: 'C:/wt',
    worktreeBranch: 'task/77777777',
    childCount: 0,
    expectedDurationMinutes: 10,
    nextCheckAt: null,
    checkCount: 1,
  }
  return {
    summary,
    goal: 'Work out why Antiphon.Tests hangs on CI.',
    result: 'Added Fizz(int).\n\nShould I accept negative inputs?',
    resultFilePath: null,
    failureReason: null,
    mergeTargetRef: null,
    events: [],
    blocked: blocked(blockedOverrides),
  }
}

describe('BlockedQuestionCard', () => {
  it('C1081_drawer', async () => {
    server.use(
      http.get('/api/changes/links', () => HttpResponse.json([])),
      http.get('/api/model-availability', () => HttpResponse.json({ available: [] })),
    )
    for (const variant of ['full', 'compact'] as const) {
      const renderBlock = async (task: AgentTaskDetailDto) => {
        if (variant === 'compact') return renderWithProviders(<BlockedQuestionCard detail={task} variant="compact" />)
        server.use(http.get(`/api/agent-tasks/${TASK_ID}`, () => HttpResponse.json(task)))
        const drawer = renderWithProviders(<TaskDrawer taskId={TASK_ID} onClose={() => {}} />)
        await screen.findByRole('button', { name: 'Escalate' })
        return drawer
      }
      for (const [kind, reason, canAnswer] of [
        ['ReportCompleted', 'settlement blocked', false],
        ['RunnerSync', 'runner_sync_lease_busy', false],
        ['RunnerSync', 'runner_sync_dirty', true],
      ] as const) {
        const task = detail({
          kind: kind as BlockedContextDto['kind'],
          question: 'Report completed · ' + reason,
          context: 'Check the owned branch before recovery.',
          canAnswer,
          cannotAnswerReason: canAnswer ? null : 'Inspect settlement.',
          canContinue: false,
        })
        task.result = 'Retained result 1081'
        const view = await renderBlock(task)
        expect.soft(screen.queryAllByRole('button', { name: 'Retry' }), reason + ' Retry').toHaveLength(0)
        expect(screen.queryByRole('button', { name: /Continue/ })).toBeNull()
        expect(screen.getByTestId('blocked-question')).toHaveTextContent(reason)
        if (variant === 'compact') await userEvent.click(screen.getByText('So far'))
        expect(screen.getByText('Retained result 1081')).toBeInTheDocument()
        expect(screen.getByText(/Check the owned branch/)).toBeInTheDocument()
        if (canAnswer) {
          expect(screen.getByRole('button', { name: 'Request fresh report' })).toBeInTheDocument()
          expect(screen.getByRole('textbox', { name: 'Request fresh report' })).toBeInTheDocument()
        } else {
          expect(screen.queryByRole('textbox')).toBeNull()
        }
        view.unmount()
      }
      const question = detail({ canContinue: true, authority: 'Choose the release' })
      const view = await renderBlock(question)
      if (variant === 'full') expect(screen.getByRole('button', { name: 'Retry' })).toBeEnabled()
      expect(screen.getByRole('textbox', { name: 'Answer the delegate' })).toBeInTheDocument()
      expect(screen.getByRole('button', { name: 'Continue with authority' })).toBeInTheDocument()
      view.unmount()
    }
  })

  it('labels committed source and unknown runner counts without calling it on disk', () => {
    const progress = { ...blocked().progress!, changedFiles: null, untrackedFiles: null }
    renderWithProviders(<BlockedQuestionCard detail={detail({ progress })} variant="full" />)
    const soFar = screen.getByTestId('blocked-so-far')
    expect(soFar).toHaveTextContent('Committed source')
    expect(soFar).toHaveTextContent('runner files unknown')
    expect(soFar).not.toHaveTextContent('On disk')
    expect(soFar).not.toHaveTextContent('0 files changed')
  })

  it('reads question, then the box, then goal, then so far', () => {
    renderWithProviders(<BlockedQuestionCard detail={detail()} variant="full" />)

    const question = screen.getByTestId('blocked-question')
    const reply = screen.getByTestId('blocked-reply')
    const goal = screen.getByTestId('blocked-goal')
    const soFar = screen.getByTestId('blocked-so-far')
    expect(question.compareDocumentPosition(reply) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
    expect(reply.compareDocumentPosition(goal) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
    expect(goal.compareDocumentPosition(soFar) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
    expect(question).toHaveTextContent('Should I accept negative inputs?')
    expect(soFar).toHaveTextContent('Before it asked')
    expect(soFar).toHaveTextContent('On disk')
  })

  it('keeps the draft when the round changes', async () => {
    const first = detail()
    const { rerender } = renderWithProviders(<BlockedQuestionCard detail={first} variant="full" />)

    const box = screen.getByRole('textbox', { name: 'Answer the delegate' })
    await userEvent.type(box, 'yes, accept negatives')

    rerender(
      <BlockedQuestionCard
        detail={detail({ round: 2, question: 'A different question now?' })}
        variant="full"
      />,
    )

    expect(box).toHaveValue('yes, accept negatives')
    expect(screen.getByText(/The question changed since you started/)).toBeInTheDocument()
  })

  it('sends on Ctrl+Enter', async () => {
    const bodies: unknown[] = []
    server.use(
      http.post(`/api/agent-tasks/${TASK_ID}/reply`, async ({ request }) => {
        bodies.push(await request.json())
        return HttpResponse.json({ id: TASK_ID, status: 'Working' })
      }),
    )
    renderWithProviders(<BlockedQuestionCard detail={detail()} variant="full" />)

    const box = screen.getByRole('textbox', { name: 'Answer the delegate' })
    await userEvent.type(box, 'yes')
    await userEvent.keyboard('{Control>}{Enter}{/Control}')

    await waitFor(() =>
      expect(bodies).toEqual([{ message: 'yes', origin: 'Web', round: 1 }]),
    )
  })

  it('labels a merge conflict as an instruction, not an answer', () => {
    renderWithProviders(
      <BlockedQuestionCard
        detail={detail({
          kind: 'MergeConflict',
          question: 'Rebase onto master conflicted in 2 file(s).',
          context: null,
          mergeTaskId: '88888888-8888-8888-8888-888888888888',
          progress: null,
        })}
        variant="full"
      />,
    )

    expect(screen.getByRole('button', { name: 'Tell the delegate' })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: /Merge task 88888888/ })).toBeInTheDocument()
  })

  it('renders the authority quote and posts to /continue', async () => {
    const bodies: unknown[] = []
    server.use(
      http.post(`/api/agent-tasks/${TASK_ID}/continue`, async ({ request }) => {
        bodies.push(await request.json())
        return HttpResponse.json({ id: TASK_ID, status: 'Working' })
      }),
    )
    renderWithProviders(
      <BlockedQuestionCard
        detail={detail({
          authority: 'start the remaining Coesite downloader epics one after another',
          canContinue: true,
        })}
        variant="full"
      />,
    )

    expect(screen.getByTestId('blocked-continue')).toHaveTextContent(
      'start the remaining Coesite downloader epics one after another',
    )
    await userEvent.click(screen.getByRole('button', { name: 'Continue with authority' }))
    await waitFor(() => expect(bodies).toEqual([{ origin: 'Web' }]))
  })

  it('replaces the box with the ceiling reason for a cost block', () => {
    renderWithProviders(
      <BlockedQuestionCard
        detail={detail({
          kind: 'CostCeiling',
          question: 'Run cost ceiling reached ($5.00).',
          canAnswer: false,
          cannotAnswerReason: 'Run cost ceiling reached ($5.00).',
          context: null,
          progress: null,
        })}
        variant="full"
      />,
    )

    expect(screen.queryByRole('textbox', { name: 'Answer the delegate' })).not.toBeInTheDocument()
    expect(screen.getByText(/Delegation:MaxCostUsdPerRoot/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Cancel' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Escalate' })).toBeInTheDocument()
  })
})

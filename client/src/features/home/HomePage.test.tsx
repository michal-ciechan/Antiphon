import { HttpResponse, http } from 'msw'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import type { AgentTaskSummaryDto } from '../../api/agentTasks'
import { agentTaskEnvelope } from '../../test/agentTaskEnvelope'
import { renderWithProviders, screen, userEvent, waitFor, within } from '../../test/utils'
import { server } from '../../test/mocks/server'
import { HomePage } from './HomePage'

vi.mock('@mantine/notifications', () => ({ notifications: { show: vi.fn() } }))

// The heavy panes are integration-tested on their own; here they only need to prove they were
// composed with the right identity.
vi.mock('../agents/FilesReviewPanel', () => ({
  FilesReviewPanel: ({ agentId }: { agentId: string }) => (
    <div data-testid="files-panel">{agentId}</div>
  ),
}))
vi.mock('../agents/SessionTranscriptPanel', () => ({
  SessionTranscriptPanel: ({ sessionId }: { sessionId: string }) => (
    <div data-testid="chat-panel">{sessionId}</div>
  ),
}))

function agent(overrides: Record<string, unknown>) {
  return {
    id: 'a1',
    name: 'axc',
    slug: 'axc',
    workingDirectory: 'C:\\src\\antiphon',
    details: '',
    defaultWorkflowTemplateId: null,
    defaultWorkflowTemplateName: null,
    assignmentPolicy: 'AutoPick',
    status: 'Idle',
    persistentSessionId: null,
    currentCardId: null,
    boardId: null,
    boardName: null,
    queueLength: 0,
    createdAt: '2026-08-08T00:00:00Z',
    updatedAt: '2026-08-08T00:00:00Z',
    liveSession: null,
    alwaysOn: false,
    remoteControlEnabled: false,
    supervision: null,
    systemPromptAppend: null,
    modelLevel: 'High',
    working: false,
    ...overrides,
  }
}

function task(overrides: Record<string, unknown>) {
  return {
    id: '11111111-0000-0000-0000-000000000001',
    rootTaskId: '11111111-0000-0000-0000-000000000001',
    parentTaskId: null,
    depth: 0,
    title: 'tighten the deploy doc',
    kind: 'Worker',
    role: 'Docs',
    modelLevel: 'Medium',
    escalatedFrom: null,
    status: 'Working',
    workspace: 'Shared',
    workingDirectory: 'C:\\src\\antiphon',
    repoPath: null,
    worktreePath: null,
    worktreeBranch: null,
    scope: null,
    agentId: null,
    agentName: 'pool-1',
    agentSessionId: null,
    attempt: 1,
    createdAt: '2026-08-08T10:00:00Z',
    dispatchedAt: '2026-08-08T10:00:05Z',
    completedAt: null,
    tokensIn: 0,
    cacheReadTokens: 0,
    cacheCreationTokens: 0,
    tokensOut: 0,
    costUsd: 0.42,
    costPricingVersion: 2,
    subtreeCostUsd: 0.42,
    childCount: 0,
    expectedDurationMinutes: 10,
    nextCheckAt: null,
    checkCount: 0,
    ...overrides,
  }
}

function attentionItem(overrides: Record<string, unknown> = {}) {
  return {
    kind: 'BlockedQuestion',
    severity: 'Critical',
    taskId: 't1',
    sessionId: null,
    agentId: null,
    messageId: null,
    title: 'Which branch?',
    headline: 'Blocked — waiting on a human answer.',
    evidence: '',
    sinceUtc: '2026-08-17T09:00:00Z',
    subtreeCostUsd: null,
    actions: ['Reply'],
    ...overrides,
  }
}

function homeTask(overrides: Record<string, unknown> = {}) {
  return {
    key: 'task:11111111-0000-0000-0000-000000000001',
    source: 'Delegation',
    id: '11111111-0000-0000-0000-000000000001',
    identifier: '11111111',
    title: 'tighten the deploy doc',
    group: 'Running',
    state: 'Working',
    humanReason: null,
    stage: 'Docs',
    workflowRunStatus: null,
    importance: null, effectiveUrgency: null, quadrant: null, rank: null, urgentSince: null,
    boardId: null,
    worker: null,
    ownerAgentId: null,
    agentKind: 'ClaudeCode',
    modelLevel: 'Medium',
    escalatedFrom: null,
    role: 'Docs',
    costUsd: 0.42,
    agentId: null,
    agentName: 'pool-1',
    agentSessionId: null,
    readAt: null,
    deliverablePath: null,
    deliverableRef: null,
    workingDirectory: 'C:\\src\\antiphon',
    repoPath: null,
    worktreePath: null,
    createdAt: '2026-08-08T10:00:00Z',
    startedAt: '2026-08-08T10:00:05Z',
    updatedAt: '2026-08-08T10:00:00Z',
    completedAt: null,
    ...overrides,
  }
}

function seed({
  agents = [agent({})],
  tasks = [] as unknown[],
  homeTasks = [] as unknown[],
  gitInfos = {} as Record<string, unknown>,
  worktrees = {} as Record<string, unknown>,
  attention = [] as unknown[],
} = {}) {
  server.use(
    http.get('/api/agents', () => HttpResponse.json(agents)),
    http.get('/api/agent-tasks', () => HttpResponse.json(agentTaskEnvelope(tasks as AgentTaskSummaryDto[]))),
    http.get('/api/agent-tasks/pipeline', () =>
      HttpResponse.json({
        asOf: '2026-08-17T10:00:00Z',
        recommendationsAreAdvisory: true,
        maxConcurrentTasks: 6,
        inFlightAgainstCap: 0,
        stages: [],
      }),
    ),
    http.get('/api/home/tasks', () =>
      HttpResponse.json({ generatedAt: '2026-08-17T10:00:00Z', items: homeTasks }),
    ),
    // The mobile branch's away band asks for boards; desktop never does.
    http.get('/api/boards', () => HttpResponse.json([])),
    http.get('/api/attention', () =>
      HttpResponse.json({
        generatedAt: '2026-08-17T10:00:00Z',
        runnerConsulted: true,
        items: attention,
      }),
    ),
    // Directories not seeded read as plain non-git folders — grouping degrades gracefully.
    http.get('/api/filesystem/workspaces', ({ request }) => {
      const paths = new URL(request.url).searchParams.getAll('path')
      return HttpResponse.json(
        paths.map(
          (p) =>
            gitInfos[p] ?? {
              path: p,
              isGitRepository: false,
              repoRoot: null,
              branch: null,
              isWorktree: false,
            },
        ),
      )
    }),
    http.get('/api/filesystem/worktrees', ({ request }) => {
      const p = new URL(request.url).searchParams.get('path') ?? ''
      return HttpResponse.json(
        worktrees[p] ?? { path: p, isGitRepository: false, repoRoot: null, worktrees: [] },
      )
    }),
  )
}

beforeEach(() => {
  window.localStorage.clear()
})

describe('HomePage', () => {
  it('requests git workspace information once, after agents and tasks provide the full directory union', async () => {
    let requests = 0
    let requestedPaths: string[] = []
    seed({
      agents: [agent({ workingDirectory: 'C:\\src\\antiphon' })],
      tasks: [
        task({
          workingDirectory: 'C:\\wt\\card-216',
          repoPath: 'C:\\src\\antiphon',
        }),
      ],
    })
    server.use(
      http.get('/api/filesystem/workspaces', ({ request }) => {
        requests += 1
        requestedPaths = new URL(request.url).searchParams.getAll('path').sort()
        return HttpResponse.json(
          requestedPaths.map((path) => ({
            path,
            isGitRepository: false,
            repoRoot: null,
            branch: null,
            isWorktree: false,
          })),
        )
      }),
    )

    renderWithProviders(<HomePage />)

    await waitFor(() => expect(requests).toBe(1))
    expect(requestedPaths).toEqual(['C:\\src\\antiphon', 'C:\\wt\\card-216'])
  })

  it('the job list has only this project’s items — worktree tasks match via their repo', async () => {
    seed({
      agents: [agent({})],
      tasks: [
        task({}),
        task({
          id: '11111111-0000-0000-0000-000000000002',
          title: 'merge-back from a worktree',
          status: 'Succeeded',
          workspace: 'Worktree',
          workingDirectory: 'C:\\wt\\task-abc',
          repoPath: 'C:\\src\\antiphon',
          completedAt: '2026-08-08T11:00:00Z',
        }),
        task({
          id: '11111111-0000-0000-0000-000000000003',
          title: 'other project task',
          workingDirectory: 'C:\\src\\am-service',
        }),
      ],
      homeTasks: [
        homeTask({}),
        homeTask({
          key: 'task:11111111-0000-0000-0000-000000000002',
          id: '11111111-0000-0000-0000-000000000002',
          identifier: '11111111',
          title: 'merge-back from a worktree',
          group: 'Done',
          state: 'Succeeded',
          workingDirectory: 'C:\\wt\\task-abc',
          repoPath: 'C:\\src\\antiphon',
          completedAt: '2026-08-08T11:00:00Z',
        }),
        homeTask({
          key: 'task:11111111-0000-0000-0000-000000000003',
          id: '11111111-0000-0000-0000-000000000003',
          identifier: '11111111',
          title: 'other project task',
          workingDirectory: 'C:\\src\\am-service',
        }),
      ],
    })
    renderWithProviders(<HomePage />)

    // The other-project directory appears in the switcher, but its tasks stay out of this rail.
    await waitFor(() => expect(screen.getByTestId('project-switcher')).toHaveTextContent('antiphon'))

    const rail = screen.getByTestId('home-rail')
    expect(await within(rail).findByText('tighten the deploy doc')).toBeInTheDocument()
    expect(within(rail).getByText('merge-back from a worktree')).toBeInTheDocument()
    expect(within(rail).queryByText('other project task')).not.toBeInTheDocument()
  })

  it('with no agents anywhere it still offers the two ways to start', async () => {
    seed({ agents: [] })
    renderWithProviders(<HomePage />)

    expect(await screen.findByText('Nothing running.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Delegate work' })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Manage agents' })).toHaveAttribute('href', '/agents')
  })

  it('a worktree agent folds under its repo and the workspace switcher shows its branch', async () => {
    seed({
      agents: [
        agent({ id: 'a1', name: 'axc' }),
        agent({ id: 'wt-agent', name: 'card-runner', workingDirectory: 'C:\\wt\\card-1' }),
      ],
      gitInfos: {
        'C:\\src\\antiphon': {
          path: 'C:\\src\\antiphon',
          isGitRepository: true,
          repoRoot: 'C:\\src\\antiphon',
          branch: 'master',
          isWorktree: false,
        },
        'C:\\wt\\card-1': {
          path: 'C:\\wt\\card-1',
          isGitRepository: true,
          repoRoot: 'C:\\src\\antiphon',
          branch: 'feat/card-1',
          isWorktree: true,
        },
      },
    })
    renderWithProviders(<HomePage />)

    // One project, not two — the worktree directory folded into the repo it belongs to.
    await waitFor(() => expect(screen.getByTestId('workspace-switcher')).toBeInTheDocument())
    await waitFor(() => expect(screen.getByTestId('workspace-switcher')).toHaveTextContent('2 dirs'))
    expect(screen.getByTestId('project-switcher')).toHaveTextContent('antiphon')

    await userEvent.click(screen.getByTestId('workspace-switcher'))
    await userEvent.click(await screen.findByText('card-1'))
    expect(await screen.findByText('C:\\wt\\card-1')).toBeInTheDocument()
    expect(screen.getByTestId('workspace-switcher')).toHaveTextContent('feat/card-1')
  })

  it('a git worktree nobody works in is still switchable', async () => {
    seed({
      agents: [agent({})],
      gitInfos: {
        'C:\\src\\antiphon': {
          path: 'C:\\src\\antiphon',
          isGitRepository: true,
          repoRoot: 'C:\\src\\antiphon',
          branch: 'master',
          isWorktree: false,
        },
      },
      worktrees: {
        'C:\\src\\antiphon': {
          path: 'C:\\src\\antiphon',
          isGitRepository: true,
          repoRoot: 'C:\\src\\antiphon',
          worktrees: [
            { path: 'C:\\src\\antiphon', branch: 'master', isMain: true, isLocked: false, isDetached: false },
            { path: 'C:\\wt\\spare', branch: 'feat/spare', isMain: false, isLocked: false, isDetached: false },
          ],
        },
      },
    })
    renderWithProviders(<HomePage />)

    await waitFor(() => expect(screen.getByTestId('workspace-switcher')).toBeInTheDocument())
    await userEvent.click(screen.getByTestId('workspace-switcher'))
    await userEvent.click(await screen.findByText('spare'))

    await waitFor(() => expect(screen.getByTestId('workspace-switcher')).toHaveTextContent('feat/spare'))
  })

  it('carries glance badges to /attention when something is stuck', async () => {
    seed({
      attention: [
        attentionItem({}),
        attentionItem({ kind: 'DeadSession', severity: 'Error', taskId: 't2', title: 'Ship it' }),
      ],
    })
    renderWithProviders(<HomePage />)

    const glance = await screen.findByTestId('attention-glance')
    expect(glance).toHaveAttribute('href', '/attention')
    expect(glance).toHaveTextContent('Blocked 1')
    expect(glance).toHaveTextContent('Broken 1')
    expect(glance).not.toHaveTextContent('Review')
    expect(screen.queryByText(/Needs attention/)).not.toBeInTheDocument()
  })

  it('unread badge consumes envelope items', async () => {
    seed({
      agents: [agent({})],
      tasks: [
        task({
          status: 'Succeeded',
          role: 'Code',
          completedAt: new Date().toISOString(),
          readAt: null,
          title: 'just finished',
        }),
      ],
    })
    renderWithProviders(<HomePage />)
    expect(await screen.findByRole('button', { name: 'To read (1)' })).toBeInTheDocument()
  })

  it('shows no attention glance on a quiet fleet, and counts settled failures as quiet', async () => {
    // A permanent "0" chip is a control nobody sees after a week; the glance only means something if
    // its PRESENCE does. Failures are 24h context, not something anybody has to act on.
    seed({
      attention: [
        attentionItem({ kind: 'RecentFailure', severity: 'Warning', taskId: 't3', title: 'Died' }),
      ],
    })
    renderWithProviders(<HomePage />)

    await waitFor(() => expect(screen.getByTestId('project-switcher')).toBeInTheDocument())
    expect(screen.queryByTestId('attention-glance')).not.toBeInTheDocument()
  })

  it('below 48em the home surface is the three bands, not the desktop page squeezed narrow', async () => {
    const original = window.matchMedia
    window.matchMedia = vi.fn().mockImplementation((query: string) => ({
      matches: query === '(max-width: 48em)',
      media: query,
      onchange: null,
      addListener: vi.fn(),
      removeListener: vi.fn(),
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
      dispatchEvent: vi.fn(),
    }))
    try {
      seed({ tasks: [task({})] })
      renderWithProviders(<HomePage />)

      expect(await screen.findByTestId('mobile-home')).toBeInTheDocument()
      expect(screen.queryByTestId('project-switcher')).not.toBeInTheDocument()
    } finally {
      window.matchMedia = original
    }
  })

  it('remembers the chosen project across mounts', async () => {
    seed({
      agents: [
        agent({ id: 'a1', workingDirectory: 'C:\\src\\antiphon' }),
        agent({ id: 'a2', name: 'gateway', workingDirectory: 'C:\\src\\am-service' }),
      ],
    })
    const first = renderWithProviders(<HomePage />)
    // am-service sorts first, so it is the default.
    await waitFor(() =>
      expect(screen.getByTestId('project-switcher')).toHaveTextContent('am-service'),
    )
    await userEvent.click(screen.getByTestId('project-switcher'))
    await userEvent.click(await screen.findByText('antiphon'))
    await waitFor(() =>
      expect(screen.getByTestId('project-switcher')).toHaveTextContent('antiphon'),
    )
    first.unmount()

    seed({
      agents: [
        agent({ id: 'a1', workingDirectory: 'C:\\src\\antiphon' }),
        agent({ id: 'a2', name: 'gateway', workingDirectory: 'C:\\src\\am-service' }),
      ],
    })
    renderWithProviders(<HomePage />)
    await waitFor(() =>
      expect(screen.getByTestId('project-switcher')).toHaveTextContent('antiphon'),
    )
  })
})

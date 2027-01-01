import { HttpResponse, http } from 'msw'
import { fireEvent } from '@testing-library/react'
import { beforeAll, describe, expect, it, vi } from 'vitest'
import type { ProjectDto, UpdateProjectRequest } from '../../api/projects'
import type { ProjectReadinessDto } from '../../api/projectSetup'
import { renderWithProviders, screen, userEvent, waitFor, within } from '../../test/utils'
import { server } from '../../test/mocks/server'
import { ProjectConfig } from './ProjectConfig'

beforeAll(() => { Element.prototype.scrollIntoView = vi.fn() })

const notificationMock = vi.hoisted(() => ({ show: vi.fn() }))

vi.mock('@mantine/notifications', () => ({
  notifications: notificationMock,
}))

const project: ProjectDto = {
  id: 'project-1',
  name: 'Antiphon',
  gitRepositoryUrl: 'https://example.test/repo.git',
  baseBranch: 'master',
  constitutionPath: 'AGENTS.md;CLAUDE.md;README.md',
  gitHubIntegrationEnabled: false,
  notificationsEnabled: false,
  createdAt: '2026-08-20T12:00:00Z',
  updatedAt: '2026-08-20T12:00:00Z',
  defaultLaunchEnv: { ANTHROPIC_BASE_URL: 'http://proxy:8080' },
}

const emptyReadiness: ProjectReadinessDto = {
  projectId: 'project-1',
  canDispatch: false,
  checks: [
    {
      key: 'directory',
      level: 'Required',
      status: 'Missing',
      summary: 'No local directory is set on this project.',
      detail: null,
      fix: { label: 'Edit project', route: '/settings?tab=projects' },
    },
  ],
}

describe('ProjectConfig default launch environment', () => {
  // Provisional budget (CARD-1690): 2x the loaded p95 5.7 s x 1.5 full-suite factor.
  it('renders stored env and submits the parsed dict on save', async () => {
    let submitted: UpdateProjectRequest | null = null
    server.use(
      http.get('/api/projects', () => HttpResponse.json([project])),
      http.get('/api/boards', () => HttpResponse.json([])),
      http.get('/api/github/repos', () => HttpResponse.json([])),
      http.get('/api/projects/readiness', () => HttpResponse.json([emptyReadiness])),
      http.get('/api/projects/:id/api-keys', () => HttpResponse.json([])),
      http.put('/api/projects/:id', async ({ request }) => {
        submitted = (await request.json()) as UpdateProjectRequest
        return HttpResponse.json({ ...project, defaultLaunchEnv: submitted.defaultLaunchEnv })
      }),
    )

    renderWithProviders(<ProjectConfig />)

    await userEvent.click(await screen.findByRole('button', { name: 'Edit project' }))
    const environment = await screen.findByLabelText('Default launch environment (KEY=value per line)')
    expect(environment).toHaveValue('ANTHROPIC_BASE_URL=http://proxy:8080')
    expect(screen.getByRole('textbox', { name: 'Repository visibility' })).toHaveValue('Unknown')
    expect(screen.getByText(/inherited by every agent and pool delegate/i)).toBeInTheDocument()

    fireEvent.change(environment, {
      target: { value: 'ANTHROPIC_BASE_URL=http://proxy:9090\nANTHROPIC_API_KEY={{key:proxy-key}}\nMALFORMED' },
    })
    await userEvent.click(screen.getByRole('button', { name: 'Save Changes' }))

    await waitFor(() => expect(submitted).not.toBeNull())
    expect(submitted).not.toHaveProperty('repositoryVisibility')
    expect(submitted!.defaultLaunchEnv).toEqual({
      ANTHROPIC_BASE_URL: 'http://proxy:9090',
      ANTHROPIC_API_KEY: '{{key:proxy-key}}',
    })
    expect(notificationMock.show).toHaveBeenCalledWith(expect.objectContaining({
      color: 'yellow',
      message: expect.stringContaining('Line 3 was ignored because it is not KEY=value.'),
    }))
  }, 18_000)
})

it('submits configured visibility only when the operator changes the repository select', async () => {
  const put = vi.fn()
  server.use(http.get('/api/projects', () => HttpResponse.json([{ ...project, repositoryVisibility: 'Private' }])),
    http.get('/api/boards', () => HttpResponse.json([])), http.get('/api/github/repos', () => HttpResponse.json([])),
    http.get('/api/projects/readiness', () => HttpResponse.json([emptyReadiness])), http.get('/api/projects/:id/api-keys', () => HttpResponse.json([])),
    http.put('/api/projects/:id', async ({ request }) => { put(await request.json()); return HttpResponse.json(project) }))
  renderWithProviders(<ProjectConfig />)
  await userEvent.click(await screen.findByRole('button', { name: 'Edit project' }))
  const visibility = screen.getByRole('textbox', { name: 'Repository visibility' })
  expect(visibility).toHaveValue('Private')
  await userEvent.click(visibility)
  await userEvent.click(await screen.findByRole('option', { name: 'Public' }))
  await userEvent.click(screen.getByRole('button', { name: 'Save Changes' }))
  await waitFor(() => expect(put).toHaveBeenCalledWith(expect.objectContaining({ repositoryVisibility: 'Public' })))
})

it('submits commitOnSettle only when the operator changes the select', async () => {
  const put = vi.fn()
  const projectWithEffective = { ...project, commitOnSettle: null, effectiveCommitOnSettle: true }
  server.use(
    http.get('/api/projects', () => HttpResponse.json([projectWithEffective])),
    http.get('/api/boards', () => HttpResponse.json([])),
    http.get('/api/github/repos', () => HttpResponse.json([])),
    http.get('/api/projects/readiness', () => HttpResponse.json([emptyReadiness])),
    http.get('/api/projects/:id/api-keys', () => HttpResponse.json([])),
    http.put('/api/projects/:id', async ({ request }) => {
      put(await request.json())
      return HttpResponse.json(projectWithEffective)
    }),
  )

  renderWithProviders(<ProjectConfig />)
  await userEvent.click(await screen.findByRole('button', { name: 'Edit project' }))
  const commitSelect = screen.getByRole('textbox', { name: 'Commit on settle' })
  expect(commitSelect).toHaveValue('Inherit (on)')
  await userEvent.click(screen.getByRole('button', { name: 'Save Changes' }))
  await waitFor(() => expect(put).toHaveBeenCalled())
  expect(put).toHaveBeenCalledWith(expect.not.objectContaining({ commitOnSettle: expect.anything() }))

  put.mockClear()
  await userEvent.click(await screen.findByRole('button', { name: 'Edit project' }))
  await userEvent.click(screen.getByRole('textbox', { name: 'Commit on settle' }))
  await userEvent.click(await screen.findByRole('option', { name: 'Off' }))
  await userEvent.click(screen.getByRole('button', { name: 'Save Changes' }))
  await waitFor(() => expect(put).toHaveBeenCalledWith(expect.objectContaining({ commitOnSettle: 'Off' })))
})

it.each([
  { stored: 'Off', effective: false, global: true, shown: 'Off', inherit: 'Inherit (on)' },
  { stored: 'On', effective: true, global: false, shown: 'On', inherit: 'Inherit (off)' },
  { stored: null, effective: false, global: undefined, shown: 'Inherit (off)', inherit: 'Inherit (off)' },
  { stored: 'On', effective: true, global: undefined, shown: 'On', inherit: 'Inherit' },
] as const)(
  'labels Inherit as $inherit when the project is $stored and the global default is $global',
  async ({ stored, effective, global, shown, inherit }) => {
    server.use(
      http.get('/api/projects', () => HttpResponse.json([{
        ...project,
        commitOnSettle: stored,
        effectiveCommitOnSettle: effective,
        globalCommitOnSettle: global,
      }])),
      http.get('/api/boards', () => HttpResponse.json([])),
      http.get('/api/github/repos', () => HttpResponse.json([])),
      http.get('/api/projects/readiness', () => HttpResponse.json([emptyReadiness])),
      http.get('/api/projects/:id/api-keys', () => HttpResponse.json([])),
    )
    renderWithProviders(<ProjectConfig />)
    await userEvent.click(await screen.findByRole('button', { name: 'Edit project' }))
    const commitSelect = screen.getByRole('textbox', { name: 'Commit on settle' })
    expect(commitSelect).toHaveValue(shown)
    await userEvent.click(commitSelect)
    expect(await screen.findByRole('option', { name: inherit })).toBeInTheDocument()
  },
)

function seedWorkspaceProject(projectValue: ProjectDto, put: (body: unknown) => void) {
  server.use(
    http.get('/api/projects', () => HttpResponse.json([projectValue])),
    http.get('/api/boards', () => HttpResponse.json([])),
    http.get('/api/github/repos', () => HttpResponse.json([])),
    http.get('/api/projects/readiness', () => HttpResponse.json([emptyReadiness])),
    http.get('/api/projects/:id/api-keys', () => HttpResponse.json([])),
    http.put('/api/projects/:id', async ({ request }) => {
      put(await request.json())
      return HttpResponse.json(projectValue)
    }),
  )
}

it.each(['Shared', 'Worktree'] as const)(
  'C458 displays inherited workspace from global default %s', async (global) => {
    seedWorkspaceProject({ ...project, defaultWorkerWorkspace: null, globalDefaultWorkerWorkspace: global, effectiveWorkerWorkspace: global }, vi.fn())
    renderWithProviders(<ProjectConfig />)
    await userEvent.click(await screen.findByRole('button', { name: 'Edit project' }))
    expect(screen.getByRole('textbox', { name: 'Default worker workspace' }))
      .toHaveValue(`Inherit (server default: ${global.toLowerCase()})`)
  },
)

it.each(['Shared', 'Worktree', 'Inherit'] as const)(
  'C458 changing worker workspace submits selected value %s', async (selection) => {
    const put = vi.fn()
    const initial = selection === 'Shared' ? 'Worktree' : 'Shared'
    seedWorkspaceProject({ ...project, defaultWorkerWorkspace: initial, globalDefaultWorkerWorkspace: 'Worktree', effectiveWorkerWorkspace: initial }, put)
    renderWithProviders(<ProjectConfig />)
    await userEvent.click(await screen.findByRole('button', { name: 'Edit project' }))
    await userEvent.click(screen.getByRole('textbox', { name: 'Default worker workspace' }))
    await userEvent.click(await screen.findByRole('option', {
      name: selection === 'Inherit' ? 'Inherit (server default: worktree)' : selection,
    }))
    await userEvent.click(screen.getByRole('button', { name: 'Save Changes' }))
    await waitFor(() => expect(put).toHaveBeenCalledWith(
      expect.objectContaining({ defaultWorkerWorkspace: selection }),
    ))
  },
)

it('C458 shows the global Worktree value when the project overrides it with Shared', async () => {
  seedWorkspaceProject({ ...project, defaultWorkerWorkspace: 'Shared', globalDefaultWorkerWorkspace: 'Worktree', effectiveWorkerWorkspace: 'Shared' }, vi.fn())
  renderWithProviders(<ProjectConfig />)
  await userEvent.click(await screen.findByRole('button', { name: 'Edit project' }))
  expect(screen.getByRole('textbox', { name: 'Default worker workspace' })).toHaveValue('Shared')
  await userEvent.click(screen.getByRole('textbox', { name: 'Default worker workspace' }))
  expect(screen.getByRole('option', { name: 'Inherit (server default: worktree)' })).toBeInTheDocument()
})

it('C458 unrelated save omits worker workspace', async () => {
  const put = vi.fn()
  seedWorkspaceProject({ ...project, defaultWorkerWorkspace: 'Worktree', effectiveWorkerWorkspace: 'Worktree' }, put)
  renderWithProviders(<ProjectConfig />)
  await userEvent.click(await screen.findByRole('button', { name: 'Edit project' }))
  await userEvent.click(screen.getByRole('button', { name: 'Save Changes' }))
  await waitFor(() => expect(put).toHaveBeenCalled())
  expect(put).toHaveBeenCalledWith(expect.not.objectContaining({ defaultWorkerWorkspace: expect.anything() }))
  expect(put).toHaveBeenCalledWith(expect.objectContaining({ defaultLaunchEnv: { ANTHROPIC_BASE_URL: 'http://proxy:8080' } }))
})

describe('ProjectConfig readiness column', () => {
  it('replaces the Features badges with a readiness cell and empty-state copy', async () => {
    server.use(
      http.get('/api/projects', () => HttpResponse.json([project])),
      http.get('/api/boards', () => HttpResponse.json([])),
      http.get('/api/github/repos', () => HttpResponse.json([])),
      http.get('/api/projects/readiness', () => HttpResponse.json([emptyReadiness])),
    )

    renderWithProviders(<ProjectConfig />)

    expect(await screen.findByRole('columnheader', { name: 'Readiness' })).toBeInTheDocument()
    expect(screen.queryByRole('columnheader', { name: 'Features' })).not.toBeInTheDocument()
    expect(await screen.findByLabelText('1 thing missing')).toBeInTheDocument()
    expect(screen.queryByText('GitHub')).not.toBeInTheDocument()
    expect(screen.queryByText('Notifications')).not.toBeInTheDocument()
  })

  it('shows the empty-state copy when there are no projects', async () => {
    server.use(
      http.get('/api/projects', () => HttpResponse.json([])),
      http.get('/api/boards', () => HttpResponse.json([])),
      http.get('/api/github/repos', () => HttpResponse.json([])),
    )

    renderWithProviders(<ProjectConfig />)

    expect(
      await screen.findByText('No projects yet. Set up a project from a directory path.'),
    ).toBeInTheDocument()
  })

  it('creates the agent working directory from the readiness panel and re-evaluates', async () => {
    let directoryExists = false
    const missingReadiness: ProjectReadinessDto = {
      projectId: 'project-1',
      canDispatch: false,
      checks: [
        {
          key: 'agent-directory',
          level: 'Required',
          status: 'Missing',
          summary: "Agent 'Worker' working directory does not exist: D:/missing.",
          detail: 'Start refuses with 409 until this path exists.',
          fix: { label: 'Create directory', action: 'create-directory', route: '/agents?agent=a1' },
        },
      ],
    }
    const okReadiness: ProjectReadinessDto = {
      projectId: 'project-1',
      canDispatch: true,
      checks: [
        {
          key: 'agent-directory',
          level: 'Required',
          status: 'Ok',
          summary: "Agent 'Worker' working directory exists.",
          detail: null,
          fix: null,
        },
      ],
    }

    server.use(
      http.get('/api/projects', () => HttpResponse.json([project])),
      http.get('/api/boards', () => HttpResponse.json([])),
      http.get('/api/github/repos', () => HttpResponse.json([])),
      http.get('/api/projects/readiness', () =>
        HttpResponse.json([directoryExists ? okReadiness : missingReadiness]),
      ),
      http.post('/api/agents/a1/ensure-directory', () => {
        directoryExists = true
        return HttpResponse.json({ agentId: 'a1', workingDirectory: 'D:/missing' })
      }),
    )

    renderWithProviders(<ProjectConfig />)

    await userEvent.click(await screen.findByLabelText('1 thing missing'))
    await userEvent.click(await screen.findByRole('button', { name: 'Create directory' }))

    await waitFor(() => expect(screen.getByLabelText('Ready to dispatch')).toBeInTheDocument())
    expect(notificationMock.show).toHaveBeenCalledWith(
      expect.objectContaining({ color: 'green', message: 'Working directory created.' }),
    )
    expect(screen.getByText("Agent 'Worker' working directory exists.")).toBeInTheDocument()
  })
})

// CARD-0506 V-17: the row link carries that row's project id into the Concurrency tab deep link.
it('C506 V17 project-row-link', async () => {
  const P = '05060000-0000-4000-8000-000000000001'
  const Q = '05060000-0000-4000-8000-000000000002'
  const rows: ProjectDto[] = [
    { ...project, id: P, name: 'P', gitRepositoryUrl: 'https://example.test/p.git', localRepositoryPath: '/repos/p' },
    { ...project, id: Q, name: 'Q', gitRepositoryUrl: 'https://example.test/q.git', localRepositoryPath: '/repos/q' },
  ]
  server.use(
    http.get('/api/projects', () => HttpResponse.json(rows)),
    http.get('/api/boards', () => HttpResponse.json([])),
    http.get('/api/github/repos', () => HttpResponse.json([])),
    http.get('/api/projects/readiness', () => HttpResponse.json([])),
    http.get('/api/projects/:id/api-keys', () => HttpResponse.json([])),
    http.get('/api/agent-tui/profiles', () => HttpResponse.json([])),
  )
  const rowOf = (name: string) => screen.getByRole('cell', { name }).closest('tr') as HTMLElement
  window.history.pushState({}, '', '/settings?tab=projects')
  try {
    renderWithProviders(<ProjectConfig />)

    await screen.findByRole('cell', { name: 'Q' })
    await userEvent.click(within(rowOf('P')).getByRole('button', { name: 'Project concurrency' }))

    await waitFor(() => expect(window.location.pathname).toBe('/settings'))
    const search = new URLSearchParams(window.location.search)
    expect(search.get('tab')).toBe('concurrency')
    expect(search.get('project')).toBe(P)

    await userEvent.click(within(rowOf('Q')).getByRole('button', { name: 'Edit project' }))
    expect(await screen.findByPlaceholderText('My Project')).toHaveValue('Q')
    expect(new URLSearchParams(window.location.search).get('project')).toBe(P)
  } finally {
    window.history.pushState({}, '', '/')
  }
})

// CARD-0506 S3 Review eabc896f F1 sweep: the row link sets tab and project, keeping unrelated parameters.
it('C506 S3F1 row-link-keeps-params', async () => {
  const P = '05060000-0000-4000-8000-000000000001'
  const Q = '05060000-0000-4000-8000-000000000002'
  const rows: ProjectDto[] = [
    { ...project, id: P, name: 'P', gitRepositoryUrl: 'https://example.test/p.git', localRepositoryPath: '/repos/p' },
    { ...project, id: Q, name: 'Q', gitRepositoryUrl: 'https://example.test/q.git', localRepositoryPath: '/repos/q' },
  ]
  server.use(
    http.get('/api/projects', () => HttpResponse.json(rows)),
    http.get('/api/boards', () => HttpResponse.json([])),
    http.get('/api/github/repos', () => HttpResponse.json([])),
    http.get('/api/projects/readiness', () => HttpResponse.json([])),
  )
  window.history.pushState({}, '', `/settings?tab=projects&project=${Q}&keep=value`)
  try {
    renderWithProviders(<ProjectConfig />)

    const cell = await screen.findByRole('cell', { name: 'P' })
    await userEvent.click(within(cell.closest('tr') as HTMLElement).getByRole('button', { name: 'Project concurrency' }))

    expect(window.location.pathname).toBe('/settings')
    const search = new URLSearchParams(window.location.search)
    expect(search.get('tab')).toBe('concurrency')
    expect(search.get('project')).toBe(P)
    expect(search.get('keep')).toBe('value')
  } finally {
    window.history.pushState({}, '', '/')
  }
})

it('CARD-2928 the dialog asks the opened project for its card-file warnings and shows them when they arrive', async () => {
  let release: () => void = () => {}
  const answered = new Promise<void>(resolve => { release = resolve })
  const asked: string[] = []
  server.use(http.get('/api/projects', () => HttpResponse.json([{ ...project, cardFileWarnings: null }])),
    http.get('/api/boards', () => HttpResponse.json([])), http.get('/api/github/repos', () => HttpResponse.json([])),
    http.get('/api/projects/readiness', () => HttpResponse.json([emptyReadiness])), http.get('/api/projects/:id/api-keys', () => HttpResponse.json([])),
    http.get('/api/projects/:id', async ({ params }) => {
      asked.push(String(params.id))
      await answered
      return HttpResponse.json({ ...project, cardFileWarnings: ['card_files_ignore_missing'] })
    }))
  renderWithProviders(<ProjectConfig />)
  await userEvent.click(await screen.findByRole('button', { name: 'Edit project' }))
  // The list's null is "not checked", never "no warnings".
  expect(await screen.findByTestId('card-file-warnings-checking')).toBeInTheDocument()
  expect(screen.queryByText(/card_files_ignore_missing/)).not.toBeInTheDocument()
  release()
  expect(await screen.findByText(/card_files_ignore_missing: review card-file ignore protection/)).toBeInTheDocument()
  expect(screen.queryByTestId('card-file-warnings-checking')).not.toBeInTheDocument()
  expect(asked).toEqual(['project-1'])
})

it('CARD-2928 review: reopened, the dialog withholds the earlier answer while it checks again, and shows a failed check as failed', async () => {
  let answer: 'warning' | 'fixed-slow' | 'fails' = 'warning'
  let release: () => void = () => {}
  server.use(http.get('/api/projects', () => HttpResponse.json([{ ...project, cardFileWarnings: null }])),
    http.get('/api/boards', () => HttpResponse.json([])), http.get('/api/github/repos', () => HttpResponse.json([])),
    http.get('/api/projects/readiness', () => HttpResponse.json([emptyReadiness])), http.get('/api/projects/:id/api-keys', () => HttpResponse.json([])),
    http.get('/api/projects/:id', async () => {
      if (answer === 'fails') return HttpResponse.json({ title: 'busy' }, { status: 503 })
      if (answer === 'fixed-slow') {
        await new Promise<void>(resolve => { release = resolve })
        return HttpResponse.json({ ...project, cardFileWarnings: [] })
      }
      return HttpResponse.json({ ...project, cardFileWarnings: ['card_files_ignore_missing'] })
    }))
  renderWithProviders(<ProjectConfig />)
  const reopen = async () => {
    await userEvent.click(screen.getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(screen.queryByTestId('card-file-warnings-checking')).not.toBeInTheDocument())
    await userEvent.click(await screen.findByRole('button', { name: 'Edit project' }))
  }
  await userEvent.click(await screen.findByRole('button', { name: 'Edit project' }))
  expect(await screen.findByText(/card_files_ignore_missing: review/)).toBeInTheDocument()

  // Fixed on disk meanwhile; the fresh read is slow.
  answer = 'fixed-slow'
  await reopen()
  expect(await screen.findByTestId('card-file-warnings-checking')).toBeInTheDocument()
  expect(screen.queryByText(/card_files_ignore_missing: review/)).not.toBeInTheDocument()
  release()
  await waitFor(() => expect(screen.queryByTestId('card-file-warnings-checking')).not.toBeInTheDocument())
  expect(screen.queryByText(/card_files_ignore_missing: review/)).not.toBeInTheDocument()

  // The next read fails: the failure shows, not the last answer.
  answer = 'fails'
  await reopen()
  expect(await screen.findByTestId('card-file-warnings-unavailable')).toBeInTheDocument()
  expect(screen.queryByText(/card_files_ignore_missing: review/)).not.toBeInTheDocument()
})

import {
  Anchor,
  Badge,
  Box,
  Button,
  Group,
  Loader,
  Menu,
  Text,
  Tooltip,
  UnstyledButton,
} from '@mantine/core'
import { useDisclosure, useLocalStorage, useMediaQuery } from '@mantine/hooks'
import { useMemo } from 'react'
import {
  TbBook2,
  TbChevronDown,
  TbFolder,
  TbGitBranch,
  TbUserShare,
} from 'react-icons/tb'
import { Link, useSearchParams } from 'react-router'
import { useAgentList, type AgentSummaryDto } from '../../api/agents'
import { useAgentTasks } from '../../api/agentTasks'
import { useWorkspaceGitInfos, useWorkspaceWorktrees } from '../../api/filesystem'
import { DelegateModal } from '../delegations/DelegateModal'
import { StandingRecoveryList } from '../attention/StandingRecoveryList'
import { AttentionGlance } from '../attention/AttentionGlance'
import { Cockpit } from './cockpit/Cockpit'
import { CockpitPhone } from './cockpit/CockpitPhone'
import { isUnreadDeliverable, taskIsInProject } from './taskReview'
import {
  buildProjects,
  isActiveTask,
  mergeWorktrees,
  pickWorkspace,
  taskRunDir,
  type WorkspaceEntry,
  type WorkspaceKind,
} from './projectGrouping'

const NO_AGENTS: AgentSummaryDto[] = []
// Fills the viewport inside the AppShell.Main md padding (16px top and bottom).
const PAGE_HEIGHT = 'calc(100dvh - 2 * var(--mantine-spacing-md))'

/**
 * The cockpit (`/cockpit`). Below 48em (the app-wide mobile threshold) it is the phone's own list. The branch lives in a wrapper rather
 * than an early return so neither page's hooks are ever conditionally skipped.
 */
export function HomePage() {
  const isMobile = useMediaQuery('(max-width: 48em)') ?? false
  const agents = useAgentList()
  const recovery = (agents.data ?? []).flatMap(({ id, name, standingRecovery }) =>
    standingRecovery ? [{ id, name, guidance: standingRecovery }] : [],
  )
  return (
    <>
      <StandingRecoveryList items={recovery} />
      {isMobile ? <CockpitPhone /> : <DesktopHomePage agents={agents} />}
    </>
  )
}

/**
 * The cockpit on a desktop (feature 008): pick a project (a working directory), then see every job and agent in it, what runs right now,
 * and one job with its files and live transcript, and hand out work without leaving the page.
 */
function DesktopHomePage({ agents }: { agents: ReturnType<typeof useAgentList> }) {
  const tasks = useAgentTasks(false, { since: 'default' })
  const [delegateOpen, delegate] = useDisclosure(false)
  const [, setParams] = useSearchParams()
  const forgetChosen = () => setParams({})

  // Git identity (repo root + branch) for every directory on screen — what lets a worktree- or
  // subdirectory-scoped agent nest under the repo it belongs to instead of standing alone.
  const gitDirs = useMemo(() => {
    if (!agents.data || !tasks.data) return []

    const dirs = new Set<string>()
    for (const a of agents.data) {
      if (a.workingDirectory.trim()) dirs.add(a.workingDirectory.trim())
    }
    for (const t of tasks.data.items) {
      if (!isActiveTask(t)) continue
      dirs.add(taskRunDir(t))
      if (t.repoPath) dirs.add(t.repoPath)
    }
    return [...dirs].sort()
  }, [agents.data, tasks.data])
  const gitInfos = useWorkspaceGitInfos(gitDirs)

  const projects = useMemo(
    () => buildProjects(agents.data ?? [], tasks.data?.items ?? [], gitInfos.data ?? []),
    [agents.data, tasks.data, gitInfos.data],
  )

  const [storedProject, setStoredProject] = useLocalStorage<string | null>({
    key: 'antiphon-home-project',
    defaultValue: null,
  })
  // Default to a project that has agents; a delegations-only directory is still switchable to, just not the landing view.
  const project = useMemo(
    () =>
      projects.find((p) => p.key === storedProject) ??
      projects.find((p) => p.agents.length > 0) ??
      projects[0] ??
      null,
    [projects, storedProject],
  )

  // The selected project's live worktree list fills in checkouts nobody has an agent in yet
  // (and refreshes branch names from git truth).
  const worktreeListing = useWorkspaceWorktrees(project?.path ?? null)
  const projectView = useMemo(
    () => (project ? mergeWorktrees(project, worktreeListing.data) : null),
    [project, worktreeListing.data],
  )

  const [workspaceByProject, setWorkspaceByProject] = useLocalStorage<Record<string, string>>({
    key: 'antiphon-home-workspace-by-project',
    defaultValue: {},
  })
  const workspace = pickWorkspace(
    projectView,
    project ? (workspaceByProject[project.key] ?? null) : null,
  )

  const dirKeys = useMemo(
    () => (projectView ? [projectView.key, ...projectView.workspaces.map((w) => w.key)] : []),
    [projectView],
  )

  if (agents.isLoading) {
    return (
      <Group justify="center" py="xl">
        <Loader />
      </Group>
    )
  }

  return (
    <Box style={{ height: PAGE_HEIGHT, display: 'flex', flexDirection: 'column', minHeight: 0 }}>
      <Group justify="space-between" pb="sm" wrap="wrap" style={{ flexShrink: 0 }}>
        <Group gap="sm" wrap="nowrap" style={{ minWidth: 0, flex: '1 1 320px' }}>
          <ProjectSwitcher
            projects={projects}
            selectedKey={project?.key ?? null}
            onSelect={(key) => { setStoredProject(key); forgetChosen() }}
          />
          {projectView && workspace && (
            <WorkspaceSwitcher
              workspaces={projectView.workspaces}
              selected={workspace}
              onSelect={(key) => {
                if (project) setWorkspaceByProject({ ...workspaceByProject, [project.key]: key })
                forgetChosen()
              }}
            />
          )}
        </Group>
        <Group gap="xs" wrap="nowrap" style={{ flexShrink: 0 }}>
          {projectView && (
            <ToReadBadge dirKeys={dirKeys} />
          )}
          <AttentionGlance />
          {project && (
            <Anchor component={Link} to={`/plans?path=${encodeURIComponent(project.path)}`} size="sm" c="dimmed">
              Plans
            </Anchor>
          )}
          <Anchor component={Link} to="/orchestrator?tab=delegations" size="sm" c="dimmed">
            Delegations board
          </Anchor>
          <Button
            size="xs"
            color="violet"
            leftSection={<TbUserShare size={15} />}
            onClick={delegate.open}
          >
            Delegate work
          </Button>
        </Group>
      </Group>

      <DelegateModal
        opened={delegateOpen}
        onClose={delegate.close}
        prefill={
          workspace
            ? { workingDirectory: workspace.path }
            : project
              ? { workingDirectory: project.path }
              : undefined
        }
      />

      <Cockpit
        dirKeys={dirKeys}
        projectLabel={project?.label ?? 'No project'}
        projectAgents={projectView?.agents ?? NO_AGENTS}
      />
    </Box>
  )
}

/** A pull signal, not an attention state: only recent successful deliverables count. */
function ToReadBadge({ dirKeys }: { dirKeys: string[] }) {
  const tasks = useAgentTasks(false, { since: 'default' })
  const count = (tasks.data?.items ?? []).filter(
    (task) => taskIsInProject(task, dirKeys) && isUnreadDeliverable(task),
  ).length

  if (count === 0) return null

  return (
    <UnstyledButton
      aria-label={`To read (${count})`}
      onClick={() =>
        document.getElementById('work-Done')?.scrollIntoView({ behavior: 'smooth', block: 'nearest' })
      }
    >
      <Badge
        size="sm"
        variant="light"
        color="violet"
        leftSection={<TbBook2 size={12} />}
        style={{ textTransform: 'none' }}
      >
        To read ({count})
      </Badge>
    </UnstyledButton>
  )
}

/**
 * The directory scope WITHIN the selected project: its main checkout, agent-scoped
 * subdirectories, and git worktrees, branch names included. "Delegate work" starts in the selected
 * one. Always rendered as a dropdown, even with just the main directory, so the control stays
 * discoverable; the badge counts the dirs.
 */
function WorkspaceSwitcher({
  workspaces,
  selected,
  onSelect,
}: {
  workspaces: WorkspaceEntry[]
  selected: WorkspaceEntry
  onSelect: (key: string) => void
}) {
  const kindLabel: Record<WorkspaceKind, string> = {
    main: 'main',
    subdir: 'subdirectory',
    worktree: 'worktree',
  }
  return (
    <Menu shadow="md" position="bottom-start" width={440}>
      <Menu.Target>
        <UnstyledButton aria-label="Switch workspace" data-testid="workspace-switcher" visibleFrom="md">
          <Group gap={6} wrap="nowrap">
            <Text size="xs" c="dimmed" truncate style={{ maxWidth: 340 }}>
              {selected.path}
            </Text>
            {selected.branch && <BranchBadge branch={selected.branch} />}
            <Badge size="xs" variant="default" style={{ flexShrink: 0, textTransform: 'none' }}>
              {workspaces.length} {workspaces.length === 1 ? 'dir' : 'dirs'}
            </Badge>
            <TbChevronDown size={12} style={{ flexShrink: 0 }} />
          </Group>
        </UnstyledButton>
      </Menu.Target>
      <Menu.Dropdown>
        <Menu.Label>Workspaces — main directory, subdirectories, worktrees</Menu.Label>
        {workspaces.map((w) => (
          <Menu.Item key={w.key} onClick={() => onSelect(w.key)}>
            <Group gap="xs" wrap="nowrap" justify="space-between">
              <Box style={{ minWidth: 0 }}>
                <Group gap={6} wrap="nowrap">
                  <Text size="sm" fw={w.key === selected.key ? 700 : 400} truncate>
                    {w.label}
                  </Text>
                  {w.kind !== 'main' && (
                    <Text size="xs" c="dimmed" style={{ flexShrink: 0 }}>
                      {kindLabel[w.kind]}
                    </Text>
                  )}
                </Group>
                <Text size="xs" c="dimmed" truncate>
                  {w.path}
                </Text>
              </Box>
              <Group gap={4} wrap="nowrap" style={{ flexShrink: 0 }}>
                {w.branch && <BranchBadge branch={w.branch} />}
                {w.agents.length > 0 && (
                  <Tooltip label={`${w.agents.length} agent${w.agents.length === 1 ? '' : 's'}`}>
                    <Badge size="xs" variant="default">
                      {w.agents.length}
                    </Badge>
                  </Tooltip>
                )}
                {w.activeTaskCount > 0 && (
                  <Tooltip
                    label={`${w.activeTaskCount} task${w.activeTaskCount === 1 ? '' : 's'} in flight`}
                  >
                    <Badge size="xs" variant="light" color="active">
                      {w.activeTaskCount}
                    </Badge>
                  </Tooltip>
                )}
              </Group>
            </Group>
          </Menu.Item>
        ))}
      </Menu.Dropdown>
    </Menu>
  )
}

/** Branch chip — casing preserved, git icon, capped width so feat/very-long-names behave. */
function BranchBadge({ branch }: { branch: string }) {
  return (
    <Badge
      size="xs"
      variant="light"
      color="teal"
      leftSection={<TbGitBranch size={10} />}
      style={{ textTransform: 'none', maxWidth: 180, flexShrink: 0 }}
    >
      {branch}
    </Badge>
  )
}

/**
 * Compact on purpose — projects are switched now and again, not all the time, so this is a small
 * dropdown rather than a persistent rail.
 */
function ProjectSwitcher({
  projects,
  selectedKey,
  onSelect,
}: {
  projects: ReturnType<typeof buildProjects>
  selectedKey: string | null
  onSelect: (key: string) => void
}) {
  const selected = projects.find((p) => p.key === selectedKey) ?? null
  return (
    <Menu shadow="md" position="bottom-start" width={360}>
      <Menu.Target>
        <UnstyledButton aria-label="Switch project" data-testid="project-switcher">
          <Group gap={6} wrap="nowrap">
            <TbFolder size={18} />
            <Text fw={700} size="lg" truncate style={{ maxWidth: 280 }}>
              {selected?.label ?? 'No project'}
            </Text>
            <TbChevronDown size={14} />
          </Group>
        </UnstyledButton>
      </Menu.Target>
      <Menu.Dropdown>
        <Menu.Label>Projects — one per repo (worktrees fold in)</Menu.Label>
        {projects.length === 0 && (
          <Menu.Item disabled>No agent directories yet</Menu.Item>
        )}
        {projects.map((p) => (
          <Menu.Item key={p.key} onClick={() => onSelect(p.key)}>
            <Group gap="xs" wrap="nowrap" justify="space-between">
              <Box style={{ minWidth: 0 }}>
                <Text size="sm" fw={p.key === selectedKey ? 700 : 400} truncate>
                  {p.label}
                </Text>
                <Text size="xs" c="dimmed" truncate>
                  {p.path}
                </Text>
              </Box>
              <Group gap={4} wrap="nowrap" style={{ flexShrink: 0 }}>
                {p.workspaces.length > 1 && (
                  <Tooltip label={`${p.workspaces.length} directories (worktrees/subdirs)`}>
                    <Badge size="xs" variant="light" color="teal">
                      {p.workspaces.length}
                    </Badge>
                  </Tooltip>
                )}
                <Tooltip label={`${p.agents.length} agent${p.agents.length === 1 ? '' : 's'}`}>
                  <Badge size="xs" variant="default">
                    {p.agents.length}
                  </Badge>
                </Tooltip>
                {p.activeTaskCount > 0 && (
                  <Tooltip label={`${p.activeTaskCount} task${p.activeTaskCount === 1 ? '' : 's'} in flight`}>
                    <Badge size="xs" variant="light" color="active">
                      {p.activeTaskCount}
                    </Badge>
                  </Tooltip>
                )}
              </Group>
            </Group>
          </Menu.Item>
        ))}
      </Menu.Dropdown>
    </Menu>
  )
}

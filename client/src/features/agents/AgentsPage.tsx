import { StandingSessionRecovery } from './StandingSessionRecovery'
import { useByoaPageContext } from '../byoa/byoaContext'
import { agentsContribution } from '../byoa/pageContexts'
import {
  ActionIcon,
  Alert,
  Anchor,
  Badge,
  Box,
  Button,
  Drawer,
  Group,
  Loader,
  Menu,
  Modal,
  Paper,
  SimpleGrid,
  Stack,
  Table,
  Text,
  TextInput,
  Title,
  Tooltip,
  UnstyledButton,
} from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { memo, useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { useLongPress } from '../../hooks/useLongPress'
import {
  TbAlertCircle,
  TbDotsVertical,
  TbFiles,
  TbHistory,
  TbLayoutKanban,
  TbPlayerPlay,
  TbPlayerStop,
  TbPlugConnected,
  TbPlus,
  TbRefreshAlert,
  TbSettings,
  TbShieldCheck,
  TbShieldPause,
  TbShieldX,
  TbTerminal2,
} from 'react-icons/tb'
import { Link, useSearchParams } from 'react-router'
import type { AgentIncidentDto, AgentSummaryDto } from '../../api/agents'
import {
  AGENT_REPLY_STYLE_OPTIONS,
  useAgent,
  useAgentIncidents,
  useAgentList,
  useAttachHerdrPane,
  useRefreshAgentPolicy,
  useStartAgent,
  useStopAgent,
} from '../../api/agents'
import { getApiErrorMessage } from '../../api/client'
import { useSuggestion } from '../../shared/suggestions'
import { useBoards } from '../../api/boards'
import { useProjectReadinessList, type ProjectReadinessDto } from '../../api/projectSetup'
import { ProjectReadinessPanel } from '../settings/ProjectReadinessPanel'
import { AgentActivityBadge } from './AgentActivityBadge'
import { HerdrStatusBadge } from './HerdrStatusBadge'
import { SessionContextBadge } from './SessionContextBadge'
import { AgentAddWorkModal } from './AgentAddWorkModal'
import { FilesReviewPanel } from './FilesReviewPanel'
import { AgentCliModal } from './AgentCliModal'
import { AgentCreateModal } from './AgentCreateModal'
import { AgentSettingsModal } from './AgentSettingsModal'
import { ProjectSetupModal } from '../settings/ProjectSetupModal'
import { PhoneTable } from '../../shared/PhoneTable'

export function AgentsPage() {
  const agents = useAgentList()
  const boards = useBoards()
  // ?agent=<id> deep-links a specific agent — how the delegations board points at the delegate
  // that ran a task.
  const [searchParams, setSearchParams] = useSearchParams()
  const [selectedAgentId, setSelectedAgentId] = useState<string | null>(searchParams.get('agent'))
  const effectiveSelectedAgentId = selectedAgentId ?? agents.data?.[0]?.id ?? null
  const selected = useAgent(effectiveSelectedAgentId)
  const projectIdByBoard = useMemo(
    () => new Map((boards.data ?? []).map((board) => [board.id, board.projectId])),
    [boards.data],
  )
  const selectedProjectId = projectIdByBoard.get(
    (agents.data ?? []).find((agent) => agent.id === effectiveSelectedAgentId)?.boardId ?? '',
  )
  const readinessQuery = useProjectReadinessList(selectedProjectId ? [selectedProjectId] : [])
  const selectedReadiness = readinessQuery.data?.find((readiness) => readiness.projectId === selectedProjectId)
  const [createOpen, setCreateOpen] = useState(false)
  const [setupProjectOpen, setSetupProjectOpen] = useState(false)
  const [addWorkOpen, setAddWorkOpen] = useState(false)
  const [settingsAgent, setSettingsAgent] = useState<AgentSummaryDto | null>(null)
  const [terminalAgent, setTerminalAgent] = useState<AgentSummaryDto | null>(null)
  const incidentsLink = useSuggestion('dead-links') && searchParams.get('incidents') === '1'
  const [incidentsOpen, setIncidentsOpen] = useState(incidentsLink)
  const [attachOpen, setAttachOpen] = useState(false)
  const [attachPaneId, setAttachPaneId] = useState('')
  const startAgent = useStartAgent(selectedAgentId ?? '')
  const stopAgent = useStopAgent(selectedAgentId ?? '')
  const attachHerdr = useAttachHerdrPane(selectedAgentId ?? '')
  const incidents = useAgentIncidents(selectedAgentId, incidentsOpen)
  // GitHub #113: the agent list and the selected agent, for the header's BYOA drawer.
  useByoaPageContext(
    agentsContribution(agents.data ?? [], (agents.data ?? []).find((agent) => agent.id === effectiveSelectedAgentId) ?? null),
  )

  // The transcript's "See incidents" link also arrives while this page is already open.
  const [seenIncidentsLink, setSeenIncidentsLink] = useState(incidentsLink)
  if (incidentsLink !== seenIncidentsLink) {
    setSeenIncidentsLink(incidentsLink)
    if (incidentsLink) {
      setSelectedAgentId(searchParams.get('agent'))
      setTerminalAgent(null)
      setIncidentsOpen(true)
    }
  }
  const closeIncidents = () => {
    setIncidentsOpen(false)
    if (!incidentsLink) return
    setSearchParams((params) => { params.delete('incidents'); return params }, { replace: true })
  }

  // Default to the first agent once the list arrives — adjusted during render, not in an effect,
  // so the page never paints a frame with nothing selected.
  if (!selectedAgentId && agents.data?.[0]) {
    setSelectedAgentId(agents.data[0].id)
  }

  const handleAgentDeleted = (agentId: string) => {
    if (selectedAgentId === agentId) {
      setSelectedAgentId(null)
    }
  }
  const selectAgent = useCallback((agentId: string) => setSelectedAgentId(agentId), [])

  return (
    <Box p="md">
      <Stack gap="md">
        <Group justify="space-between" align="flex-end">
          <Title order={2}>Agents</Title>
          <Group>
            <Button variant="light" leftSection={<TbPlus size={16} />} onClick={() => setSetupProjectOpen(true)}>
              Set up a project
            </Button>
            <Button leftSection={<TbPlus size={16} />} onClick={() => setCreateOpen(true)}>
              New Agent
            </Button>
          </Group>
        </Group>

        {agents.isLoading && (
          <Group justify="center" p="xl">
            <Loader />
          </Group>
        )}

        {agents.error && (
          <Alert icon={<TbAlertCircle size={18} />} color="red" variant="light">
            {agents.error instanceof Error ? agents.error.message : 'Agents failed to load'}
          </Alert>
        )}

        {!agents.isLoading && agents.data?.length === 0 && (
          <Paper withBorder p="xl">
            <Text ta="center" c="dimmed">
              No agents yet.
            </Text>
          </Paper>
        )}

          <SimpleGrid cols={{ base: 1, sm: 2, lg: 4 }}>
          {(agents.data ?? []).map((agent) => (
            <AgentCard
              key={agent.id}
              agent={agent}
              isSelected={selectedAgentId === agent.id}
              projectId={projectIdByBoard.get(agent.boardId ?? '')}
              readiness={selectedProjectId === projectIdByBoard.get(agent.boardId ?? '') ? selectedReadiness : undefined}
              onSelect={selectAgent}
              onOpenTerminal={setTerminalAgent}
              onEditSettings={setSettingsAgent}
            />
          ))}
        </SimpleGrid>

        {selected.isLoading && selectedAgentId && (
          <Group justify="center" p="xl">
            <Loader />
          </Group>
        )}

        {selected.error && (
          <Alert icon={<TbAlertCircle size={18} />} color="red" variant="light">
            {selected.error instanceof Error ? selected.error.message : 'Agent detail failed to load'}
          </Alert>
        )}

        {selected.data && (
          <Paper withBorder p="md">
            <Group justify="space-between" mb="sm" align="flex-start">
              <Stack gap={2}>
                <Group gap="xs">
                  <Title order={3}>{selected.data.name}</Title>
                  <AgentActivityBadge agent={selected.data} />
                  {selected.data.liveSession && <HerdrStatusBadge session={selected.data.liveSession} working={selected.data.working} />}
                  {selected.data.liveSession?.agentKind === 'ClaudeCode' && (
                    <SessionContextBadge
                      fullness={selected.data.liveSession.contextFullness}
                      state={selected.data.liveSession.contextFullnessState}
                    />
                  )}
                  <SupervisionBadge agent={selected.data} />
                  <ReplyStyleBadge agent={selected.data} />
                  <BundleDriftBadge agent={selected.data} />
                </Group>
                <Text size="sm" c="dimmed">
                  {selected.data.workingDirectory}
                </Text>
                {selected.data.boardId && (
                  <Anchor component={Link} to={`/boards/${selected.data.boardId}`} size="sm">
                    <Group gap={4} align="center">
                      <TbLayoutKanban size={14} />
                      {selected.data.boardName ?? 'Board'}
                    </Group>
                  </Anchor>
                )}
                {selected.data.details && <Text size="sm">{selected.data.details}</Text>}
                {selectedReadiness && (
                  <Box mt="sm" maw={640}>
                    <ProjectReadinessPanel readiness={selectedReadiness} />
                  </Box>
                )}
              </Stack>
              <Group gap="sm" align="center">
                {selected.data.liveSession || selected.data.status === 'Running' ? (
                  <Button
                    variant="light"
                    color="red"
                    leftSection={<TbPlayerStop size={16} />}
                    loading={stopAgent.isPending}
                    data-testid="agent-session-stop"
                    onClick={() =>
                      stopAgent.mutate(undefined, {
                        onError: (error) =>
                          notifications.show({
                            color: 'red',
                            message: getApiErrorMessage(error, 'Could not stop the agent'),
                          }),
                      })
                    }
                  >
                    {selected.data.liveSession?.herdrOrigin === 'attached' ? 'Detach' : 'Stop'}
                  </Button>
                ) : (
                  <>
                    <Tooltip
                      label="Boots the agent on its next queued card, or an interactive session if nothing is queued"
                      openDelay={400}
                    >
                      <Button
                        variant="light"
                        leftSection={<TbPlayerPlay size={16} />}
                        loading={startAgent.isPending}
                        disabled={!!selected.data.supervision?.continuityHeldAt}
                        onClick={() =>
                          // Remote control comes from the agent's persisted setting (Agent Settings).
                          startAgent.mutate(
                            selected.data.supervision?.herdrFailureHeldAt ? { resetHerdrFailureHold: true } : {},
                            {
                              onError: (error) =>
                                notifications.show({
                                  color: 'red',
                                  message: getApiErrorMessage(error, 'Could not start the agent'),
                                }),
                            },
                          )
                        }
                      >
                        {selected.data.supervision?.herdrFailureHeldAt ? 'Retry and resume' : 'Start'}
                      </Button>
                    </Tooltip>
                    {selected.data.sessionBackend === 'Herdr' && (
                      <Button
                        variant="light"
                        leftSection={<TbPlugConnected size={16} />}
                        onClick={() => {
                          setAttachPaneId('')
                          setAttachOpen(true)
                        }}
                      >
                        Attach…
                      </Button>
                    )}
                  </>
                )}
                <Button
                  variant="subtle"
                  leftSection={<TbHistory size={16} />}
                  onClick={() => setIncidentsOpen(true)}
                >
                  Incidents
                </Button>
                <Button variant="light" leftSection={<TbPlus size={16} />} onClick={() => setAddWorkOpen(true)}>
                  Add Card
                </Button>
              </Group>
            </Group>

            <StandingSessionRecovery key={selected.data.id} agent={selected.data} />

            <PhoneTable phone={{ rows: ['fit', 'line', { as: 'fit', order: 1 }, { as: 'fit', order: 1 }] }}>
              <Table.Thead>
                <Table.Tr>
                  <Table.Th>Position</Table.Th>
                  <Table.Th>Card</Table.Th>
                  <Table.Th>Board</Table.Th>
                  <Table.Th>Workflow</Table.Th>
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {selected.data.queue.map((card) => (
                  <Table.Tr key={card.cardId}>
                    <Table.Td>{card.queuePosition}</Table.Td>
                    <Table.Td>
                      {card.identifier} - {card.title}
                    </Table.Td>
                    <Table.Td>{card.boardName}</Table.Td>
                    <Table.Td>{card.currentStageName ?? card.workflowStatus ?? '-'}</Table.Td>
                  </Table.Tr>
                ))}
                {selected.data.queue.length === 0 && (
                  <Table.Tr>
                    <Table.Td colSpan={4}>
                      <Text ta="center" c="dimmed" py="md">
                        No queued cards.
                      </Text>
                    </Table.Td>
                  </Table.Tr>
                )}
              </Table.Tbody>
            </PhoneTable>

            <FilesReviewPanel agentId={selected.data.id} showExpand />
          </Paper>
        )}
      </Stack>

      <Modal
        opened={attachOpen}
        onClose={() => setAttachOpen(false)}
        title="Attach to Herdr pane"
        data-testid="attach-herdr-modal"
      >
        <Stack>
          <TextInput
            label="Pane id"
            placeholder="w2:p3"
            description="herdr pane list shows ids"
            value={attachPaneId}
            onChange={(event) => setAttachPaneId(event.currentTarget.value)}
            data-testid="attach-herdr-pane-id"
          />
          <Group justify="flex-end">
            <Button variant="default" onClick={() => setAttachOpen(false)}>
              Cancel
            </Button>
            <Button
              loading={attachHerdr.isPending}
              disabled={!attachPaneId.trim()}
              onClick={() =>
                attachHerdr.mutate(
                  { paneId: attachPaneId.trim() },
                  {
                    onSuccess: () => setAttachOpen(false),
                    onError: (error) =>
                      notifications.show({
                        color: 'red',
                        message: getApiErrorMessage(error, 'Could not attach the Herdr pane'),
                      }),
                  },
                )
              }
            >
              Attach
            </Button>
          </Group>
        </Stack>
      </Modal>
      <AgentCreateModal opened={createOpen} onClose={() => setCreateOpen(false)} />
      <ProjectSetupModal opened={setupProjectOpen} onClose={() => setSetupProjectOpen(false)} />
      {settingsAgent && (
        <AgentSettingsModal
          agent={settingsAgent}
          opened
          onClose={() => setSettingsAgent(null)}
          onDeleted={handleAgentDeleted}
        />
      )}
      {selected.data && addWorkOpen && (
        <AgentAddWorkModal agent={selected.data} opened onClose={() => setAddWorkOpen(false)} />
      )}
      {terminalAgent && (
        <AgentCliModal
          agent={terminalAgent}
          remoteControl={terminalAgent.remoteControlEnabled}
          opened
          onClose={() => setTerminalAgent(null)}
        />
      )}

      <Drawer
        opened={incidentsOpen}
        onClose={closeIncidents}
        title={`Incidents — ${selected.data?.name ?? ''}`}
        position="right"
        size="lg"
      >
        {incidents.isLoading && (
          <Group justify="center" p="xl">
            <Loader />
          </Group>
        )}
        {incidents.data?.length === 0 && (
          <Text c="dimmed" ta="center" py="xl">
            No incidents recorded.
          </Text>
        )}
        <Stack gap="xs">
          {(incidents.data ?? []).map((incident) => (
            <IncidentRow key={incident.id} incident={incident} />
          ))}
        </Stack>
      </Drawer>
    </Box>
  )
}

const SEVERITY_COLORS: Record<string, string> = {
  Info: 'gray',
  Warning: 'yellow',
  Error: 'orange',
  Critical: 'red',
}

export const AgentCard = memo(function AgentCard({
  agent,
  isSelected,
  projectId,
  readiness,
  onSelect,
  onOpenTerminal,
  onEditSettings,
  onRendered,
}: {
  agent: AgentSummaryDto
  isSelected: boolean
  projectId?: string
  readiness?: ProjectReadinessDto
  onSelect: (agentId: string) => void
  onOpenTerminal: (agent: AgentSummaryDto) => void
  onEditSettings: (agent: AgentSummaryDto) => void
  /** Test instrumentation for verifying memoized row updates. */
  onRendered?: (agentId: string) => void
}) {
  onRendered?.(agent.id)
  // CARD-0105: the terminal icon's context menu, anchored at the pointer. Null while closed, so a
  // closed card renders no menu and an open one re-renders only itself.
  const [cardMenu, setCardMenu] = useState<{ x: number; y: number } | null>(null)
  const terminalRef = useRef<HTMLButtonElement>(null)
  // A long-press opens the menu; the click the browser synthesises afterwards must not also open
  // the terminal. The swallow belongs to the press that set it: every new press and every menu
  // close clear it, so it can never eat a later, genuine left-click (Review 74b6b98b D-1).
  const swallowClick = useRef(false)
  const nameOnTop = useSuggestion('agent-names')
  const iconAnchor = () => {
    const rect = terminalRef.current?.getBoundingClientRect()
    return { x: rect?.left ?? 0, y: rect?.bottom ?? 0 }
  }
  const closeMenu = () => {
    swallowClick.current = false
    setCardMenu(null)
    terminalRef.current?.focus()
  }
  const longPress = useLongPress(
    () => {
      swallowClick.current = true
      setCardMenu(iconAnchor())
    },
    {
      threshold: 500,
      onPressStart: () => {
        swallowClick.current = false
      },
    },
  )
  return (
    <Box pos="relative">
      <UnstyledButton
        aria-label={`Agent ${agent.name}`}
        aria-pressed={isSelected}
        onClick={() => onSelect(agent.id)}
        style={{ display: 'block', width: '100%', height: nameOnTop ? '100%' : undefined }}
      >
        <Paper
          withBorder
          p={nameOnTop ? 'sm' : 'md'}
          h={nameOnTop ? '100%' : undefined}
          style={{ outline: isSelected ? '1px solid var(--mantine-color-active-5)' : undefined }}
        >
          {nameOnTop ? (
          <Stack gap={6}>
            <Text fw={700} pr={56} style={{ overflowWrap: 'anywhere' }}>
              {agent.name}
            </Text>
            <Text size="xs" c="dimmed" lineClamp={1} title={agent.workingDirectory}>
              {agent.workingDirectory}
            </Text>
            <Group justify="space-between" align="flex-start" wrap="nowrap" gap="xs">
              <Group gap={4}>
                <AgentActivityBadge agent={agent} />
                {agent.liveSession && <HerdrStatusBadge session={agent.liveSession} working={agent.working} size="xs" />}
                {agent.liveSession?.agentKind === 'ClaudeCode' && (
                  <SessionContextBadge
                    fullness={agent.liveSession.contextFullness}
                    state={agent.liveSession.contextFullnessState}
                    size="xs"
                  />
                )}
                <SupervisionBadge agent={agent} compact />
                <ReplyStyleBadge agent={agent} />
                <AgentReadinessChip projectId={projectId} readiness={readiness} agentId={agent.id} />
                <BundleDriftBadge agent={agent} />
              </Group>
              <Text size="sm" style={{ whiteSpace: 'nowrap' }}>{agent.queueLength} queued</Text>
            </Group>
          </Stack>
          ) : (
          <Stack gap="xs">
            <Group justify="space-between" align="flex-start" wrap="nowrap" pr={56}>
              <Text fw={700} lineClamp={1} style={{ flex: 1, minWidth: 0 }}>
                {agent.name}
              </Text>
              <Group gap={4} style={{ flexShrink: 0 }}>
                <ReplyStyleBadge agent={agent} />
                <BundleDriftBadge agent={agent} />
                <SupervisionBadge agent={agent} compact />
                <AgentReadinessChip projectId={projectId} readiness={readiness} agentId={agent.id} />
                {agent.liveSession?.agentKind === 'ClaudeCode' && (
                  <SessionContextBadge
                    fullness={agent.liveSession.contextFullness}
                    state={agent.liveSession.contextFullnessState}
                    size="xs"
                  />
                )}
                <AgentActivityBadge agent={agent} />
                {agent.liveSession && <HerdrStatusBadge session={agent.liveSession} working={agent.working} size="xs" />}
              </Group>
            </Group>
            <Text size="xs" c="dimmed" lineClamp={1}>
              {agent.workingDirectory}
            </Text>
            <Text size="sm">{agent.queueLength} queued</Text>
          </Stack>
          )}
        </Paper>
      </UnstyledButton>
      <Tooltip
        label={
          agent.liveSession?.status === 'Running'
            ? 'Terminal — live now'
            : agent.liveSession
              ? `Terminal ${agent.liveSession.status.toLowerCase()}…`
              : 'No terminal — start agent'
        }
        openDelay={400}
        withArrow
      >
        <ActionIcon
          ref={terminalRef}
          variant="subtle"
          color={agent.liveSession?.status === 'Running' ? 'green' : agent.liveSession ? 'yellow' : 'gray'}
          aria-label={`Terminal ${agent.name}`}
          onClick={() => {
            if (swallowClick.current) {
              swallowClick.current = false
              return
            }
            onOpenTerminal(agent)
          }}
          onContextMenu={(event) => {
            // Own the right-click: the browser's menu must not open on top of ours. A contextmenu
            // a browser synthesises from the keyboard carries (0,0); anchor that one at the icon.
            event.preventDefault()
            // The menu is open now; a press still held has nothing to add.
            longPress.cancel()
            setCardMenu(event.clientX || event.clientY ? { x: event.clientX, y: event.clientY } : iconAnchor())
          }}
          onKeyDown={(event) => {
            if ((event.shiftKey && event.key === 'F10') || event.key === 'ContextMenu') {
              // Handled here, so a browser that also synthesises contextmenu from these keys
              // does not open the menu twice.
              event.preventDefault()
              // Menu treats keydown outside its anchor as dismissal. Do not let the
              // opening shortcut reach that listener and immediately close the menu.
              event.stopPropagation()
              setCardMenu(iconAnchor())
            }
          }}
          {...longPress.handlers}
          pos="absolute"
          top={8}
          right={36}
        >
          <TbTerminal2 size={18} />
        </ActionIcon>
      </Tooltip>
      {cardMenu && (
        <Menu opened onClose={closeMenu} position="bottom-start" withinPortal shadow="md">
          <Menu.Target>
            <Box
              pos="fixed"
              left={cardMenu.x}
              top={cardMenu.y}
              w={1}
              h={1}
              data-testid="card-menu-anchor"
              data-anchor={`${cardMenu.x},${cardMenu.y}`}
            />
          </Menu.Target>
          {/* Popover names the dropdown after its target, here the empty anchor above; an
              aria-labelledby with no IDREF is ignored, so the aria-label names the menu. */}
          <Menu.Dropdown aria-label={`Terminal menu ${agent.name}`} aria-labelledby="">
            <AgentCardDestinations agent={agent} onOpenTerminal={onOpenTerminal} onEditSettings={onEditSettings} />
          </Menu.Dropdown>
        </Menu>
      )}
      <Menu shadow="md" position="bottom-end" withinPortal>
        <Menu.Target>
          <ActionIcon
            variant="subtle"
            color="gray"
            aria-label={`Agent menu ${agent.name}`}
            pos="absolute"
            top={8}
            right={8}
          >
            <TbDotsVertical size={18} />
          </ActionIcon>
        </Menu.Target>
        <Menu.Dropdown>
          <AgentCardDestinations agent={agent} onEditSettings={onEditSettings} />
        </Menu.Dropdown>
      </Menu>
    </Box>
  )
})

/**
 * The destinations an agent card offers (CARD-0105). Both the kebab menu and the terminal icon's
 * context menu render this one list so the two cannot drift; only the context menu passes
 * `onOpenTerminal`, which prepends "Open terminal" (the same action as a left-click on the icon).
 */
function AgentCardDestinations({
  agent,
  onOpenTerminal,
  onEditSettings,
}: {
  agent: AgentSummaryDto
  onOpenTerminal?: (agent: AgentSummaryDto) => void
  onEditSettings: (agent: AgentSummaryDto) => void
}) {
  return (
    <>
      {onOpenTerminal && (
        <Menu.Item leftSection={<TbTerminal2 size={14} />} onClick={() => onOpenTerminal(agent)}>
          Open terminal
        </Menu.Item>
      )}
      <Menu.Item
        leftSection={<TbFiles size={14} />}
        component="a"
        href={`/agents/${agent.id}/files`}
        target="_blank"
      >
        Open files view
      </Menu.Item>
      {agent.boardId && (
        <Menu.Item
          leftSection={<TbLayoutKanban size={14} />}
          component={Link}
          to={`/boards/${agent.boardId}`}
        >
          Open board
        </Menu.Item>
      )}
      <Menu.Divider />
      <Menu.Item leftSection={<TbSettings size={14} />} onClick={() => onEditSettings(agent)}>
        Edit settings
      </Menu.Item>
    </>
  )
}

function IncidentRow({ incident }: { incident: AgentIncidentDto }) {
  return (
    <Paper withBorder p="xs">
      <Group justify="space-between" align="flex-start" wrap="nowrap">
        <Stack gap={2} style={{ minWidth: 0 }}>
          <Group gap="xs">
            <Badge size="sm" color={SEVERITY_COLORS[incident.severity] ?? 'gray'} variant="light">
              {incident.severity}
            </Badge>
            <Text size="sm" fw={600}>
              {incident.kind}
            </Text>
          </Group>
          <Text size="sm" style={{ wordBreak: 'break-word' }}>
            {incident.message}
          </Text>
        </Stack>
        <Text size="xs" c="dimmed" style={{ flexShrink: 0 }}>
          {new Date(incident.createdAt).toLocaleString()}
        </Text>
      </Group>
    </Paper>
  )
}

/**
 * The agent's reply style (CARD-0060), when it has one. Nothing at all for `Normal` — Normal
 * composes no instruction, so a chip announcing it would be a badge for the absence of a setting on
 * every agent in the list.
 */
function AgentReadinessChip({
  agentId,
  projectId,
  readiness,
}: {
  agentId: string
  projectId?: string
  readiness?: ProjectReadinessDto
}) {
  if (!projectId) return null
  if (!readiness) {
    return (
      <Badge size="sm" color="gray" variant="light" data-testid={`agent-readiness-${agentId}`}>
        readiness unknown
      </Badge>
    )
  }
  const directory = readiness.checks.find((c) => c.key === 'agent-directory')
  const runner = readiness.checks.find((c) => c.key === 'agent-runner')
  const workspace = readiness.checks.find((c) => c.key === 'orchestrator-workspace')
  const label =
    directory?.status === 'Missing'
      ? 'directory missing'
      : runner?.status === 'Missing'
        ? 'runner profile disabled'
        : workspace?.status === 'Warning'
          ? 'workspace warning'
          : null
  if (!label) return null
  return (
    <Badge
      size="sm"
      color="red"
      variant="light"
      data-testid={`agent-readiness-${agentId}`}
      title={label}
    >
      {label}
    </Badge>
  )
}

function ReplyStyleBadge({ agent }: { agent: AgentSummaryDto }) {
  const style = agent.replyStyle ?? 'Normal'
  if (style === 'Normal') return null

  return (
    <Tooltip
      label={AGENT_REPLY_STYLE_OPTIONS.find((option) => option.value === style)?.description ?? style}
      withArrow
    >
      <Badge size="sm" color="grape" variant="light">
        {style.toLowerCase()}
      </Badge>
    </Tooltip>
  )
}

/**
 * The running session was launched with standing instructions the repo has since moved on from
 * (CARD-0058 bundles, CARD-0334 instruction files). Relaunch/Notify/Auto modes refresh at the
 * next idle window; Off still waits for the next launch. "Refresh now" calls the idle-gated
 * endpoint with force (skips the idle-minutes floor and cooldown, never a working session).
 */
function BundleDriftBadge({ agent }: { agent: AgentSummaryDto }) {
  const refresh = useRefreshAgentPolicy(agent.id)
  const bundles = agent.policyDrift?.bundles ?? []
  const files = agent.policyDrift?.files ?? []
  const names = [...bundles, ...files]
  const hasDrift = names.length > 0 || !!agent.bundlesOutOfDate
  if (!hasDrift) return null

  const mode = agent.policyDrift?.mode ?? 'Auto'
  const idleRefresh = mode !== 'Off'
  const what = names.length > 0 ? names.join(', ') : 'instruction bundles'
  const when = idleRefresh
    ? 'It refreshes at its next idle window.'
    : 'It restarts with the current ones at its next launch.'
  const label = `Running with older standing instructions (${what}). ${when}`

  return (
    <Group
      gap={4}
      wrap="nowrap"
      onClick={(event) => event.stopPropagation()}
      onMouseDown={(event) => event.stopPropagation()}
    >
      <Tooltip label={label} withArrow>
        <Badge size="sm" color="yellow" variant="light" leftSection={<TbRefreshAlert size={12} />}>
          bundles
        </Badge>
      </Tooltip>
      {idleRefresh && (
        <Badge
          component="span"
          size="sm"
          color="yellow"
          variant="outline"
          style={{ cursor: refresh.isPending ? 'wait' : 'pointer' }}
          role="button"
          aria-label="Refresh now"
          onClick={() => {
            if (refresh.isPending) return
            refresh.mutate(
              { force: true },
              {
                onSuccess: (result) =>
                  notifications.show({
                    color: 'green',
                    message: result.refreshed
                      ? 'Relaunching with current instructions'
                      : result.notified
                        ? 'Refresh note queued'
                        : 'This drift was already notified',
                  }),
                onError: (error) =>
                  notifications.show({
                    color: 'red',
                    message: getApiErrorMessage(error, 'Could not refresh policy'),
                  }),
              },
            )
          }}
        >
          {refresh.isPending ? 'Refreshing…' : 'Refresh now'}
        </Badge>
      )}
    </Group>
  )
}

/**
 * Supervision status for always-on agents: green shield (supervised), pause shield (user-
 * suspended), red shield + live countdown while a restart is scheduled. Nothing for normal agents.
 */
function SupervisionBadge({ agent, compact = false }: { agent: AgentSummaryDto; compact?: boolean }) {
  const nextRestartAt = agent.supervision?.nextRestartAt ?? null
  const [now, setNow] = useState(() => Date.now())

  useEffect(() => {
    if (!nextRestartAt) return
    const timer = setInterval(() => setNow(Date.now()), 1000)
    return () => clearInterval(timer)
  }, [nextRestartAt])

  if (agent.supervision?.herdrFailureHeldAt) {
    return (
      <Tooltip label={`${agent.supervision.herdrConsecutiveFailures} failed attempts (${agent.supervision.lastHerdrFailureKind}); inspect, fix, then Retry and resume`} withArrow>
        <Badge size="sm" color="red" variant="light" leftSection={<TbShieldPause size={12} />}>
          Herdr retries paused{compact ? '' : ` (${agent.supervision.lastHerdrFailureKind})`}
        </Badge>
      </Tooltip>
    )
  }
  if (!agent.alwaysOn) return null

  if (agent.supervision?.suspended) {
    return (
      <Tooltip label="Always-on suspended (stopped by user) — start to resume supervision" withArrow>
        <Badge size="sm" color="yellow" variant="light" leftSection={<TbShieldPause size={12} />}>
          {compact ? '' : 'suspended'}
        </Badge>
      </Tooltip>
    )
  }

  if (nextRestartAt) {
    const seconds = Math.max(0, Math.round((new Date(nextRestartAt).getTime() - now) / 1000))
    const display =
      seconds >= 86400
        ? `${Math.round(seconds / 86400)}d`
        : seconds >= 3600
          ? `${Math.round(seconds / 3600)}h`
          : seconds >= 60
            ? `${Math.round(seconds / 60)}m`
            : `${seconds}s`
    const attempt = (agent.supervision?.consecutiveFailures ?? 0) + 1
    return (
      <Tooltip label={`Restart attempt ${attempt} in ${display}`} withArrow>
        <Badge size="sm" color="red" variant="light" leftSection={<TbShieldX size={12} />}>
          {display}
        </Badge>
      </Tooltip>
    )
  }

  return (
    <Tooltip label="Always on — supervised (auto-restarts on crash)" withArrow>
      <Badge size="sm" color="green" variant="light" leftSection={<TbShieldCheck size={12} />}>
        {compact ? '' : 'always on'}
      </Badge>
    </Tooltip>
  )
}

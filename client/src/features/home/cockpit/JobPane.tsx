import { ActionIcon, Anchor, Box, Group, Loader, Paper, ScrollArea, SegmentedControl, Stack, Text, Tooltip } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { useQueryClient } from '@tanstack/react-query'
import { useCallback, useEffect, useRef, useState, type ReactNode } from 'react'
import type { IconType } from 'react-icons'
import { TbArrowLeft, TbFiles, TbLayoutKanban, TbLayoutSidebarRight, TbListDetails, TbMap, TbNotes, TbTerminal2, TbX } from 'react-icons/tb'
import { Link } from 'react-router'
import { agentKeys, type AgentSummaryDto } from '../../../api/agents'
import { homeTaskKeys } from '../../../api/homeTasks'
import { useAgentFiles } from '../../../api/review'
import { useAgentTask, type AgentTaskDetailDto } from '../../../api/agentTasks'
import type { TaskMessageTarget } from '../../../api/agentTasks'
import { cardNumber } from '../../../shared/cardIdentifier'
import { RenderedMarkdown } from '../../../shared/RenderedMarkdown'
import type { FileViewMode } from '../../agents/filesReviewModel'
import { FilesReviewPanel, type FilesPanelHeights } from '../../agents/FilesReviewPanel'
import { SessionTranscriptPanel } from '../../agents/SessionTranscriptPanel'
import { BlockedQuestionCard } from '../../delegations/BlockedQuestionCard'
import { TaskDetailBody } from '../../delegations/TaskDetailBody'
import { ReportBugButton } from '../../diagnostics/ReportBugButton'
import { ChangeLinksLine } from '../../teamHome/ChangeLinksLine'
import { ago, lastCheck, purposeOf, readTarget, type Job } from './cockpitModel'
import classes from './cockpit.module.css'
import { AgentFacts, ContextShare, Fact, JobClock, JobFacts, StateMark } from './JobFacts'
import { JobMenu } from './JobMenu'
import { jobWorker, type JobWorker } from './jobWorker'
import { refreshShared } from '../../../api/sharedRefresh'

function Go({ to, icon: Icon, says }: { to: string; icon: IconType; says: string }) {
  return (
    <Tooltip label={says} withArrow>
      <ActionIcon component={Link} to={to} variant="subtle" color="gray" size={26} aria-label={says}><Icon size={16} /></ActionIcon>
    </Tooltip>
  )
}

function Links({ job, agent }: { job: Job | null; agent: AgentSummaryDto | null }) {
  const card = job?.item.source === 'Card' ? job.item.identifier : job?.task?.cardIdentifier
  const number = card ? cardNumber(card) : null
  const boardId = job?.item.boardId ?? job?.task?.boardId
  const cardId = job?.item.source === 'Card' ? job.item.id : job?.task?.cardId
  const read = job ? readTarget(job.item) : null
  return (
    <Group gap={0} wrap="nowrap">
      {boardId && cardId && <Go to={`/boards/${boardId}?card=${cardId}`} icon={TbLayoutKanban} says={`Card ${card} on its board`} />}
      {number != null && <Go to={`/thread/card-${number}`} icon={TbNotes} says="The card's whole story" />}
      {read && <Go to={read} icon={TbMap} says="Read the plan or report it wrote" />}
      {agent && <Go to={`/agents/${agent.id}/files`} icon={TbFiles} says="Files on the full screen" />}
      {agent && <Go to={`/agents?agent=${agent.id}`} icon={TbTerminal2} says="The agent's own page" />}
    </Group>
  )
}

function Head({ job, agent, workerName, detail, now, narrow, onBack, onOpenFull }: {
  job: Job | null
  agent: AgentSummaryDto | null
  workerName: string | null
  detail?: AgentTaskDetailDto
  now: number
  narrow: boolean
  onBack: () => void
  onOpenFull: () => void
}) {
  const check = job?.item.group === 'Running' || job?.item.humanReason === 'Question' ? lastCheck(detail) : null
  const full = agent?.liveSession?.contextFullness
  return (
    <Paper withBorder px="xs" py={6} style={{ flexShrink: 0 }} data-testid="job-head">
      <Group gap={8} wrap="nowrap" align="flex-start">
        <ActionIcon variant="subtle" color="gray" size={26} onClick={onBack} aria-label="Back"><TbArrowLeft size={17} /></ActionIcon>
        {job && <Box pt={4}><StateMark job={job} size={18} /></Box>}
        <Text fw={700} lineClamp={narrow ? 2 : 1} title={job?.item.title} style={{ flex: 1, minWidth: 0 }}>
          {job ? job.item.title : agent && purposeOf(agent)}
        </Text>
        {job && !narrow && <Box pt={3}><JobClock job={job} width={60} /></Box>}
        <Links job={job} agent={agent} />
        {job && <JobMenu job={job} onOpenFull={onOpenFull} />}
      </Group>
      <Group gap="4px 10px" mt={2} pl={34}>
        {job && narrow && <JobClock job={job} />}
        {job && <JobFacts job={job} words />}
        {job && workerName && <Fact icon={TbTerminal2} says={`Agent ${workerName}`}>{workerName}</Fact>}
        {!job && agent && <AgentFacts agent={agent} words />}
        {job && full != null && <ContextShare full={full} />}
        {job?.taskId && <ChangeLinksLine taskId={job.taskId} />}
      </Group>
      {check && (
        <Text size="xs" mt={3} pl={34} lineClamp={2} data-testid="job-now">
          <Text span inherit fw={700} c="dimmed" tt="uppercase">Now </Text>{check.text}{' '}
          <Text span inherit c="dimmed">
            check-in {ago(check.at, now)} ago{job?.lastActivityAt ? `, last typed ${ago(job.lastActivityAt, now)} ago` : ''}
          </Text>
        </Text>
      )}
    </Paper>
  )
}

function Brief({ job, detail }: { job: Job | null; detail?: AgentTaskDetailDto }) {
  const [part, title] = detail?.result ? [detail.result, 'Report']
    : detail?.failureReason ? [detail.failureReason, 'Why it failed'] : [null, '']
  return (
    <Stack gap="sm">
      {job?.waits && <Text size="sm" c="dimmed">{job.waits.line}</Text>}
      {part && <Box><Heading>{title}</Heading><RenderedMarkdown>{part}</RenderedMarkdown></Box>}
      {detail?.nextHandoff && <Box><Heading>Handed on</Heading><Text size="sm">{detail.nextHandoff}</Text></Box>}
      {detail && <Box><Heading>What it was asked</Heading><Text size="sm" style={{ whiteSpace: 'pre-wrap' }}>{detail.goal}</Text></Box>}
      {detail && detail.events.length > 0 && (
        <Box>
          <Heading>What happened</Heading>
          {[...detail.events].reverse().map((event, i) => (
            <Group key={i} gap={8} wrap="nowrap" align="baseline">
              <Text size="xs" c="dimmed" w={58} ta="right" style={{ flexShrink: 0, whiteSpace: 'nowrap' }}>
                {new Date(event.at).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}
              </Text>
              <Text size="xs" c="dimmed" w={72} style={{ flexShrink: 0 }}>{event.type}</Text>
              <Text size="xs">{event.detail}</Text>
            </Group>
          ))}
        </Box>
      )}
      {!detail && <Text size="sm" c="dimmed">Nobody has worked on this card yet. Open the card to read it.</Text>}
    </Stack>
  )
}

const Heading = ({ children }: { children: ReactNode }) => <Text size="xs" tt="uppercase" fw={700} c="dimmed" mb={2}>{children}</Text>

type View = 'live' | 'files' | 'brief' | 'all'

/** The live session's own facts, only when the agent's live session is the worker's session. */
function liveSessionOf(worker: JobWorker) {
  const live = worker.agent?.liveSession
  return live && live.id === worker.sessionId
    ? { transcriptBinding: live.transcriptBinding, liveStatus: live.status, startedAt: live.startedAt, agentId: worker.agent!.id }
    : {}
}

function emptyLine(worker: JobWorker): string {
  switch (worker.state) {
    case 'agent': return 'This agent is not running. Start it from its own page to talk to it here.'
    case 'loading': return 'Loading who works on this…'
    case 'failed': return 'Could not read this task. Try again in a moment.'
    case 'waiting': return worker.attempt && worker.attempt > 1 ? 'Waiting for its new session.' : 'No agent is on this yet.'
    default: return 'No agent is on this yet.'
  }
}

const HEIGHTS: FilesPanelHeights = { viewer: 'max(240px, calc(100vh - 360px))' }

/** One job, or one agent, with everything about it on this page: state, question, files, report, live transcript and a message box. */
export function JobPane({ job, agent, now, onBack, onOpenFull }: {
  job: Job | null
  agent: AgentSummaryDto | null
  now: number
  onBack: () => void
  onOpenFull: () => void
}) {
  const narrow = useMediaQuery('(max-width: 48em)', false, { getInitialValueInEffect: false }) ?? false
  const query = useAgentTask(job?.taskId ?? null)
  const detail = query.data
  // CARD-2932, CARD-2935: worker, session, name and state come together from one attempt (see jobWorker). Sources that
  // disagree only withhold the message box; the detail is read again once per disagreement so they can agree again.
  const worker = jobWorker(job, agent, detail, { detailFailed: query.isError })
  const asked = useRef<string | null>(null)
  const { refetch } = query
  useEffect(() => {
    const doubt = worker.doubt
    if (!doubt || asked.current === doubt) return
    asked.current = doubt
    void refetch()
  }, [worker.doubt, refetch])
  const queryClient = useQueryClient()
  // Review round 3: the task refused a message (settled, blocked, between workers); read everything the pane joins again.
  const onWorkerChanged = useCallback(() => {
    void refetch()
    void queryClient.invalidateQueries({ queryKey: ['agentTasks'] })
    void queryClient.invalidateQueries({ queryKey: homeTaskKeys.list })
    void refreshShared(queryClient, agentKeys.all)
  }, [refetch, queryClient])
  // A job with a task sends to the task; the server picks its current worker.
  const taskTarget: TaskMessageTarget | undefined = job?.taskId ? { taskId: job.taskId, onWorkerChanged } : undefined
  const paneAgent = job ? worker.agent : agent
  const { settled, sessionId } = worker
  const [picked, setPicked] = useState<View | null>(null)
  const start: View = narrow && sessionId && !settled ? 'live' : paneAgent && !settled && !narrow ? 'files' : 'brief'
  const view = picked ?? start
  const [path, setPath] = useState<string | null>(null)
  const [mode, setMode] = useState<FileViewMode | null>(null)
  const files = useAgentFiles(paneAgent && !narrow ? paneAgent.id : null)
  const fileCount = files.data?.files.length ?? 0
  // An open file needs the room, so the live side gives way until it is asked for.
  const [dockWanted, setDockWanted] = useState<boolean | null>(null)
  const fileOpen = view === 'files' && path !== null
  const dock = !narrow && (dockWanted ?? !fileOpen)
  const views = [
    ...(narrow && sessionId ? [{ value: 'live', label: 'Live' }] : []),
    ...(paneAgent && !narrow ? [{ value: 'files', label: fileCount > 0 ? `Files ${fileCount}` : 'Files' }] : []),
    ...(job ? [{ value: 'brief', label: settled ? 'Report' : 'Brief and events' }] : []),
    ...(job?.taskId ? [{ value: 'all', label: 'All details' }] : []),
  ]

  // Under a question the transcript keeps a readable height, and the two scroll together.
  const least = detail?.blocked ? (narrow ? 440 : 320) : 0
  const live = (
    <Stack gap="xs" h="100%" style={{ minHeight: 0, overflowY: least ? 'auto' : undefined }}>
      {detail?.blocked && (
        <Paper withBorder p="xs" className={classes.wholeQuestion}
          style={{ flexShrink: 0, borderLeft: '3px solid var(--mantine-color-danger-5)' }}>
          <BlockedQuestionCard detail={detail} variant="compact" />
        </Paper>
      )}
      {sessionId ? (
        <Box style={{ flex: `1 0 ${least}px`, minHeight: least, height: least, display: 'flex', flexDirection: 'column' }}>
          <SessionTranscriptPanel key={sessionId} sessionId={sessionId} withComposer={worker.canMessage} composerCollapsed fitHeight
            task={taskTarget} {...liveSessionOf(worker)} />
        </Box>
      ) : (
        <Text size="sm" c="dimmed" ta="center" py="lg" data-testid="job-worker-state">{emptyLine(worker)}</Text>
      )}
    </Stack>
  )

  const brief = <ScrollArea h="100%">{query.isLoading ? <Loader size="sm" /> : <Brief job={job} detail={detail} />}</ScrollArea>
  const body = view === 'files' && paneAgent
    ? (
      <Stack gap="xs" h="100%">
        <Box className={fileOpen ? undefined : classes.treeOnly}
          style={{ flex: fileOpen || !job ? '1 1 0' : '0 0 42%', minHeight: 0, overflow: 'auto' }}>
          <FilesReviewPanel key={paneAgent.id} agentId={paneAgent.id} heights={HEIGHTS} layout="sidebar"
            selection={{ selectedPath: path, view: mode, select: (next) => { setPath(next); setMode(null) }, setView: setMode }} />
        </Box>
        {!fileOpen && job && <Paper withBorder p="sm" style={{ flex: 1, minHeight: 0 }}>{brief}</Paper>}
      </Stack>
    )
    : (
      <Paper withBorder p={narrow ? 6 : 'sm'} h="100%">
        {view === 'live' && narrow ? live
          : view === 'all' && job?.taskId ? <ScrollArea h="100%"><TaskDetailBody taskId={job.taskId} onClose={onBack} /></ScrollArea>
            : brief}
      </Paper>
    )

  return (
    <Stack gap="xs" h="100%" style={{ minHeight: 0, minWidth: 0 }} data-testid="job-pane">
      <Head job={job} agent={paneAgent} workerName={job ? worker.name : null} detail={detail} now={now} narrow={narrow} onBack={onBack} onOpenFull={onOpenFull} />
      <Group align="stretch" gap="xs" wrap="nowrap" style={{ flex: 1, minHeight: 0 }}>
        <Stack gap={6} style={{ flex: 1, minWidth: 0, minHeight: 0 }}>
          <Group justify="space-between" wrap="nowrap" style={{ flexShrink: 0 }}>
            {views.length > 1 && <SegmentedControl size="xs" value={view} onChange={(v) => setPicked(v as View)} data={views}
              aria-label="What to show" />}
            <Group gap={8} wrap="nowrap" ml="auto">
              {job?.item.source === 'Card' && (
                <Anchor component="button" size="xs" onClick={onOpenFull}>
                  <Group gap={4} wrap="nowrap"><TbListDetails size={13} />Open card</Group>
                </Anchor>
              )}
              {fileOpen && (
                <Anchor component="button" size="xs" onClick={() => setPath(null)}>
                  <Group gap={4} wrap="nowrap"><TbX size={13} />Close file</Group>
                </Anchor>
              )}
              {!narrow && (
                <Tooltip label={dock ? 'Hide the live side' : 'Show the live side'} withArrow>
                  <ActionIcon variant="subtle" color="gray" size={24} aria-pressed={dock}
                    aria-label={dock ? 'Hide the live side' : 'Show the live side'}
                    onClick={() => setDockWanted(!dock)}>
                    <TbLayoutSidebarRight size={16} />
                  </ActionIcon>
                </Tooltip>
              )}
            </Group>
          </Group>
          <Box style={{ flex: 1, minHeight: 0 }}>{body}</Box>
        </Stack>
        {dock && (
          <Paper withBorder w={400} p="xs" style={{ flexShrink: 0, minHeight: 0, display: 'flex', flexDirection: 'column' }}
            data-testid="home-dock">
            <Group justify="space-between" wrap="nowrap" pb={4} style={{ flexShrink: 0 }}>
              <Text size="xs" tt="uppercase" fw={700} c="dimmed">{settled ? 'What it did' : 'Live'}</Text>
              <ReportBugButton agentId={paneAgent?.id} sessionId={sessionId ?? undefined} />
            </Group>
            <Box style={{ flex: 1, minHeight: 0 }}>{live}</Box>
          </Paper>
        )}
      </Group>
    </Stack>
  )
}

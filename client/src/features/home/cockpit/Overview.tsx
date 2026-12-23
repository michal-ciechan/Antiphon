import { Anchor, Box, Button, Group, Paper, SimpleGrid, Stack, Text, Tooltip, UnstyledButton } from '@mantine/core'
import { useMemo, useState, type ReactNode } from 'react'
import { TbCpu, TbDatabase, TbDeviceDesktop, TbHammer, TbPlayerPlay, TbServer } from 'react-icons/tb'
import { Link } from 'react-router'
import type { AgentSummaryDto } from '../../../api/agents'
import { useAgentTask, usePipeline, type AgentTaskDetailDto } from '../../../api/agentTasks'
import { useAttention, type AttentionItemDto } from '../../../api/attention'
import { useHosts, useHostStats, type HostBudgetDto, type HostStats } from '../../../api/hosts'
import { groupOf, isStandingRecovery, keyOf, targetOf, visualOf } from '../../attention/attentionVisuals'
import { BlockedQuestionCard } from '../../delegations/BlockedQuestionCard'
import { displayRunner } from '../../delegations/placementModel'
import { formatCost } from '../../delegations/taskVisuals'
import { firstSentence } from '../awayDelta'
import { ago, lastCheck, purposeOf, readTarget, type Job } from './cockpitModel'
import classes from './cockpit.module.css'
import { AgentFacts, ContextShare, FactLine, Fact, JobClock, JobFacts, Meter, StateMark } from './JobFacts'
import { ROLE } from './jobVisuals'
import { useTaskDetails, type CockpitWork } from './useCockpitWork'

export function Panel({ title, note, to, children }: { title: string; note?: ReactNode; to?: string; children: ReactNode }) {
  return (
    <Paper withBorder p="xs" component="section" aria-label={title} style={{ minWidth: 0 }}>
      <Group justify="space-between" wrap="nowrap" mb={4}>
        <Group gap={8} wrap="nowrap">
          <Text size="xs" tt="uppercase" fw={700} c="dimmed">{title}</Text>
          {note && <Text size="xs" c="dimmed" component="div">{note}</Text>}
        </Group>
        {to && <Anchor component={Link} to={to} size="xs" c="dimmed">open</Anchor>}
      </Group>
      {children}
    </Paper>
  )
}

const line = { borderTop: '1px solid var(--mantine-color-default-border)' }

function QuestionRow({ job, first, onJob }: { job: Job; first: boolean; onJob: (job: Job) => void }) {
  const [open, setOpen] = useState(first)
  const detail = useAgentTask(open ? job.taskId : null)
  const answerable = job.item.humanReason === 'Question' && job.taskId !== null
  return (
    <Box py={6} style={first ? undefined : line}>
      <Group gap={8} wrap="nowrap" align="flex-start">
        <StateMark job={job} />
        <Box style={{ flex: 1, minWidth: 0 }}>
          <UnstyledButton onClick={() => onJob(job)} w="100%"><Text size="sm" fw={600} truncate>{job.item.title}</Text></UnstyledButton>
          <FactLine><JobFacts job={job} /></FactLine>
          {answerable && open && detail.data?.blocked
            ? <Box mt={6} className={classes.wholeQuestion}><BlockedQuestionCard detail={detail.data} variant="compact" /></Box>
            : job.question && <Text size="xs" mt={2} lineClamp={3} c="gray.4">{job.question}</Text>}
        </Box>
        {answerable
          ? <Button size="compact-xs" variant={open ? 'subtle' : 'light'} onClick={() => setOpen(!open)}>{open ? 'Fold' : 'Answer'}</Button>
          : <Button size="compact-xs" variant="light" onClick={() => onJob(job)}>
            {job.item.humanReason === 'Decision' ? 'Decide' : 'Look'}
          </Button>}
      </Group>
    </Box>
  )
}

function NowRow({ job, detail, now, onJob, first }: { job: Job; detail?: AgentTaskDetailDto; now: number; onJob: (job: Job) => void;
  first: boolean }) {
  const check = lastCheck(detail)
  return (
    <UnstyledButton className={classes.row} onClick={() => onJob(job)} w="100%" px={6} py={5} style={first ? undefined : line}
      aria-label={`Open ${job.item.title}`}>
      <Group gap={8} wrap="nowrap" align="flex-start">
        <StateMark job={job} />
        <Box style={{ flex: 1, minWidth: 0 }}>
          <Text size="sm" fw={500} truncate lh={1.35}>{job.item.title}</Text>
          <Text size="xs" c="gray.4" truncate title={check?.text}>
            {check ? <>{check.text} <Text span inherit c="dimmed">{ago(check.at, now)} ago</Text></> : 'No check-in yet.'}
          </Text>
          <FactLine>
            <JobFacts job={job} short />
            {job.agent?.liveSession?.contextFullness != null && <ContextShare full={job.agent.liveSession.contextFullness} />}
          </FactLine>
        </Box>
        <JobClock job={job} />
      </Group>
    </UnstyledButton>
  )
}

function StandingRow({ agent, onAgent }: { agent: AgentSummaryDto; onAgent: (id: string) => void }) {
  return (
    <UnstyledButton className={classes.row} onClick={() => onAgent(agent.id)} w="100%" px={6} py={5} style={line}
      aria-label={`Open agent ${agent.name}`}>
      <Group gap={8} wrap="nowrap" align="flex-start">
        <Box c="active.4" display="inline-flex" role="img" aria-label="Working now"><TbPlayerPlay size={16} /></Box>
        <Box style={{ flex: 1, minWidth: 0 }}>
          <Text size="sm" fw={500} truncate lh={1.35}>{purposeOf(agent)}</Text>
          <FactLine><AgentFacts agent={agent} words /></FactLine>
        </Box>
      </Group>
    </UnstyledButton>
  )
}

function DoneRow({ job, detail, onJob, first }: { job: Job; detail?: AgentTaskDetailDto; onJob: (job: Job) => void; first: boolean }) {
  const says = job.item.state === 'Failed' ? detail?.failureReason : (detail?.result ?? job.item.terminalReason)
  const read = readTarget(job.item)
  return (
    <Box py={4} style={first ? undefined : line}>
      <Group gap={8} wrap="nowrap" align="flex-start">
        <StateMark job={job} />
        <Box style={{ flex: 1, minWidth: 0 }}>
          <UnstyledButton onClick={() => onJob(job)} w="100%">
            <Text size="sm" fw={job.unread ? 700 : 500} truncate lh={1.35}>{job.item.title}</Text>
          </UnstyledButton>
          <Text size="xs" c="dimmed" lineClamp={2}>
            {firstSentence(says ?? null) ?? 'No report.'}{read && <> <Anchor component={Link} to={read} size="xs">Read</Anchor></>}
          </Text>
        </Box>
        <Text size="xs" c="dimmed" style={{ whiteSpace: 'nowrap' }}>{job.time?.short}{job.cost ? `, ${formatCost(job.cost)}` : ''}</Text>
      </Group>
    </Box>
  )
}

function Load({ icon, says, share, value }: { icon: typeof TbCpu; says: string; share: number | null; value: string }) {
  const color = share === null ? 'gray.6' : share >= 0.9 ? 'danger.5' : share >= 0.75 ? 'warning.5' : 'active.5'
  return (
    <Tooltip label={says} withArrow openDelay={250}>
      <Box style={{ minWidth: 0 }}>
        <Group gap={4} wrap="nowrap" justify="space-between">
          <Fact icon={icon} says={says} /><Text size="xs" c="dimmed">{value}</Text>
        </Group>
        <Meter share={share ?? 0} width="100%" color={color} />
      </Box>
    </Tooltip>
  )
}

function HostRow({ id, budget, stats, first }: { id: string; budget?: HostBudgetDto; stats?: HostStats; first: boolean }) {
  const name = displayRunner(id)
  const off = budget ? !budget.available : stats?.state === 'offline'
  const now = stats?.current
  const memory = now?.memoryUsedBytes != null && now.memoryTotalBytes ? now.memoryUsedBytes / now.memoryTotalBytes : null
  const builds = stats?.antiphon.buildSlots
  const inFlight = budget?.inFlight ?? stats?.antiphon.tasksInFlight ?? 0
  const limit = budget?.effectiveLimit ?? null
  const Icon = name === 'Desktop' ? TbDeviceDesktop : TbServer
  return (
    <Box py={5} style={first ? undefined : line}>
      <Group gap={6} wrap="nowrap" justify="space-between" mb={off ? 0 : 3}>
        <Group gap={6} wrap="nowrap" c={off ? 'dimmed' : undefined}><Icon size={14} /><Text size="sm" fw={500}>{name}</Text></Group>
        <Text size="xs" c={off ? 'danger.4' : limit !== null && inFlight >= limit ? 'warning.5' : 'dimmed'}>
          {off ? (budget?.reason ?? stats?.reason ?? 'Offline')
            : `${inFlight} of ${limit ?? 'any number of'} jobs${limit !== null && inFlight >= limit ? ', full' : ''}`}
        </Text>
      </Group>
      {!off && (
        <SimpleGrid cols={3} spacing={10}>
          <Load icon={TbCpu} says="Processor in use" share={now?.cpuPercent != null ? now.cpuPercent / 100 : null}
            value={now?.cpuPercent != null ? `${Math.round(now.cpuPercent)}%` : '?'} />
          <Load icon={TbDatabase} says="Memory in use" share={memory} value={memory !== null ? `${Math.round(memory * 100)}%` : '?'} />
          <Load icon={TbHammer} says={`Builds running${builds?.waiters ? `, ${builds.waiters} waiting` : ''}`}
            share={builds && builds.budget > 0 ? builds.occupied / builds.budget : null}
            value={builds ? `${builds.occupied}/${builds.budget}${builds.waiters ? ` +${builds.waiters}` : ''}` : '?'} />
        </SimpleGrid>
      )}
    </Box>
  )
}

export function HostsPanel() {
  const budgets = useHosts()
  const stats = useHostStats()
  const ids = [...new Set([...(budgets.data ?? []).map((b) => b.hostId), ...(stats.data ?? []).map((s) => s.hostId)])]
  if (ids.length === 0) return null
  return (
    <Panel title="Hosts" to="/hosts">
      {ids.map((id, i) => (
        <HostRow key={id} id={id} first={i === 0} budget={budgets.data?.find((b) => b.hostId === id)}
          stats={stats.data?.find((s) => s.hostId === id)} />
      ))}
    </Panel>
  )
}

function StagesPanel() {
  const pipeline = usePipeline()
  const stages = (pipeline.data?.stages ?? []).filter((s) => s.inFlightCount + s.queued.length + s.blocked.length + s.ready.length > 0)
  if (stages.length === 0) return null
  const cell = (n: number,
    color?: string) => <td className={n === 0 ? classes.none : undefined} style={n > 0 && color ? { color } : undefined}>{n}</td>
  return (
    <Panel title="By stage" to="/orchestrator?tab=pipeline"
      note={`all projects, ${pipeline.data!.inFlightAgainstCap} of ${pipeline.data!.maxConcurrentTasks} places used`}>
      <table className={classes.table}>
        <thead><tr><th>Stage</th><th>Running</th><th>Waiting</th><th>Asking</th><th>Ready</th></tr></thead>
        <tbody>
          {stages.map((stage) => {
            const { icon: Icon, name } = ROLE[stage.role]
            return (
              <tr key={stage.role}>
                <td><Group gap={6} wrap="nowrap"><Icon size={13} />{name}</Group></td>
                <td className={stage.inFlightCount === 0 ? classes.none : undefined}>
                  {stage.inFlightCount}{stage.recommendedInFlight != null && <Text span inherit c="dimmed">
                    /{stage.recommendedInFlight}
                  </Text>}
                </td>
                {cell(stage.queued.length)}
                {cell(stage.blocked.length, 'var(--mantine-color-danger-4)')}
                {cell(stage.ready.length, 'var(--mantine-color-success-4)')}
              </tr>
            )
          })}
        </tbody>
      </table>
    </Panel>
  )
}

function OddRow({ item, now, first }: { item: AttentionItemDto; now: number; first: boolean }) {
  const look = visualOf(item.kind)
  return (
    <Box component={Link} to={targetOf(item) ?? '/attention'} className={classes.row} display="block" px={6} py={4} c="inherit"
      style={{ textDecoration: 'none', ...(first ? {} : line) }}>
      <Group gap={8} wrap="nowrap" align="flex-start">
        <Tooltip label={look.hint} multiline w={260} withArrow>
          <Box c={`${look.color}.4`} display="inline-flex" pt={2}><look.icon size={15} /></Box>
        </Tooltip>
        <Box style={{ flex: 1, minWidth: 0 }}>
          <Text size="sm" fw={500} truncate lh={1.35}>{item.title}</Text>
          <Text size="xs" c="dimmed" lineClamp={2}>{item.headline}</Text>
        </Box>
        {item.sinceUtc && <Text size="xs" c="dimmed">{ago(item.sinceUtc, now)}</Text>}
      </Group>
    </Box>
  )
}

const DAY = 24 * 60 * 60 * 1000

/** What fills the page while nothing is chosen: questions to answer here, what every agent does now, hosts, and what just finished. */
export function Overview({ work, onJob, onAgent }: { work: CockpitWork; onJob: (job: Job) => void; onAgent: (id: string) => void }) {
  const { jobs, agents, now } = work
  const attention = useAttention()
  const finished = useMemo(
    () => jobs.Done.filter((job) => now - Date.parse(job.task?.completedAt ?? job.item.completedAt ?? job.item.updatedAt) < DAY),
    [jobs.Done, now],
  )
  const running = useTaskDetails(jobs.Running.flatMap((job) => job.taskId ?? []).slice(0, 12), 60_000)
  const reports = useTaskDetails(finished.flatMap((job) => job.taskId ?? []).slice(0, 8), false)
  const pinned = new Set(work.allAgents.filter((a) => a.standingRecovery).map((a) => a.id))
  const odd = (attention.data?.items ?? []).filter((item) =>
    ['broken', 'suspect'].includes(groupOf(item)) && !(item.agentId && pinned.has(item.agentId) && isStandingRecovery(item)),
  )
  const spent = [...jobs.Running, ...jobs.NeedsHuman, ...finished].reduce((sum, job) => sum + (job.cost ?? 0), 0)
  // Questions first: they can be answered right here.
  const asking = [...jobs.NeedsHuman].sort((a, b) => Number(b.item.humanReason === 'Question') - Number(a.item.humanReason === 'Question'))
  return (
    <Box data-testid="cockpit-overview" style={{ height: '100%', overflowY: 'auto', containerType: 'inline-size' }}>
      <SimpleGrid type="container" cols={{ base: 1, '760px': 2 }} spacing="xs" verticalSpacing="xs" style={{ alignItems: 'start' }}>
        <Stack gap="xs" style={{ minWidth: 0 }}>
          <Panel title="Waiting for you" note={asking.length === 0 ? undefined : asking.length}>
            {asking.length === 0 && <Text size="sm" c="dimmed">Nothing needs you.</Text>}
            {asking.map((job, i) => <QuestionRow key={job.key} job={job} first={i === 0} onJob={onJob} />)}
          </Panel>
          <Panel title="Right now"
            note={`${jobs.Running.length + agents.busy.length} at work, ${formatCost(spent)} on open and today's jobs`}>
            {jobs.Running.length + agents.busy.length === 0 && <Text size="sm" c="dimmed">Nothing running.</Text>}
            {jobs.Running.map((job, i) => (
              <NowRow key={job.key} job={job} detail={job.taskId ? running.get(job.taskId) : undefined} now={now} onJob={onJob}
                first={i === 0} />
            ))}
            {agents.busy.map((agent) => <StandingRow key={agent.id} agent={agent} onAgent={onAgent} />)}
          </Panel>
        </Stack>
        <Stack gap="xs" style={{ minWidth: 0 }}>
          <HostsPanel />
          <StagesPanel />
          {odd.length > 0 && (
            <Panel title="Broken or odd" note={`all projects, ${odd.length}`} to="/attention">
              {odd.slice(0, 6).map((item, i) => <OddRow key={keyOf(item)} item={item} now={now} first={i === 0} />)}
            </Panel>
          )}
          <Panel title="Finished in the last day" note={finished.length} to="/orchestrator?tab=history">
            {finished.length === 0 && <Text size="sm" c="dimmed">Nothing yet.</Text>}
            {finished.slice(0, 8).map((job, i) => (
              <DoneRow key={job.key} job={job} detail={job.taskId ? reports.get(job.taskId) : undefined} onJob={onJob} first={i === 0} />
            ))}
          </Panel>
        </Stack>
      </SimpleGrid>
    </Box>
  )
}

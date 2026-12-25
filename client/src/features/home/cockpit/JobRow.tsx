import { Box, Group, HoverCard, Stack, Text, UnstyledButton } from '@mantine/core'
import type { ReactNode } from 'react'
import { TbAlertTriangle, TbMoon, TbPlayerPlay } from 'react-icons/tb'
import type { AgentSummaryDto } from '../../../api/agents'
import { ago, placeOf, purposeOf, type Job } from './cockpitModel'
import classes from './cockpit.module.css'
import { AgentFacts, FactLine, JobClock, JobFacts, JobMeter, StateMark } from './JobFacts'
import { JobMenu } from './JobMenu'
import { ROLE, stateLook } from './jobVisuals'

const TONE: Record<string, string | undefined> = { Question: 'danger', Decision: 'danger', Gate: 'warning', Review: 'warning' }

function Unread() {
  return <Box component="span" c="violet.4" mr={4} role="img" aria-label="Not read yet">●</Box>
}

/** Everything about a job that the two lines leave out or cut short. */
function JobCard({ job }: { job: Job }) {
  const { item, task, agent } = job
  const line = (label: string, value: ReactNode) => value && (
    <Group key={label} gap={8} wrap="nowrap" align="baseline">
      <Text size="xs" c="dimmed" w={62} style={{ flexShrink: 0 }}>{label}</Text>
      <Text size="xs" style={{ minWidth: 0, overflowWrap: 'anywhere' }}>{value}</Text>
    </Group>
  )
  return (
    <Stack gap={3}>
      <Text size="sm" fw={600}>{item.title}</Text>
      {line('State', stateLook(job).says)}
      {line('Id', `${item.identifier}${item.source === 'Card' ? '' : task?.cardIdentifier ? `, for ${task.cardIdentifier}` : ', no card'}`)}
      {line('Work', job.role && ROLE[job.role].name)}
      {line('Agent', agent?.name ?? task?.agentName ?? item.worker?.agentName)}
      {line('Model', job.model)}
      {line('Host', job.host && `${job.host}${job.platform ? `, ${job.platform}` : ''}`)}
      {line('Time', job.time?.line)}
      {line('Rated', item.urgentSince && item.effectiveUrgency !== 'Normal'
        ? `${item.effectiveUrgency} since ${ago(item.urgentSince, Date.parse(item.updatedAt))}` : null)}
      {line('Waits', job.waits?.line)}
      {line('Watch out', job.liveness?.headline)}
      {line('Branch', task?.worktreeBranch)}
      {line('Closed', item.terminalReason)}
      {job.question && <Text size="xs" fs="italic" lineClamp={6} mt={2}>{job.question}</Text>}
    </Stack>
  )
}

/** One job in two lines: what it is, then the facts as icons. A job that asks something gets a third with the question. */
export function JobRow({ job, chosen, onChoose, onOpenFull }: { job: Job; chosen: boolean; onChoose: () => void; onOpenFull: () => void }) {
  return (
    <HoverCard position="right-start" width={340} shadow="lg" openDelay={600} closeDelay={60} withinPortal>
      <HoverCard.Target>
        <Box className={classes.row} data-tone={job.item.humanReason ? TONE[job.item.humanReason] : undefined}
          data-chosen={chosen || undefined}
          data-testid={`job-row-${job.key}`}>
          <UnstyledButton className={classes.press} onClick={onChoose} aria-pressed={chosen}
            aria-label={`Open ${job.item.identifier}: ${job.item.title}`}>
            <Box pt={2}><StateMark job={job} /></Box>
            <Box style={{ flex: 1, minWidth: 0 }}>
              <Group gap={6} wrap="nowrap" justify="space-between">
                <Text size="sm" fw={500} truncate lh={1.35}>{job.unread && <Unread />}{job.item.title}</Text>
                <JobClock job={job} bar={false} />
              </Group>
              <Group gap={6} wrap="nowrap" justify="space-between">
                <FactLine><JobFacts job={job} short /></FactLine><JobMeter job={job} width={30} />
              </Group>
              {job.question && <Text size="xs" fs="italic" c="gray.4" truncate>{job.question}</Text>}
            </Box>
          </UnstyledButton>
          <Box className={classes.menu}><JobMenu job={job} onOpenFull={onOpenFull} /></Box>
        </Box>
      </HoverCard.Target>
      <HoverCard.Dropdown p="xs"><JobCard job={job} /></HoverCard.Dropdown>
    </HoverCard>
  )
}

/** An agent without a job in the lists, led by what it is for. */
export function AgentRow({ agent, chosen, onChoose }: { agent: AgentSummaryDto; chosen: boolean; onChoose: () => void }) {
  const place = placeOf(agent)
  const Icon = place === 'trouble' ? TbAlertTriangle : place === 'busy' ? TbPlayerPlay : TbMoon
  const says = place === 'trouble' ? agent.status
    : agent.working ? 'Working now' : agent.status === 'WaitingForHumanReview' ? 'Ready for your review'
    : agent.liveSession ? 'Open and waiting for a message' : 'Not running'
  return (
    <Box className={classes.row} data-tone={place === 'trouble' ? 'danger' : undefined} data-chosen={chosen || undefined}>
      <UnstyledButton className={classes.press} onClick={onChoose} aria-pressed={chosen} aria-label={`Select agent ${agent.name}`}>
        <Box pt={2} c={place === 'trouble' ? 'danger.4' : place === 'busy' ? 'active.4' : agent.liveSession ? 'success.5' : 'gray.6'}
          title={says}>
          <Icon size={16} />
        </Box>
        <Box style={{ flex: 1, minWidth: 0 }}>
          <Text size="sm" fw={500} truncate lh={1.35} title={purposeOf(agent)}>{purposeOf(agent)}</Text>
          <FactLine><AgentFacts agent={agent} /></FactLine>
        </Box>
        {place === 'trouble' && <Text size="xs" c="danger.4">{agent.status.toLowerCase()}</Text>}
      </UnstyledButton>
    </Box>
  )
}

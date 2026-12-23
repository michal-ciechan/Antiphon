import { Box, Group, Loader, Text, Tooltip } from '@mantine/core'
import { Fragment, type ReactNode } from 'react'
import type { IconType } from 'react-icons'
import { TbArrowBigUpLine, TbDeviceDesktop, TbFlame, TbFlag, TbHourglass, TbRobot, TbServer } from 'react-icons/tb'
import type { AgentSummaryDto } from '../../../api/agents'
import { displayIdentifier } from '../../../shared/cardIdentifier'
import { visualOf } from '../../attention/attentionVisuals'
import { formatCost, tierAlias, TIER_VISUALS } from '../../delegations/taskVisuals'
import type { Job } from './cockpitModel'
import { KIND, ROLE, stateLook } from './jobVisuals'

export function Tip({ says, shrinks = false, children }: { says: ReactNode; shrinks?: boolean; children: ReactNode }) {
  return (
    <Tooltip label={says} withArrow openDelay={250} multiline maw={280}>
      <Box component="span"
        style={{ display: 'inline-flex', alignItems: 'center', gap: 3, flexShrink: shrinks ? 1 : 0, minWidth: shrinks ? 14 : undefined }}>
        {children}
      </Box>
    </Tooltip>
  )
}

/** An icon with its meaning on hover. `shrinks` lets a long word give way when the line is full. */
export function Fact({ icon: Icon, says, color = 'dimmed', shrinks = false, children }: {
  icon: IconType
  says: string
  color?: string
  shrinks?: boolean
  children?: ReactNode
}) {
  return (
    <Tip says={says} shrinks={shrinks}>
      <Box component="span" c={color} display="inline-flex" aria-label={says} role="img" style={{ flexShrink: 0 }}><Icon size={14} /></Box>
      {children != null && <Text span size="xs" c="dimmed" truncate={shrinks || undefined}>{children}</Text>}
    </Tip>
  )
}

export function StateMark({ job, size = 16 }: { job: Job; size?: number }) {
  const look = stateLook(job)
  return (
    <Tooltip label={look.says} withArrow openDelay={250}>
      <Box component="span" c={look.color} role="img" aria-label={look.says}
        style={{ display: 'inline-flex', width: size, height: size, flexShrink: 0 }}>
        {look.spins ? <Loader size={size - 3} color="active.4" m="auto" /> : <look.icon size={size} />}
      </Box>
    </Tooltip>
  )
}

const HostIcon = (host: string) => (host === 'Desktop' ? TbDeviceDesktop : TbServer)

/** Kind, model, host and cost as icons with their words on hover. `words` spells the icons out; `short` keeps a warning to its icon. */
export function JobFacts({ job, words = false, short = false }: { job: Job; words?: boolean; short?: boolean }) {
  const { item, kind, level, model, role, host, liveness, waits, task } = job
  const live = liveness ? visualOf(liveness.kind) : null
  const urgent = item.effectiveUrgency && item.effectiveUrgency !== 'Normal' ? item.effectiveUrgency : null
  const important = item.importance && item.importance !== 'Normal' ? item.importance : null
  const card = item.source === 'Card' ? item.identifier : task?.cardIdentifier
  return (
    <>
      {card && <Text span size="xs" c="dimmed" ff="monospace" style={{ flexShrink: 0 }}>{displayIdentifier(card)}</Text>}
      {role && <Fact icon={ROLE[role].icon} says={`Kind of work: ${ROLE[role].name}`} color="gray.4">
        {words ? ROLE[role].name : undefined}
      </Fact>}
      {kind && level && (
        <Tip says={`${KIND[kind].name}, ${level} model: ${model}${item.escalatedFrom
          ? `, moved up from ${tierAlias(item.escalatedFrom, kind)}` : ''}`}>
          <Mark icon={KIND[kind].icon} color={KIND[kind].color} />
          <Text span size="xs" c={level === 'Low' ? 'dimmed' : 'violet.3'} fw={TIER_VISUALS[level].rank === 0 ? 700 : 500}>{model}</Text>
          {(item.escalatedFrom ?? task?.escalatedFrom) && <Mark icon={TbArrowBigUpLine} color="warning.5" />}
        </Tip>
      )}
      {host && <Fact icon={HostIcon(host)} says={`Host: ${host}${job.platform ? `, ${job.platform}` : ''}`} color="gray.4">
        {words || host !== 'Desktop' ? host : undefined}
      </Fact>}
      {job.cost != null && job.cost > 0 && <Tip says="Cost so far"><Text span size="xs" c="dimmed">{formatCost(job.cost)}</Text></Tip>}
      {important && (
        <Fact icon={TbFlag} says={`Importance: ${important}`} color={important === 'Low' ? 'gray.6' : 'warning.5'}>
          {words ? important : undefined}
        </Fact>
      )}
      {urgent && <Fact icon={TbFlame} says={`Urgency: ${urgent}`} color={urgent === 'Now' ? 'danger.4' : 'warning.5'}>
        {words ? urgent : undefined}
      </Fact>}
      {live && <Fact icon={live.icon} says={liveness!.headline || live.hint} color={`${live.color}.5`} shrinks={!short}>
        {short ? undefined : live.label}
      </Fact>}
      {waits && <Fact icon={TbHourglass} says={waits.line} shrinks>{waits.short}</Fact>}
    </>
  )
}

function Mark({ icon: Icon, color }: { icon: IconType; color: string }) {
  return <Box component="span" c={color} display="inline-flex"><Icon size={14} /></Box>
}

const isLate = (job: Job) => (job.time?.used ?? 0) > 1

/** How much of the expected time is used. */
export function JobMeter({ job, width }: { job: Job; width: number }) {
  if (job.time?.used == null) return null
  return (
    <Tooltip label={job.time.line} withArrow openDelay={250}>
      <Box py={6} style={{ flexShrink: 0 }}>
        <Meter share={job.time.used} width={width} color={isLate(job) ? 'warning.6' : 'active.5'} />
      </Box>
    </Tooltip>
  )
}

/** Time so far, with a thin bar for how much of the expected time is used. */
export function JobClock({ job, width = 44, bar = true }: { job: Job; width?: number; bar?: boolean }) {
  if (!job.time) return null
  const { used, short, line } = job.time
  const late = isLate(job)
  return (
    <Tooltip label={line} withArrow openDelay={250}>
      <Box style={{ flexShrink: 0, textAlign: 'right' }}>
        <Text size="xs" c={late ? 'warning.5' : 'dimmed'} style={{ fontVariantNumeric: 'tabular-nums', whiteSpace: 'nowrap' }}>
          {short}
        </Text>
        {bar && used !== null && <Meter share={used} width={width} color={late ? 'warning.6' : 'active.5'} />}
      </Box>
    </Tooltip>
  )
}

export function Meter({ share, width, color }: { share: number; width: number | string; color: string }) {
  return (
    <Box h={3} w={width} bg="dark.4" style={{ borderRadius: 2, overflow: 'hidden', marginLeft: 'auto' }}>
      <Box h="100%" w={`${Math.min(100, Math.max(0, share * 100))}%`} bg={color} />
    </Box>
  )
}

/** The same line for an agent with no job in the lists. */
export function AgentFacts({ agent, words = false }: { agent: AgentSummaryDto; words?: boolean }) {
  const kind = agent.liveSession?.agentKind ?? 'ClaudeCode'
  const full = agent.liveSession?.contextFullness
  const facts: ReactNode[] = [
    <Fact key="name" icon={TbRobot} says={`Agent ${agent.name}`} color="gray.4">{agent.name}</Fact>,
    <Tip key="model" says={`${KIND[kind].name}, ${agent.modelLevel} model`}>
      <Mark icon={KIND[kind].icon} color={KIND[kind].color} />
      {words && <Text span size="xs" c="violet.3">{tierAlias(agent.modelLevel, kind)}</Text>}
    </Tip>,
  ]
  if (full != null) facts.push(<ContextShare key="context" full={full} />)
  if (agent.queueLength > 0) facts.push(<Fact key="queue" icon={TbHourglass} says={`${agent.queueLength} cards queued for it`}>
    {agent.queueLength}
  </Fact>)
  return <>{facts.map((fact, i) => <Fragment key={i}>{fact}</Fragment>)}</>
}

export function ContextShare({ full }: { full: number }) {
  const percent = Math.round(full * 100)
  return (
    <Tip says={`Its memory is ${percent}% full${percent >= 80 ? '; it will shorten the conversation soon' : ''}`}>
      <Text span size="xs" c={percent >= 90 ? 'danger.4' : percent >= 80 ? 'warning.5' : 'dimmed'}>{percent}%</Text>
    </Tip>
  )
}

export function FactLine({ children }: { children: ReactNode }) {
  return <Group gap={7} wrap="nowrap" style={{ overflow: 'hidden', minWidth: 0 }}>{children}</Group>
}

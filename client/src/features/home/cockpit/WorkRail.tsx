import { Anchor, Badge, Box, Collapse, Group, Loader, SegmentedControl, Stack, Text, UnstyledButton } from '@mantine/core'
import { useLocalStorage } from '@mantine/hooks'
import type { ReactNode } from 'react'
import { TbChevronDown, TbChevronRight } from 'react-icons/tb'
import { Link } from 'react-router'
import type { HomeTaskGroup } from '../../../api/homeTasks'
import { GROUP_LABEL, GROUP_ORDER } from '../tasks/homeTasksModel'
import type { Job } from './cockpitModel'
import classes from './cockpit.module.css'
import { AgentRow, JobRow } from './JobRow'
import type { CockpitWork } from './useCockpitWork'

export type Scope = 'project' | 'all'

function Section({ id, title, count, folded = false, children }: { id: string; title: string; count: number; folded?: boolean;
  children: ReactNode }) {
  const [open, setOpen] = useLocalStorage<boolean>({ key: `antiphon-cockpit-open-${id}`, defaultValue: !folded })
  return (
    <Box component="section" id={`work-${id}`} aria-label={title} data-testid={`work-${id}`}>
      <UnstyledButton className={classes.heading} onClick={() => setOpen(!open)} aria-expanded={open}>
        <Text size="xs" tt="uppercase" fw={700} c="dimmed">{title}</Text>
        <Badge size="xs" variant="default">{count}</Badge>
        <Box ml="auto" c="dimmed" display="inline-flex">{open ? <TbChevronDown size={13} /> : <TbChevronRight size={13} />}</Box>
      </UnstyledButton>
      <Collapse in={open}>{children}</Collapse>
    </Box>
  )
}

const MORE: Partial<Record<HomeTaskGroup, string>> = {
  Review: '/orchestrator?tab=delegations', Next: '/orchestrator?tab=delegations', Done: '/orchestrator?tab=history',
}

/** Every job and agent in one list: what needs a person first, then what runs, waits and is done; idle agents are folded at the end. */
export function WorkRail({ work, scope, onScope, projectLabel, chosen, onJob, onAgent, onOpenFull }: {
  work: CockpitWork
  scope: Scope
  /** Without these the list shows every project and offers no choice. */
  onScope?: (scope: Scope) => void
  projectLabel?: string
  chosen: { job: string | null; agent: string | null }
  onJob: (job: Job) => void
  onAgent: (id: string) => void
  onOpenFull: (job: Job) => void
}) {
  const { jobs, hidden, agents } = work
  const agentRows = (list: typeof agents.idle) => list.map((agent) => (
    <AgentRow key={agent.id} agent={agent} chosen={chosen.agent === agent.id && !chosen.job} onChoose={() => onAgent(agent.id)} />
  ))
  return (
    <Stack gap={0} style={{ minHeight: 0, flex: 1 }}>
      {onScope && (
        <SegmentedControl size="xs" fullWidth value={scope} onChange={(v) => onScope(v as Scope)} aria-label="Whose work to show" mb={4}
          data={[{ value: 'project', label: projectLabel ?? 'This project' }, { value: 'all', label: 'All projects' }]} />
      )}
      {work.state === 'loading' && <Loader size="sm" m="sm" />}
      {work.state === 'failed' && <Text size="sm" c="dimmed" p="xs">Tasks are unavailable. The server did not answer for them.</Text>}
      <Box style={{ minHeight: 0, flex: 1, overflowY: 'auto', overflowX: 'hidden' }}>
        {work.state === 'ready' && GROUP_ORDER.map((group) => {
          const rows = jobs[group]
          const more = group === 'NeedsHuman' || group === 'Running' ? 0 : hidden[group]
          const extra = group === 'NeedsHuman' ? agents.trouble : group === 'Running' ? agents.busy : []
          const count = rows.length + more + extra.length
          if (count === 0 && group !== 'NeedsHuman' && group !== 'Running') return null
          return (
            <Section key={group} id={group} title={GROUP_LABEL[group]} count={count}>
              {count === 0 && <Text size="xs" c="dimmed" px={6}>{group === 'NeedsHuman' ? 'Nothing needs you.' : 'Nothing running.'}</Text>}
              {rows.map((job) => (
                <JobRow key={job.key} job={job} chosen={chosen.job === job.key} onChoose={() => onJob(job)}
                  onOpenFull={() => onOpenFull(job)} />
              ))}
              {agentRows(extra)}
              {more > 0 && <Anchor component={Link} to={MORE[group]!} size="xs" c="dimmed" px={6}>{more} more</Anchor>}
            </Section>
          )
        })}
        {agents.idle.length > 0 && <Section id="idle" title="Idle agents" count={agents.idle.length} folded>
          {agentRows(agents.idle)}
        </Section>}
        <Group gap="md" px={6} py={8}>
          <Anchor component={Link} to="/boards" size="xs" c="dimmed">Board</Anchor>
          <Anchor component={Link} to="/orchestrator?tab=delegations" size="xs" c="dimmed">Delegations</Anchor>
          <Anchor component={Link} to="/agents" size="xs" c="dimmed">Manage agents</Anchor>
        </Group>
      </Box>
    </Stack>
  )
}

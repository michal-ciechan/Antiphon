import { Anchor, Box, Divider, Group, Paper, Stack, Text } from '@mantine/core'
import { useLocalStorage } from '@mantine/hooks'
import { useState, type ReactNode } from 'react'
import { TbArrowLeft } from 'react-icons/tb'
import { Link } from 'react-router'
import type { AgentSummaryDto } from '../../../api/agents'
import type { HomeTaskItemDto } from '../../../api/homeTasks'
import { useSuggestion } from '../../../shared/suggestions'
import { AgentRail } from '../AgentRail'
import { HomeTaskModal } from '../tasks/HomeTaskModal'
import { TasksSection } from '../tasks/TasksSection'
import { JobPane } from './JobPane'
import { Overview } from './Overview'
import { useChosen } from './useChosen'
import { useCockpitWork } from './useCockpitWork'
import { WorkRail, type Scope } from './WorkRail'

/**
 * The cockpit with any of its three waiting changes on: the two-line rows, the overview while nothing is chosen, and the job pane.
 * `files` and `chat` are today's middle and right panes, used where a change is off.
 */
export function Cockpit({ dirKeys, projectLabel, projectAgents, workspaceAgents, defaultAgentId, files, chat }: {
  dirKeys: string[]
  projectLabel: string
  projectAgents: AgentSummaryDto[]
  workspaceAgents: AgentSummaryDto[]
  defaultAgentId: string | null
  files: ReactNode
  chat: ReactNode
}) {
  const rows = useSuggestion('cockpit-rows')
  const overview = useSuggestion('cockpit-overview')
  const opensHere = useSuggestion('cockpit-job')
  const [scope, setScope] = useLocalStorage<Scope>({ key: 'antiphon-cockpit-scope', defaultValue: 'project' })
  const work = useCockpitWork(rows && scope === 'all' ? null : dirKeys, projectAgents)
  const [full, setFull] = useState<HomeTaskItemDto | null>(null)
  const { job, agent, onJob, onAgent, onBack } = useChosen(work, opensHere, setFull)
  const shownAgent = agent?.id ?? (overview || job ? null : defaultAgentId)

  const main = opensHere && (job || agent)
    ? <JobPane key={job?.key ?? agent?.id} job={job} agent={agent} now={work.now} onBack={onBack}
      onOpenFull={() => setFull(job?.item ?? null)} />
    : overview && !agent
      ? <Overview work={work} onJob={onJob} onAgent={onAgent} />
      : (
        <Stack gap={4} h="100%" style={{ minHeight: 0 }}>
          {overview && (
            <Anchor component="button" size="xs" onClick={onBack} style={{ alignSelf: 'flex-start' }}>
              <Group gap={4} wrap="nowrap"><TbArrowLeft size={13} />Overview</Group>
            </Anchor>
          )}
          <Group align="stretch" gap="sm" wrap="nowrap" style={{ flex: 1, minHeight: 0 }}>{files}{chat}</Group>
        </Stack>
      )

  return (
    <Group align="stretch" gap="xs" wrap="nowrap" style={{ flexGrow: 1, minHeight: 0 }}>
      <Paper withBorder p={rows ? 6 : 'xs'} w={rows ? 328 : 300} data-testid="home-rail"
        style={{ flexShrink: 0, display: 'flex', flexDirection: 'column', minHeight: 0 }}>
        {rows ? (
          <WorkRail work={work} scope={scope} onScope={setScope} projectLabel={projectLabel}
            chosen={{ job: job?.key ?? null, agent: shownAgent }}
            onJob={onJob} onAgent={onAgent} onOpenFull={(picked) => setFull(picked.item)} />
        ) : (
          <>
            <Box style={{ flex: '0 0 auto', maxHeight: '33%', display: 'flex', flexDirection: 'column', minHeight: 0 }}>
              <Group justify="space-between" pb={6} style={{ flexShrink: 0 }}>
                <Text size="xs" tt="uppercase" fw={700} c="dimmed">Agents</Text>
                <Anchor component={Link} to="/agents" size="xs" c="dimmed">manage</Anchor>
              </Group>
              <AgentRail agents={workspaceAgents} selectedId={shownAgent} onSelect={onAgent} />
            </Box>
            <Divider my="xs" />
            <TasksSection dirKeys={dirKeys} workspaceAgents={workspaceAgents} onSelectAgent={onAgent} style={{ flex: 1, minHeight: 0 }}
              onOpenItem={opensHere ? (item) => {
                const picked = work.every.find((j) => j.key === item.key)
                if (picked) onJob(picked)
              } : undefined} />
          </>
        )}
      </Paper>
      <Box style={{ flex: 1, minWidth: 0, minHeight: 0 }}>{main}</Box>
      <HomeTaskModal item={full} onClose={() => setFull(null)} />
    </Group>
  )
}

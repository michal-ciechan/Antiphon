import { Box, Group, Paper } from '@mantine/core'
import { useLocalStorage } from '@mantine/hooks'
import { useState } from 'react'
import type { AgentSummaryDto } from '../../../api/agents'
import type { HomeTaskItemDto } from '../../../api/homeTasks'
import { HomeTaskModal } from '../tasks/HomeTaskModal'
import { JobPane } from './JobPane'
import { Overview } from './Overview'
import { useChosen } from './useChosen'
import { useCockpitWork } from './useCockpitWork'
import { WorkRail, type Scope } from './WorkRail'

/** Every job and agent down the left; beside it the overview, or the chosen job or agent with its files and live transcript. */
export function Cockpit({ dirKeys, projectLabel, projectAgents }: {
  dirKeys: string[]
  projectLabel: string
  projectAgents: AgentSummaryDto[]
}) {
  const [scope, setScope] = useLocalStorage<Scope>({ key: 'antiphon-cockpit-scope', defaultValue: 'project' })
  const work = useCockpitWork(scope === 'all' ? null : dirKeys, projectAgents)
  const [full, setFull] = useState<HomeTaskItemDto | null>(null)
  const { job, agent, onJob, onAgent, onBack } = useChosen(work)
  return (
    <Group align="stretch" gap="xs" wrap="nowrap" style={{ flexGrow: 1, minHeight: 0 }}>
      <Paper withBorder p={6} w={328} data-testid="home-rail"
        style={{ flexShrink: 0, display: 'flex', flexDirection: 'column', minHeight: 0 }}>
        <WorkRail work={work} scope={scope} onScope={setScope} projectLabel={projectLabel}
          chosen={{ job: job?.key ?? null, agent: agent?.id ?? null }}
          onJob={onJob} onAgent={onAgent} onOpenFull={(picked) => setFull(picked.item)} />
      </Paper>
      <Box style={{ flex: 1, minWidth: 0, minHeight: 0 }}>
        {job || agent
          ? <JobPane key={job?.key ?? agent?.id} job={job} agent={agent} now={work.now} onBack={onBack}
            onOpenFull={() => setFull(job?.item ?? null)} />
          : <Overview work={work} onJob={onJob} onAgent={onAgent} />}
      </Box>
      <HomeTaskModal item={full} onClose={() => setFull(null)} />
    </Group>
  )
}

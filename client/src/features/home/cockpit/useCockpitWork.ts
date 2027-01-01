import { useInterval } from '@mantine/hooks'
import { useQueries } from '@tanstack/react-query'
import { useMemo, useState } from 'react'
import { useAgentList, type AgentSummaryDto } from '../../../api/agents'
import { agentTaskKeys, useAgentTasks, usePipeline, type AgentTaskDetailDto } from '../../../api/agentTasks'
import { useAttention } from '../../../api/attention'
import { apiGet } from '../../../api/client'
import { useHomeTasks, type HomeTaskGroup } from '../../../api/homeTasks'
import { filterByProject, groupItems } from '../tasks/homeTasksModel'
import { placeOf, toJob, type AgentPlace, type Job } from './cockpitModel'

export interface CockpitWork {
  state: 'loading' | 'failed' | 'ready'
  jobs: Record<HomeTaskGroup, Job[]>
  hidden: { Review: number; Next: number; Done: number }
  /** Agents that have no job in the lists above. */
  agents: Record<AgentPlace, AgentSummaryDto[]>
  every: Job[]
  allAgents: AgentSummaryDto[]
  /** The list of agents was answered, if only with an error, so an agent it lacks is not still on its way. */
  agentsKnown: boolean
  now: number
}

/** Every job and agent of a project, or of all projects when `dirKeys` is null. */
export function useCockpitWork(dirKeys: string[] | null, projectAgents: AgentSummaryDto[]): CockpitWork {
  const homeTasks = useHomeTasks()
  const tasks = useAgentTasks(false, { since: 'default' })
  const agents = useAgentList()
  const attention = useAttention()
  const pipeline = usePipeline()
  const [now, setNow] = useState(() => Date.now())
  useInterval(() => setNow(Date.now()), 30_000, { autoInvoke: true })

  return useMemo(() => {
    const allAgents = agents.data ?? []
    const context = {
      tasks: new Map((tasks.data?.items ?? []).map((task) => [task.id, task])), agents: allAgents,
      attention: attention.data?.items ?? [], pipeline: pipeline.data ?? null, now,
    }
    const items = homeTasks.data?.items ?? []
    const grouped = groupItems(dirKeys ? filterByProject(items, dirKeys) : items)
    const job = (list: typeof items) => list.map((item) => toJob(item, context))
    const jobs = {
      NeedsHuman: job(grouped.NeedsHuman), Running: job(grouped.Running), Review: job(grouped.Review), Next: job(grouped.Next),
        Done: job(grouped.Done),
    }
    const taken = new Set([...jobs.NeedsHuman, ...jobs.Running].map((j) => j.agent?.id))
    const free: CockpitWork['agents'] = { busy: [], trouble: [], idle: [] }
    for (const agent of dirKeys ? projectAgents : allAgents) if (!taken.has(agent.id)) free[placeOf(agent)].push(agent)
    return {
      state: homeTasks.error && !homeTasks.data ? 'failed' : homeTasks.data ? 'ready' : 'loading',
      jobs, hidden: grouped.hidden, agents: free, every: job(items), allAgents, agentsKnown: agents.isFetched, now,
    }
  }, [homeTasks.data, homeTasks.error, tasks.data, agents.data, agents.isFetched, attention.data, pipeline.data, now, dirKeys, projectAgents])
}

/** The full record of a few tasks, shared with the task drawer's cache. */
export function useTaskDetails(ids: string[], everyMs: number | false): Map<string, AgentTaskDetailDto> {
  const results = useQueries({
    queries: ids.map((id) => ({
      queryKey: agentTaskKeys.detail(id), queryFn: () => apiGet<AgentTaskDetailDto>(`/agent-tasks/${id}`), staleTime: 30_000,
        refetchInterval: everyMs,
    })),
  })
  return new Map(results.flatMap((result, i) => (result.data ? [[ids[i], result.data] as const] : [])))
}

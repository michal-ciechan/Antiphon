import { useQueries } from '@tanstack/react-query'
import { useSearchParams } from 'react-router'
import { agentKeys, type AgentDetailDto } from '../../../api/agents'
import { apiGet } from '../../../api/client'
import type { Job } from './cockpitModel'
import type { CockpitWork } from './useCockpitWork'

/** What is chosen lives in the address, so a reload, a link and the Back button keep it. */
export function useChosen(work: CockpitWork) {
  const [params, setParams] = useSearchParams()
  const choose = (next: { job?: string; agent?: string }) => setParams((before) => {
    const after = new URLSearchParams(before)
    after.delete('job')
    after.delete('agent')
    for (const [key, value] of Object.entries(next)) after.set(key, value)
    return after
  })
  const job = work.every.find((j) => j.key === params.get('job')) ?? null
  const agentId = job ? job.agentId : params.get('agent')
  const listed = work.allAgents.find((a) => a.id === agentId) ?? null
  // The list can leave out a finished job's agent, which still has its files and transcript.
  const missing = agentId && !listed && work.agentsKnown ? agentId : null
  const [single] = useQueries({
    queries: (missing ? [missing] : []).map((id) => ({
      queryKey: agentKeys.detail(id), queryFn: () => apiGet<AgentDetailDto>(`/agents/${id}`),
      staleTime: 30_000, retry: false,
    })),
  })
  const agent = listed ?? single?.data ?? null
  return {
    job, agent,
    onJob: (picked: Job) => choose({ job: picked.key }),
    onAgent: (id: string) => {
      const doing = [...work.jobs.NeedsHuman, ...work.jobs.Running].find((j) => j.agent?.id === id)
      choose(doing ? { job: doing.key } : { agent: id })
    },
    onBack: () => choose({}),
  }
}

import type { Meta, StoryObj } from '@storybook/react'
import type { SpecialistRouting } from '../../api/specialistRouting'
import { status } from '../../stories/support/stubApi'
import { SpecialistRoutingPanel } from './SpecialistRoutingPanel'
import { LEAD, ago, inApp, storyApi } from './agentsSeed'

type Candidate = SpecialistRouting['candidateStates'][number]
const candidate = (extra: Partial<Candidate>): Candidate => ({
  id: 'c1', agentKind: 'ClaudeCode', modelLevel: 'Low', modelAlias: 'haiku', physicalAgentId: 'agent-c1', enabled: true,
  status: 'Qualified',
  reason: 'Answered 5 of 5 sample checks.', declaredAt: ago(4_000), unprovisionedAt: null, lastAdmissionRefusedAt: null,
  nextEligibleAt: null,
  transientFailures: 0, ...extra,
})
const HEALTHY: SpecialistRouting = {
  agentId: LEAD.id, concurrencyToken: 'revision-3', enabled: true, primaryKind: 'ClaudeCode', primaryLevel: 'Low',
  primaryModelAlias: 'haiku',
  candidates: [{ agentKind: 'ClaudeCode', modelLevel: 'Low' }, { agentKind: 'Codex', modelLevel: 'Low' }],
  candidateStates: [candidate({}), candidate({ id: 'c2', agentKind: 'Codex', modelAlias: 'gpt-5.6-luna' })],
  health: { status: 'Healthy', reason: 'Last check answered in 4 s.', lastValidCheckAt: ago(3), consecutiveFailedRequests: 0 },
}

/** Agent settings, for the agent that reads check results: which models may do it, in order. */
const meta: Meta<typeof SpecialistRoutingPanel> = {
  title: 'Agents/SpecialistRoutingPanel',
  component: SpecialistRoutingPanel,
  args: { agentId: LEAD.id },
  decorators: [inApp],
  beforeEach: () => storyApi({ 'GET /api/agents/:id/specialist-routing': HEALTHY }),
}
export default meta

type Story = StoryObj<typeof SpecialistRoutingPanel>

/** Two models, both qualified. */
export const Healthy: Story = {}

/** The main model stopped answering and its backup has not qualified yet. */
export const Degraded: Story = {
  beforeEach: () =>
    storyApi({
      'GET /api/agents/:id/specialist-routing': {
        ...HEALTHY,
        candidateStates: [
          candidate({
            status: 'CoolingDown', reason: 'Three requests timed out.', transientFailures: 3, lastAdmissionRefusedAt: ago(11),
            nextEligibleAt: ago(-19),
          }),
          candidate({
            id: 'c2', agentKind: 'Codex', status: 'Unprovisioned', reason: 'Waiting for its first qualification run.',
            unprovisionedAt: ago(75),
          }),
        ],
        health: {
          status: 'Degraded', reason: 'No check has been answered for 11 minutes.', lastValidCheckAt: ago(11), consecutiveFailedRequests: 3,
        },
      } satisfies SpecialistRouting,
    }),
}

/** The settings could not be read. */
export const LoadError: Story = {
  beforeEach: () => storyApi({ 'GET /api/agents/:id/specialist-routing': status(500, { title: 'Check routing could not be read' }) }),
}

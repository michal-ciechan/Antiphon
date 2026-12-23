import type { AgentModelLevel } from '../../api/agents'
import type { AgentTaskRole } from '../../api/agentTasks'
import type { ApiKeyDto } from '../../api/apiKeys'
import type { ComplexityCandidateDto, ComplexityChainDto, ComplexityChainListDto, TaskComplexity } from '../../api/complexityChains'
import type { DispatchConcurrencyEffectiveDto, DispatchConcurrencyGlobalDto,
  DispatchConcurrencyRevisionPageDto } from '../../api/dispatchConcurrency'
import type { ModelAvailabilityDto } from '../../api/modelAvailability'
import type { GitHubStatusDto, ProjectDto } from '../../api/projects'
import type { ProjectReadinessDto } from '../../api/projectSetup'
import type { RolePolicyDto, RolePolicyRowDto } from '../../api/rolePolicy'
import type { RoutingPinDto } from '../../api/routingPins'
import type { RunnerDefaultsDto, RunnerDefaultsRevisionPageDto } from '../../api/runnerDefaults'
import type { SessionRunnerCatalogueEntry } from '../../api/sessionRunners'
import type { RunnerSettingsViewDto, SettingCatalogEntryDto, SettingsCatalogDto } from '../../api/settingOverrides'
import type { LlmProviderDto, ModelRoutingDto, TemplateGroupDto, WorkflowTemplateDto } from '../../api/settings'
import type { SubscriptionUsageObservationDto } from '../../api/subscriptionUsage'

/** Story data for every Settings tab: an instance with three projects, two runners and a model on hold. */

const CREATED = '2026-09-01T09:00:00Z'
const CHANGED = '2026-12-20T16:00:00Z'
const stamps = { createdAt: CREATED, updatedAt: CHANGED }

const YAML = `name: Feature
stages:
  - name: Spec
    gate: true
  - name: Plan
    gate: true
  - name: Code
  - name: Review
    gate: true
`
const template = (id: string, name: string, description: string, extra: Partial<WorkflowTemplateDto> = {}): WorkflowTemplateDto => ({
  id, name, description, yamlDefinition: YAML, isBuiltIn: false, templateGroupId: null, templateGroupName: null, selectableStages: false,
  ...stamps, ...extra,
})
export const TEMPLATES: WorkflowTemplateDto[] = [
  template('t-feature', 'Feature', 'Spec, plan, code and review, with a person at three gates.',
    { isBuiltIn: true, templateGroupId: 'g-build', templateGroupName: 'Build' }),
  template('t-hotfix', 'Hotfix', 'Straight to code, one review.', { templateGroupId: 'g-build', templateGroupName: 'Build',
    selectableStages: true }),
  template('t-postmortem', 'Incident write-up', 'Collects the timeline and drafts the write-up for the team that was on call.'),
]
export const TEMPLATE_GROUPS: TemplateGroupDto[] = [{ id: 'g-build', name: 'Build', description: 'Changes to a product', isBuiltIn: true,
  templateCount: 2, ...stamps }]
export const MODEL_ROUTING: ModelRoutingDto[] = [
  { id: 'mr1', stageName: 'Plan', modelName: 'opus', providerId: 'p-anthropic', workflowTemplateId: 't-feature', createdAt: CREATED },
]

/** apiKeyMasked is all the server ever sends; dots here, so nothing looks like a key. */
const provider = (id: string, name: string, providerType: number, defaultModel: string,
  extra: Partial<LlmProviderDto> = {}): LlmProviderDto => ({
  id, name, providerType, apiKeyMasked: '••••••', baseUrl: '', isEnabled: true, defaultModel, ...stamps, ...extra,
})
export const PROVIDERS: LlmProviderDto[] = [
  provider('p-anthropic', 'Anthropic', 0, 'opus'), provider('p-openai', 'OpenAI', 1, 'gpt-6-astra'),
  provider('p-local', 'Models on server2', 2, 'small-coder', { baseUrl: 'http://server2.lumen.example:11434', isEnabled: false,
    apiKeyMasked: '' }),
]

const project = (id: string, name: string, extra: Partial<ProjectDto> = {}): ProjectDto => ({
  id, name, gitRepositoryUrl: `https://github.com/lumen/${name}.git`, localRepositoryPath: `/srv/work/${name}`, baseBranch: 'main',
  constitutionPath: 'AGENTS.md',
  gitHubIntegrationEnabled: true, notificationsEnabled: true, defaultLaunchEnv: {}, commitOnSettle: null, effectiveCommitOnSettle: true,
  defaultWorkerWorkspace: null,
  globalDefaultWorkerWorkspace: 'Worktree', effectiveWorkerWorkspace: 'Worktree', ...stamps, ...extra,
})
export const PROJECTS: ProjectDto[] = [
  project('project-payments', 'payments-api'),
  project('project-ledger', 'ledger', { notificationsEnabled: false, baseBranch: 'trunk' }),
  project('project-console', 'web-console', { gitHubIntegrationEnabled: false, localRepositoryPath: '' }),
]
export const PROJECT_READINESS: ProjectReadinessDto[] = [
  { projectId: 'project-payments', canDispatch: true, checks: [
    { key: 'repository', level: 'Required', status: 'Ok', summary: 'The repository can be read.' },
    { key: 'orchestrator', level: 'Required', status: 'Ok', summary: 'payments-lead runs the board.' },
  ] },
  { projectId: 'project-ledger', canDispatch: true, checks: [
    { key: 'repository', level: 'Required', status: 'Ok', summary: 'The repository can be read.' },
    { key: 'github-token', level: 'Recommended', status: 'Warning', summary: 'The GitHub token expires in 6 days.' },
  ] },
  { projectId: 'project-console', canDispatch: false, checks: [
    { key: 'repository', level: 'Required', status: 'Missing', summary: 'There is no checkout for this project.',
      detail: 'Agents need a folder to work in.' },
    { key: 'orchestrator', level: 'Recommended', status: 'Missing', summary: 'No agent runs this board.' },
  ] },
]

const apiKey = (id: string, name: string): ApiKeyDto => ({ id, name, projectId: null, projectName: null, ...stamps })
export const API_KEYS: ApiKeyDto[] = [apiKey('k1', 'ANTHROPIC_API_KEY'), apiKey('k2', 'OPENAI_API_KEY'), apiKey('k3', 'PACKAGE_FEED_READ')]

const ROLES: AgentTaskRole[] = ['Investigate', 'Plan', 'TestDesign', 'Code', 'Review', 'Debug', 'Docs', 'Merge']
const candidate = (alias: string, agentKind: ComplexityCandidateDto['agentKind'], modelLevel: AgentModelLevel,
  held?: string): ComplexityCandidateDto => ({
  alias, agentKind, modelLevel, availableNow: !held, unavailableReason: held ?? null,
})
const fable = candidate('fable', 'ClaudeCode', 'Frontier', 'held until 22 Dec 09:00 (weekly limit reached)')
const opus = candidate('opus', 'ClaudeCode', 'High')
const sonnet = candidate('sonnet', 'ClaudeCode', 'Medium')
const astra = candidate('gpt-6-astra', 'Codex', 'Frontier')

const chain = (complexity: TaskComplexity, candidates: ComplexityCandidateDto[], role: AgentTaskRole | null = null,
  reason: string | null = null): ComplexityChainDto => ({
  complexity, candidates, provenance: 'Human', source: 'pin', reason, notAfter: null, updatedAt: CHANGED, role,
  resolvedFrom: role ? 'role' : 'any', effective: null,
  concurrencyToken: `row-${role ?? 'any'}-${complexity}`,
})
export const CHAINS: ComplexityChainListDto = {
  defaultComplexity: 'Medium', roles: ROLES, complexities: ['Hard', 'Medium', 'Easy'],
  chains: [
    chain('Hard', [fable, astra, opus]), chain('Medium', [opus, astra]), chain('Easy', [sonnet]),
    chain('Hard', [astra, opus], 'Code', 'Codex did better on the ledger work'),
    chain('Easy', [opus], 'Review', 'Never review with a small model'),
  ],
}
/** `GET /api/complexity-chains`: every row, or with `?role=` what each complexity resolves to for that role. */
export function chainsAnswer({ url }: { url: URL }): ComplexityChainListDto {
  const role = url.searchParams.get('role')
  if (!role) return CHAINS
  const own = (row: ComplexityChainDto) => CHAINS.chains.find((c) => c.role === role && c.complexity === row.complexity)
  return { ...CHAINS, chains: CHAINS.chains.filter((c) => !c.role).map((row) => own(row) ?? row) }
}
export const PINS: RoutingPinDto[] = [{
  id: 'pin-1', cardId: null, cardIdentifier: null, role: 'Code', provenance: 'Human', strength: 'Preferred', agentKind: 'Codex',
  modelLevel: null, modelAlias: 'gpt-6-astra',
  agentId: null, forbiddenAliases: [], notBefore: null, notAfter: '2026-12-31T00:00:00Z',
  reason: 'Trying Codex for code until the new year', sourceTaskId: null, ...stamps,
}]
const LEVELS: Partial<Record<AgentTaskRole, [AgentModelLevel, string]>> = { Plan: ['Frontier', 'fable'], TestDesign: ['Frontier', 'fable'],
  Docs: ['Medium', 'sonnet'] }
export const ROLE_POLICY: RolePolicyDto = {
  defaultLevel: 'High', defaultTimeoutMinutes: 240,
  roles: ROLES.map((role): RolePolicyRowDto => {
    const [level, alias] = LEVELS[role] ?? ['High', 'opus']
    return {
      role, configured: true, level, kind: null, alias, escalateTo: level === 'High' ? 'Frontier' : null, escalateAfterMinutes: null,
      timeoutMinutes: 240,
      stagePin: role === 'Code' ? PINS[0] : null,
      effective: role === 'Code'
        ? { source: 'pin', agentKind: 'Codex', modelLevel: null, alias: 'gpt-6-astra', strength: 'Preferred' }
        : { source: 'rolePolicy', agentKind: 'ClaudeCode', modelLevel: level, alias, strength: null },
    }
  }),
}
export const AVAILABILITY: ModelAvailabilityDto = {
  holds: [{
    id: 'hold-1', kind: 'ClaudeCode', modelAlias: 'fable', source: 'AutoDetected', disabledUntil: '2026-12-22T09:00:00Z',
    hitAt: '2026-12-21T11:42:00Z',
    reason: 'weekly limit reached', rawText: 'You have reached your weekly limit. It resets on 22 Dec at 09:00.', sourceSessionId: null,
    sourceTaskId: null,
  }],
  available: ['opus', 'sonnet', 'haiku', 'gpt-6-astra', 'grok-4.7'],
}
export const USAGE: SubscriptionUsageObservationDto[] = [
  { provider: 'ClaudeCode', planLabel: 'Max', remainingPercent: 6, resetsAt: '2026-12-22T09:00:00Z', observedAt: '2026-12-21T14:45:00Z',
    age: '00:15:00' },
  { provider: 'Codex', planLabel: 'Pro', remainingPercent: 71, resetsAt: '2026-12-25T00:00:00Z', observedAt: '2026-12-21T14:50:00Z',
    age: '00:10:00' },
]

const runner = (runnerId: string, displayName: string, platform: string,
  extra: Partial<SessionRunnerCatalogueEntry> = {}): SessionRunnerCatalogueEntry => ({
  runnerId, displayName, platform, platformObservedAt: CHANGED, available: true, dispatchEligible: true, unavailableReason: null,
  capacity: 10, occupied: 4,
  capacityKind: 'sessions', capacityObservedAt: CHANGED, stale: false, features: [], ...extra,
})
export const RUNNERS: SessionRunnerCatalogueEntry[] = [
  runner('server2', 'server2', 'linux'), runner('win-1', 'Windows build machine', 'windows',
    { available: false, dispatchEligible: false, unavailableReason: 'last seen 3 hours ago', occupied: 0 }),
]
export const RUNNER_DEFAULTS: RunnerDefaultsDto = {
  revision: 4, globalRunnerId: 'server2', kindDefaults: [{ agentKind: 'Codex', runnerId: 'win-1', inheritedRunnerId: 'server2',
    source: 'kind' }], updatedAt: CHANGED,
  lastReason: 'Codex needs the Windows tools', lastProvenance: 'Human', lastCallerTaskId: null,
  supportedKinds: ['ClaudeCode', 'Codex', 'Grok'], unresolvedReferences: [],
}
export const RUNNER_DEFAULT_REVISIONS: RunnerDefaultsRevisionPageDto = {
  nextBeforeRevision: null,
  revisions: [{
    revision: 4, previousRevision: 3, globalRunnerId: 'server2', kindDefaults: RUNNER_DEFAULTS.kindDefaults, createdAt: CHANGED,
    reason: 'Codex needs the Windows tools',
    provenance: 'Human', callerTaskId: null,
  }],
}

const LIMITS: Partial<Record<AgentTaskRole, [parallel: number, running: number, queued: number]>> = { Code: [4, 4, 3], Review: [3, 1, 0],
  Plan: [2, 1, 0] }
const limit = (role: AgentTaskRole) => LIMITS[role] ?? [2, 0, 0]
const EFFECTIVE: DispatchConcurrencyEffectiveDto = {
  mode: 'LegacyOpen', modeSource: 'default', maxParallel: 6, maxParallelSource: 'global', maxQueued: 12, maxQueuedSource: 'global',
  globalRevision: 7, projectRevision: 0,
  roles: ROLES.map((role) => ({
    role, maxParallel: limit(role)[0], maxParallelSource: LIMITS[role] ? 'global' : 'default', maxQueued: null, maxQueuedSource: 'default',
    combinedParallel: limit(role)[0],
  })),
}
export const CONCURRENCY: DispatchConcurrencyGlobalDto = {
  seed: {
    origin: 'startupConfiguration', importedAt: CREATED, mode: 'LegacyOpen', maxParallel: 4, maxQueued: null,
    roles: ROLES.map((role) => ({ role, maxParallel: 2, maxQueued: null })),
  },
  overrides: { schemaVersion: 1, maxParallel: 6, maxQueued: 12, roles: { Code: { maxParallel: 4 }, Review: { maxParallel: 3 },
    Plan: { maxParallel: 2 } } },
  effective: EFFECTIVE, nullProject: EFFECTIVE, supportedRoles: ROLES, ranges: { parallelMin: 1, parallelMax: 512, queuedMin: 0,
    queuedMax: 4096 }, revision: 7,
  updatedAt: CHANGED, reason: 'Room for four Code tasks', provenance: 'Human', callerTaskId: null,
  occupancy: {
    open: 9, parallel: 6, queued: 3, parallelRemaining: 0, queuedRemaining: 9, parallelOverage: 0, queuedOverage: 0, exceedsBounds: false,
    roles: ROLES.map((role) => {
      const [max, parallel, queued] = limit(role)
      return { role, open: parallel + queued, parallel, queued, parallelRemaining: max - parallel, queuedRemaining: null,
        parallelOverage: 0, queuedOverage: 0 }
    }),
  },
}
export const CONCURRENCY_REVISIONS: DispatchConcurrencyRevisionPageDto = {
  nextBeforeRevision: null,
  revisions: [{
    revision: 7, previousRevision: 6, snapshot: { scopeKey: 'global', revision: 7, overrides: CONCURRENCY.overrides }, createdAt: CHANGED,
    reason: 'Room for four Code tasks',
    provenance: 'Human', callerTaskId: null,
  }],
}

const setting = (key: string, value: string | null, extra: Partial<SettingCatalogEntryDto> = {}): SettingCatalogEntryDto => ({
  key, value, runningValue: value, secret: false, source: 'appsettings.json', live: false, pendingRestart: false, override: null,
  refused: null, ...extra,
})
const override = (value: string, reason: string | null) => ({ value, revision: 2, updatedBy: 'asmith', updatedAt: CHANGED, reason })
export const CATALOG: SettingsCatalogDto = {
  overridesEnabled: true, loadedAt: CHANGED, error: null,
  entries: [
    setting('Delegation:MaxDepth', '2'), setting('Delegation:StallAfterMinutes', '30',
      { live: true, source: 'database', override: override('30', 'Long builds looked stuck') }),
    setting('GitHub:Token', null, { secret: true, source: 'environment' }), setting('Logging:LogLevel:Default', 'Information',
      { live: true }),
    setting('Review:MaxRounds', '4', { runningValue: '3', source: 'database', pendingRestart: true, override: override('4', null) }),
    setting('Review:Policy:QueueFilters:0:Name', 'Hide bots', { source: 'database', live: true, override: override('Hide bots', null) }),
    setting('Review:Policy:QueueFilters:0:Query', '-author:renovate', { source: 'database', live: true,
      override: override('-author:renovate', null) }),
    setting('Review:Polling:IntervalSeconds', '60'), setting('Screens:Enabled', 'true', { live: true }),
    setting('Telemetry:SampleRatio', '0.1', { source: 'environment' }),
  ],
}
export const RUNNER_SETTINGS: RunnerSettingsViewDto = {
  overrides: [{ scope: 'runner:server2', key: 'SessionRunner:MaxSessions', value: '10', revision: 1, updatedBy: 'asmith',
    updatedAt: CHANGED, reason: 'More memory since Friday' }],
  runners: [{
    runnerId: 'server2', connected: true, supported: true, digest: 'd1', count: 1, pushedAt: CHANGED,
    applied: ['SessionRunner:Herdr:MinProtocol'],
    refused: [{ key: 'PhoneHome:ServerUrl', refusal: 'it is needed to start, so it cannot come from the server' }],
    pendingRestart: ['SessionRunner:MaxSessions'], error: null,
  }],
}

export const GITHUB_STATUS: GitHubStatusDto = {
  enabled: true, baseUrl: 'https://api.github.com', connected: true, authenticatedAs: 'lumen-antiphon', error: null,
  repoCache: { count: 48, lastRefreshed: new Date(Date.now() - 12 * 60_000).toISOString(), isStale: false, ttlMinutes: 60 },
}

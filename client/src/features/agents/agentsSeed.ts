import type { Decorator } from '@storybook/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { createElement, useState, type ComponentType } from 'react'
import { MemoryRouter } from 'react-router'
import type { AgentDetailDto, AgentIncidentDto, AgentSummaryDto, InstructionBundleDto, StandingSessionHistoryItem } from '../../api/agents'
import type { AgentTuiCapabilityDto, AgentTuiModelDto, AgentTuiProfileDto, AgentTuiRunnerTypeDto } from '../../api/agentTui'
import type { AgentSessionSummaryDto, BoardSummaryDto } from '../../api/boards'
import type { AvatarConfigDto, PersonDto } from '../../api/people'
import type { AgentPresetDto, ProjectReadinessDto, ProjectSetupCatalogDto } from '../../api/projectSetup'
import type { ScheduleDto, ScheduleListDto } from '../../api/schedules'
import type { QueuedMessageDto, SessionQueueDto, SlashCommandDto, TranscriptEntryDto } from '../../api/sessions'
import type { MeDto } from '../../api/teamHome'
import agentFilesFixture from '../../test/fixtures/contract/agent-files.json'
import reviewThreadsFixture from '../../test/fixtures/contract/review-threads.json'
import { status, stubApi, type StubRoutes } from '../../stories/support/stubApi'

// Story data for the agent, delegation, attention and card stories: one afternoon on payments-api. Typed against the API
// types, so a changed DTO breaks the compile. Every instant hangs off NOW, and `storyApi` pins the clock to it.

export const NOW = Date.parse('2026-12-21T15:10:00Z')
export const ago = (minutes: number) => new Date(NOW - minutes * 60_000).toISOString()

/** A story's `beforeEach`: the clock stands at NOW and `/api` answers from `routes`, both undone when the story unmounts. */
export function storyApi(routes: StubRoutes = {}): () => void {
  const realNow = Date.now
  Date.now = () => NOW
  const restoreFetch = stubApi({ ...routes, ...PEOPLE_ROUTES })
  return () => {
    restoreFetch()
    Date.now = realNow
  }
}

function StoryApp({ path, story: Story }: { path: string; story: ComponentType }) {
  const [client] = useState(
    () => new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, refetchInterval: false } } }),
  )
  return createElement(
    QueryClientProvider,
    { client },
    createElement(MemoryRouter, { initialEntries: [path] }, createElement(Story)),
  )
}

/** Decorator: a fresh query cache and a router at the story's `parameters.path` (default `/`). */
export const inApp: Decorator = (Story, { id, parameters }) =>
  createElement(StoryApp, { key: id, path: typeof parameters.path === 'string' ? parameters.path : '/', story: Story })

const person = (login: string, displayName: string, isOperator = false): PersonDto => ({
  login, displayName, isOperator, identitySource: 'GitHub', lastSeenAt: ago(9),
})
const PEOPLE: PersonDto[] = [
  person('asmith', 'Alice Smith', true), person('hmartin', 'Hugo Martin'), person('druiz', 'Dana Ruiz'),
  person('ksato', 'Kenji Sato', true),
]
const AVATARS: AvatarConfigDto = {
  style: 'Icon', uploadsNeedApproval: false, maxUploadBytes: 1_000_000, maxUploadPixels: 1024, serviceAccountIcon: 'robot', icons: [],
  reserved: [],
}
const ME: MeDto = { login: 'asmith', displayName: 'Alice Smith', isOperator: true, teams: ['payments-core'], isBootstrapAdmin: false }
const PEOPLE_ROUTES: StubRoutes = {
  'GET /api/people': PEOPLE,
  'GET /api/avatars': AVATARS,
  'GET /api/review-preferences': {},
  'GET /api/me': ME,
}

export const BOARD_ID = 'b0a4d000-0000-4000-8000-000000000001'
const PROJECT_ID = 'b0a4d000-0000-4000-8000-0000000000aa'
const guid = (kind: string, n: number) => `${kind}000-0000-4000-8000-${String(n).padStart(12, '0')}`

export const BOARDS: BoardSummaryDto[] = [
  {
    id: BOARD_ID, projectId: PROJECT_ID, projectName: 'payments-api', name: 'Payments', description: 'Ledger, payouts and webhooks',
    trackerKind: 'GitHubIssues', maxConcurrentSessions: 4, cardCount: 23, createdAt: ago(90_000), updatedAt: ago(4),
  },
]

export function session(n: number, extra: Partial<AgentSessionSummaryDto> = {}): AgentSessionSummaryDto {
  return {
    id: guid('5e551', n), definitionName: 'claude', agentKind: 'ClaudeCode', status: 'Running', cwd: '/srv/work/payments-api',
    createdAt: ago(95), startedAt: ago(95), lastSeenAt: ago(0), endedAt: null, exitCode: null, failureReason: null,
    contextFullness: 0.41, contextFullnessState: 'Known', transcriptBinding: 'bound', ...extra,
  }
}

export function agent(n: number, name: string, extra: Partial<AgentSummaryDto> = {}): AgentSummaryDto {
  return {
    id: guid('a9e47', n), name, slug: name, workingDirectory: `/srv/work/${name}`, details: '', defaultWorkflowTemplateId: null,
    defaultWorkflowTemplateName: null, assignmentPolicy: 'AutoPick', status: 'Idle', persistentSessionId: null, currentCardId: null,
    boardId: BOARD_ID, boardName: 'Payments', queueLength: 0, createdAt: ago(40_000), updatedAt: ago(3), liveSession: null, alwaysOn: false,
    remoteControlEnabled: false, supervision: null, systemPromptAppend: null, modelLevel: 'High', working: false,
    tuiProfileId: PROFILE_ID, modelId: null, replyStyle: 'Normal', sessionBackend: 'PtyHost', kind: 'ClaudeCode', ...extra,
  }
}
const PROFILE_ID = 'a9e47000-0000-4000-8000-0000000000ff'

const supervision = (extra: Partial<NonNullable<AgentSummaryDto['supervision']>> = {}): NonNullable<AgentSummaryDto['supervision']> => ({
  suspended: false, consecutiveFailures: 0, nextRestartAt: null, lastEscalationTier: 0, ...extra,
})

/** Mid-turn right now, two cards queued behind it. */
export const LEAD = agent(1, 'payments-lead', {
  details: 'Runs the Payments board: picks the next card, hands work to delegates, lands what review approves.',
  status: 'Running', working: true, liveSession: session(1, { contextFullness: 0.62 }), persistentSessionId: session(1).id,
  alwaysOn: true, supervision: supervision(), queueLength: 2, modelLevel: 'Frontier', remoteControlEnabled: true,
})
/** Working, context nearly full, running with instructions the repo has moved on from. */
export const LEDGER = agent(2, 'ledger-writer-split', {
  details: 'Splits LedgerWriter into append and settle (#412).', status: 'Running', working: true, queueLength: 1,
  liveSession: session(2, { contextFullness: 0.91 }), policyDrift: { bundles: ['house-rules'], files: ['AGENTS.md'], mode: 'Auto' },
})
/** Live but between turns: nothing to do until somebody writes to it. */
export const WEBHOOKS = agent(3, 'webhook-retries', {
  details: 'Exponential backoff for webhook deliveries (#418).', status: 'Running', kind: 'Codex',
  liveSession: session(3, { agentKind: 'ClaudeCode', contextFullness: 0.18 }),
})
/** Finished and waiting for a person to look at the result. */
export const PAYOUTS = agent(4, 'payout-table-ui', {
  details: 'The new payout table in web-console (#88).', status: 'WaitingForHumanReview',
  liveSession: session(4, { contextFullness: 0.55 }),
})
/** Crashed four times; the supervisor tries again in a few minutes. */
export const NIGHTLY = agent(5, 'nightly-check', {
  details: 'Reads the nightly test run and files one card per new failure.', status: 'Failed', alwaysOn: true,
  supervision: supervision({ consecutiveFailures: 4, nextRestartAt: ago(-3), lastEscalationTier: 1 }), persistentSessionId: session(5).id,
})
/** Always on, but its conversation could not be resumed: a person has to choose how it comes back. */
export const HELD = agent(6, 'telegram-triage', {
  details: 'Answers the Payments channel and turns requests into cards.', status: 'Disconnected', alwaysOn: true, replyStyle: 'Phone',
  supervision: supervision({
    consecutiveFailures: 3, continuityHeldAt: ago(26), continuitySessionId: session(6).id, continuityReason: 'RepeatedResumeFailure',
    continuityResumeFailures: 3,
  }),
  persistentSessionId: session(6).id,
})
/** Switched off by a person. */
export const SUSPENDED = agent(7, 'release-notes', {
  details: 'Drafts the release notes from merged pull requests.', status: 'Stopped', alwaysOn: true,
  supervision: supervision({ suspended: true }),
})
/** Never started. */
export const DOCS = agent(8, 'docs-gardener', { details: 'Keeps docs/ in step with the API.', assignmentPolicy: 'ManualConfirm' })

export const AGENTS: AgentSummaryDto[] = [LEAD, LEDGER, WEBHOOKS, PAYOUTS, NIGHTLY, HELD, SUSPENDED, DOCS]

export function agentDetail(summary: AgentSummaryDto, extra: Partial<AgentDetailDto> = {}): AgentDetailDto {
  const card = (n: number, title: string, stage: string | null): AgentDetailDto['queue'][number] => ({
    cardId: guid('ca4d0', n), boardId: BOARD_ID, boardName: 'Payments', identifier: `CARD-04${10 + n}`, title, importance: 'Normal',
    urgency: 'Normal', queuePosition: n, activeWorkflowRunId: null, workflowStatus: stage ? 'Running' : 'Queued', currentStageName: stage,
  })
  const queue = [card(1, 'Split the ledger writer into append and settle', 'Code'), card(2, 'Retry webhook deliveries with backoff', null)]
  return {
    ...summary, queue: queue.slice(0, summary.queueLength), composedBundles: ['house-rules v41c9e07a', 'board-api v1a2b3c4d'],
    attachedBundleKeys: ['house-rules', 'board-api'], providerEndpointMode: 'Inherit', providerEndpoint: null, warnings: [], ...extra,
  }
}

export const INCIDENTS: AgentIncidentDto[] = [
  incident(1, 'RestartScheduled', 'Info', 'Restart attempt 5 in 8 minutes.', 1),
  incident(2, 'Crash', 'Error', 'Exited with code 1 after 41 seconds: could not reach the model provider (ECONNRESET).', 2, 1),
  incident(3, 'BackoffEscalated', 'Warning', 'Four crashes in a row; restarts now wait 8 minutes instead of 2.', 2),
  incident(4, 'Crash', 'Error', 'Exited with code 1 after 38 seconds: could not reach the model provider (ECONNRESET).', 6, 1),
  incident(5, 'Recovered', 'Info', 'Session ran for an hour without a restart.', 1_440),
]
function incident(
  n: number, kind: AgentIncidentDto['kind'], severity: AgentIncidentDto['severity'], message: string, minutes: number,
  exitCode: number | null = null,
): AgentIncidentDto {
  return {
    id: guid('19c1d', n), agentId: NIGHTLY.id, sessionId: session(5).id, kind, severity, message, exitCode, failureReason: null,
    createdAt: ago(minutes),
  }
}

export const BUNDLES: InstructionBundleDto[] = [
  {
    key: 'house-rules', version: '41c9e07a', stamp: 'house-rules v41c9e07a', summary: 'How this team writes, tests and lands code.',
    chars: 4_210,
  },
  {
    key: 'board-api', version: '1a2b3c4d', stamp: 'board-api v1a2b3c4d', summary: 'How to read and move cards on the board.', chars: 2_980,
  },
  {
    key: 'delegate-reports', version: '9f02bb61', stamp: 'delegate-reports v9f02bb61', summary: 'The shape of a finished report.',
    chars: 1_640,
  },
]

const capability = (name: string, reason: string): AgentTuiCapabilityDto => ({ name, state: 'Supported', reason })
const CAPABILITIES = [capability('remoteControl', 'Driven from claude.ai.'), capability('modelArgument', 'Takes --model.')]
const MODELS: AgentTuiModelDto[] = (['opus', 'sonnet', 'haiku'] as const).map((identifier) => ({
  identifier, displayName: `Claude ${identifier[0].toUpperCase()}${identifier.slice(1)}`, family: 'claude', source: 'Curated',
  availability: 'Verified', discoveredAt: ago(600), runnerVersion: '3.4.1', isSuggestedDefault: identifier === 'opus',
}))
const PROFILE: AgentTuiProfileDto = {
  id: PROFILE_ID, displayName: 'Claude on server2', kind: 'ClaudeCode', isEnabled: true, isDefault: true, source: 'User',
  sourceDefinitionName: null, revisionId: 'rev-7', revision: 7,
  revisionDetails: {
    id: 'rev-7', revision: 7, executable: 'claude', arguments: [], discoveryArguments: [], versionArguments: ['--version'],
    workingDirectory: null, authenticationMode: 'WrapperManaged', nonSecretEnvironment: {}, secretEnvironmentNames: [],
    modelArgumentName: '--model', guidance: '', createdAt: ago(9_000),
  },
  commandPreview: { executable: 'claude', arguments: ['--model', 'opus'], workingDirectory: null },
  secretEnvironment: [], models: MODELS, capabilities: CAPABILITIES,
  validationSummary: {
    status: 'Succeeded', profileRevisionId: 'rev-7', isCurrentRevision: true, runnerVersion: '3.4.1', probedAt: ago(600),
  },
  createdAt: ago(9_000), updatedAt: ago(600),
}
const RUNNER_TYPE: AgentTuiRunnerTypeDto = {
  kind: 'ClaudeCode', displayName: 'Claude Code', description: 'The Claude Code CLI.', defaultModelArgumentName: '--model',
  authenticationModes: ['WrapperManaged'], curatedModels: MODELS, capabilities: CAPABILITIES, guidance: '',
}
const preset = (key: string, label: string, extra: Partial<AgentPresetDto> = {}): AgentPresetDto => ({
  key, label, description: '', alwaysOn: false, modelLevel: 'High', replyStyle: 'Normal', bundleKeys: ['house-rules'],
  systemPromptTemplate: null, namePattern: '', remoteControlEnabled: false, defaultWorkflowTemplateId: null, ...extra,
})

const CATALOG: ProjectSetupCatalogDto = {
  modelLevels: [], replyStyles: [], bundles: BUNDLES, profiles: [],
  delegation: {
    allowedRoots: ['/srv/work'], allowedRootsIsEmpty: false, maxConcurrentTasks: 6, maxCostUsdPerRoot: 25, maxDepth: 2,
    defaultLevel: 'High',
  },
  presets: [
    preset('orchestrator', 'Orchestrator', { alwaysOn: true, modelLevel: 'Frontier', bundleKeys: ['house-rules', 'board-api'] }),
    preset('worker', 'Worker'), preset('channel', 'Channel', { alwaysOn: true, replyStyle: 'Phone' }),
  ],
}

export const READINESS: ProjectReadinessDto = {
  projectId: PROJECT_ID, canDispatch: true,
  checks: [
    { key: 'agent-directory', level: 'Required', status: 'Ok', summary: 'Every agent has its folder.' },
    { key: 'agent-runner', level: 'Required', status: 'Ok', summary: 'Claude on server2 is enabled.' },
    { key: 'github-token', level: 'Recommended', status: 'Warning', summary: 'The GitHub token expires in 6 days.' },
  ],
}

/** What the agent list, an agent's detail and the agent forms ask the server for. */
export function agentRoutes(agents: AgentSummaryDto[] = AGENTS): StubRoutes {
  return {
    'GET /api/agents': agents,
    'GET /api/agents/bundles': BUNDLES,
    'GET /api/agents/:id': ({ params }) => agentDetail(agents.find((a) => a.id === params.id) ?? LEAD),
    'GET /api/agents/:id/incidents': INCIDENTS,
    'GET /api/agents/:id/sessions': { items: HISTORY, nextBefore: null },
    'GET /api/agents/:id/files': agentFilesFixture,
    'GET /api/agents/:id/files/commits': { commits: [] },
    'GET /api/agents/:id/review/threads': reviewThreadsFixture,
    'GET /api/boards': BOARDS,
    'GET /api/projects': [],
    'GET /api/projects/readiness': [READINESS],
    'GET /api/projects/setup-catalog': CATALOG,
    'GET /api/agent-tui/profiles': [PROFILE],
    'GET /api/agent-tui/runner-types': [RUNNER_TYPE],
    'GET /api/agent-tui/profiles/:id/models': MODELS,
    'GET /api/schedules': SCHEDULES,
    ...sessionRoutes(),
  }
}

const history = (n: number, extra: Partial<StandingSessionHistoryItem> = {}): StandingSessionHistoryItem => ({
  id: session(n).id, createdAt: ago(n * 700), endedAt: ago(n * 700 - 500), kind: 'ClaudeCode', cwd: '/srv/work/telegram-triage',
  status: 'Stopped', ownershipEvidence: 'recorded', eligible: true, refusalCode: null, ...extra,
})
export const HISTORY: StandingSessionHistoryItem[] = [
  history(6, { status: 'Failed' }), history(16), history(26, { eligible: false, refusalCode: 'native_session_missing' }),
]

const schedule = (n: number, name: string, repeatDescription: string, extra: Partial<ScheduleDto> = {}): ScheduleDto => ({
  id: guid('5c4ed', n), name, kind: 'Prompt', repeat: 'Daily', repeatDescription, timeZoneId: 'Europe/Lisbon',
  nextFireAt: '2026-12-22T08:00:00Z',
  nextFireAtLocal: '2026-12-22T08:00:00', enabled: true, missedGraceMinutes: null, fireCount: 31, lastFiredAt: ago(430),
  lastOutcome: 'Delivered',
  lastOutcomeDetail: null, createdBy: 'asmith', createdAt: ago(50_000), updatedAt: ago(430), concurrencyToken: `token-${n}`,
  agentId: LEAD.id,
  agentName: LEAD.name, agentSlug: LEAD.slug, promptText: 'Summarise the open pull requests.', whenTargetDown: 'Queue', cardId: null,
  cardIdentifier: null, targetStatus: null, start: 'None', spendAcceptedAt: null, spendAcceptedBy: null, fireAt: null, everyMinutes: null,
  anchorAt: null, atLocal: '08:00', daysOfWeek: 31, ...extra,
})
export const SCHEDULES: ScheduleListDto = {
  schedules: [
    schedule(1, 'Morning pull request summary', 'Weekdays at 08:00'),
    schedule(
      2, 'Check the nightly test run', 'Every 30 minutes',
      {
        repeat: 'Interval', everyMinutes: 30, lastOutcome: 'Failed', nextFireAtLocal: '2026-12-21T15:30:00',
        nextFireAt: '2026-12-21T15:30:00Z',
      },
    ),
    schedule(3, 'Friday release notes', 'Fridays at 16:00', { enabled: false, nextFireAt: null, nextFireAtLocal: null }),
  ],
}

// ---- One session: its transcript, its queue, its commands ----

type EntryExtra = Partial<TranscriptEntryDto>
/** Builds a transcript line by line: each call appends one entry `seconds` after the one before. */
function transcript(
  startMinutesAgo: number, lines: [kind: TranscriptEntryDto['kind'], text: string | null, seconds: number, extra?: EntryExtra][],
) {
  let at = NOW - startMinutesAgo * 60_000
  return lines.map(([kind, text, seconds, extra], index): TranscriptEntryDto => {
    at += seconds * 1000
    return {
      sequence: index + 1, kind, uuid: `line-${index + 1}`, parentUuid: null, timestamp: new Date(at).toISOString(), role: null, text,
      toolName: null, toolInput: null, toolUseId: null, toolIsError: null, stopReason: null, ...extra,
    }
  })
}
const call = (
  id: string, toolName: string, input: Record<string, string>,
): EntryExtra => ({ toolUseId: id, toolName, toolInput: JSON.stringify(input) })
const answer = (id: string, failed = false): EntryExtra => ({ toolUseId: id, toolIsError: failed })
const usage = (id: string, inputTokens: number, outputTokens: number, cacheReadTokens: number): EntryExtra => ({
  apiCallId: id, inputTokens, outputTokens, cacheReadTokens, cacheCreationTokens: 2_100,
})
const done = (id: string): EntryExtra => ({ stopReason: 'end_turn', ...usage(id, 900, 640, 88_000) })

/** Three finished turns (one with failing tests, one interrupted), a compaction, and a turn still running. */
export const LONG_TRANSCRIPT: TranscriptEntryDto[] = transcript(58, [
  ['UserPrompt', 'Payouts were posted twice for 14 merchants last night. Find out why and fix it. Start in src/Ledger.', 0],
  ['TurnTitle', 'Find the double posting', 1],
  [
    'Thinking', 'Two writers could be settling the same batch. Check who calls Settle and whether the batch row is locked first.', 6,
    usage('c1', 3_200, 410, 41_000),
  ],
  ['ToolCall', null, 2, call('t1', 'Grep', { pattern: 'Settle\\(' })],
  ['ToolResult', 'src/Ledger/Writer.cs:88\nsrc/Jobs/SettleJob.cs:41\nsrc/Webhooks/PayoutConfirmed.cs:27', 1, answer('t1')],
  ['ToolCall', null, 2, call('t2', 'Read', { file_path: 'src/Ledger/Writer.cs' })],
  [
    'ToolResult',
    'public async Task Settle(BatchId id) {\n  var batch = await _db.Batches.FindAsync(id);\n  if (batch.Status == Open) { ... }', 1,
    answer('t2'),
  ],
  [
    'AssistantText',
    'Found it. SettleJob and the PayoutConfirmed webhook both call Settle, and Settle reads the batch without locking it.\n'
      + 'When both arrive inside the same second, both see the batch open and both post.',
    9, usage('c2', 1_100, 520, 64_000),
  ],
  ['TurnEnd', null, 1, done('c3')],
  ['UserPrompt', 'Good. Fix it with a row lock, and add a test that runs both at once.', 260],
  ['TurnTitle', 'Lock the batch row', 1],
  ['ToolCall', null, 8, call('t3', 'Edit', { file_path: 'src/Ledger/Writer.cs' })],
  ['ToolResult', 'Applied 1 edit.', 1, answer('t3')],
  ['ToolCall', null, 14, call('t4', 'Write', { file_path: 'tests/Ledger/SettleTwiceTests.cs' })],
  ['ToolResult', 'Created.', 1, answer('t4')],
  [
    'ToolCall', null, 3,
    call('t5', 'Bash', { command: "dotnet run --project tests/Ledger.Tests -- --treenode-filter '/*/*/SettleTwiceTests/*'" }),
  ],
  [
    'ToolResult', 'failed SettleTwice_posts_once (2.1s)\n  Expected 1 posting, found 2.\n  at SettleTwiceTests.cs:44', 48,
    answer('t5', true),
  ],
  ['Thinking', 'The lock is taken after the status read. Move the status read inside the transaction.', 5, usage('c4', 2_400, 380, 92_000)],
  ['ToolCall', null, 6, call('t6', 'Edit', { file_path: 'src/Ledger/Writer.cs' })],
  ['ToolResult', 'Applied 1 edit.', 1, answer('t6')],
  ['ToolCall', null, 2, call('t7', 'Bash', { command: 'dotnet run --project tests/Ledger.Tests' })],
  ['ToolResult', '212 passed, 0 failed (61s)', 63, answer('t7')],
  [
    'AssistantText',
    'Fixed. The batch is now locked before its status is read, so the second caller waits and then sees it settled.\n'
      + '212 tests pass, including the new one that runs both callers at once.',
    6, usage('c5', 1_300, 460, 101_000),
  ],
  ['TurnEnd', null, 1, done('c6')],
  ['UserPrompt', 'Also rename SettleJob everywhere.', 300],
  ['ToolCall', null, 5, call('t8', 'Grep', { pattern: 'SettleJob' })],
  ['ToolResult', '14 files', 1, answer('t8')],
  ['UserPrompt', '[Request interrupted by user]', 7],
  ['CompactBoundary', 'Context compacted (auto): 168k to 31k tokens', 20],
  ['UserPrompt', 'Leave the rename. Open the pull request instead and ask Hugo to look at the lock.', 40],
  ['TurnTitle', 'Open the pull request', 1],
  ['ToolCall', null, 4, call('t9', 'Bash', { command: 'git push -u origin fix/settle-lock' })],
  ['ToolResult', 'branch fix/settle-lock set up to track origin/fix/settle-lock', 3, answer('t9')],
  ['QueuedUserPrompt', 'Mention the 14 affected merchants in the description.', 2],
  ['ToolCall', null, 5, call('t10', 'Bash', { command: 'gh pr create --title "Lock the batch before settling" --reviewer hmartin' })],
])

const message = (n: number, body: string, extra: Partial<QueuedMessageDto> = {}): QueuedMessageDto => ({
  id: guid('3e554', n), sequence: n, body, status: 'Pending', createdAt: ago(n), deliveryAttempts: 0, origin: 'Ui', parked: false, ...extra,
})
export const QUEUED: QueuedMessageDto[] = [
  message(1, 'When the pull request is open, reply to Dana with the link.'),
  message(2, 'Summarise the open pull requests.', { origin: 'Scheduled', noteHeader: 'Morning pull request summary' }),
  message(3, 'Also check whether refunds take the same path as payouts. If they do, list the callers here before you change anything.'),
]
export const TROUBLED: QueuedMessageDto[] = [
  message(4, 'Use the staging ledger, not the local one.', { parked: true, deliveryAttempts: 5 }),
  message(
    5, 'Stop after the tests and wait for me.',
    { status: 'Sent', deliveryUnconfirmed: true, deliveryAttempts: 1, lastDeliveryStartedAt: ago(6) },
  ),
]
export const queueOf = (extra: Partial<SessionQueueDto> = {}): SessionQueueDto => ({
  sessionId: session(1).id, messages: [], working: false, ...extra,
})

const COMMANDS: SlashCommandDto[] = [
  { name: '/review', description: 'Review the current branch', source: 'builtin', scope: 'builtin' },
  { name: '/release-notes', description: 'Draft release notes from merged pull requests', source: 'skill', scope: 'project' },
  { name: '/resume', description: 'Resume an earlier conversation', source: 'builtin', scope: 'builtin' },
  { name: '/compact', description: 'Shorten the conversation to free context', source: 'builtin', scope: 'builtin' },
]

const SCREEN = [
  '\u001b[1m> Leave the rename. Open the pull request instead and ask Hugo to look at the lock.\u001b[0m', '',
  '\u001b[32m*\u001b[0m Bash(git push -u origin fix/settle-lock)', '  branch fix/settle-lock set up to track origin/fix/settle-lock', '',
  '\u001b[33m*\u001b[0m Bash(gh pr create --title "Lock the batch before settling" --reviewer hmartin)', '  Running... (12s)', '',
].join('\r\n')

/** A standing session: the finished turns of LONG_TRANSCRIPT over and over, 3,120 lines, the last one just now. */
const STANDING: TranscriptEntryDto[] = Array.from({ length: 120 }, (_, turn) =>
  LONG_TRANSCRIPT.slice(0, 26).map((line, at): TranscriptEntryDto => ({
    ...line, sequence: turn * 26 + at + 1, uuid: `standing-${turn}-${at}`,
    toolUseId: line.toolUseId && `${line.toolUseId}-${turn}`, apiCallId: line.apiCallId && `${line.apiCallId}-${turn}`,
    timestamp: new Date(NOW - ((120 - turn) * 26 - at) * 20_000).toISOString(),
    text: turn === 0 && at === 0 ? 'You are the night shift for payments-api. Start with the oldest failing build.' : line.text,
  }))).flat()
/** Answers as the server does: everything, or the newest `last` lines before `before`. */
export const STANDING_ROUTES: StubRoutes = {
  'GET /api/sessions/:id/transcript': ({ url }: { url: URL }) => {
    const last = Number(url.searchParams.get('last') ?? STANDING.length)
    const older = STANDING.filter((line) => line.sequence < Number(url.searchParams.get('before') ?? Infinity))
    const entries = older.slice(-last)
    return { sessionId: session(1).id, entries, lastSequence: entries.at(-1)?.sequence ?? 0, hasEarlier: older.length > last || undefined }
  },
}

/** One live session's routes; pass a queue to show it working or holding messages. */
export function sessionRoutes(queue: SessionQueueDto = queueOf({ working: true, messages: QUEUED })): StubRoutes {
  return {
    'GET /api/sessions/:id/messages': queue,
    'POST /api/sessions/:id/messages': {
      ...queue, lastDelivery: { verdict: 'Delivered', confirmedBy: 'transcript', degraded: false, reason: null, at: ago(0) },
    },
    'GET /api/sessions/:id/commands': COMMANDS,
    'GET /api/sessions/:id/transcript': { sessionId: session(1).id, entries: LONG_TRANSCRIPT, lastSequence: LONG_TRANSCRIPT.length },
    'GET /api/sessions/:id/buffer': { sessionId: session(1).id, buffer: SCREEN, lastSequence: 1 },
    'POST /api/sessions/:id/resize': status(204, undefined),
    'POST /api/sessions/:id/input': status(204, undefined),
  }
}

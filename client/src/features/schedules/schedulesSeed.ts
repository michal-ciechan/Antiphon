import type { ScheduleDto, ScheduleFireDto, SchedulePreviewDto, ScheduleTriggerInfo } from '../../api/schedules'

/** Story data for the Schedules page: one of each kind, with the ways a fire can go wrong. */

function schedule(id: string, name: string, extra: Partial<ScheduleDto>): ScheduleDto {
  return {
    id, name, kind: 'Prompt', repeat: 'Daily', repeatDescription: 'daily at 08:00 Europe/London', timeZoneId: 'Europe/London',
    nextFireAt: '2026-12-22T08:00:00Z',
    nextFireAtLocal: '2026-12-22T08:00:00+00:00', enabled: true, missedGraceMinutes: 60, fireCount: 12, lastFiredAt: '2026-12-21T08:00:00Z',
    lastOutcome: 'Delivered',
    lastOutcomeDetail: null, createdBy: 'asmith', createdAt: '2026-12-01T12:00:00Z', updatedAt: '2026-12-21T08:00:00Z',
    concurrencyToken: 'v1', agentId: null, agentName: null,
    agentSlug: null, promptText: null, whenTargetDown: 'Queue', cardId: null, cardIdentifier: null, targetStatus: null, start: 'None',
    spendAcceptedAt: null,
    spendAcceptedBy: null, fireAt: null, everyMinutes: null, anchorAt: null, atLocal: '08:00', daysOfWeek: 0, creatorKind: 'Person',
    creatorEndNote: null, ...extra,
  }
}

export const SCHEDULE_ROWS: ScheduleDto[] = [
  schedule('standup', 'Morning stand-up summary', {
    agentId: 'a1', agentName: 'payments-lead', agentSlug: 'payments-lead',
    promptText: 'Summarise what moved since yesterday and what is stuck.', waitForIdle: true,
  }),
  schedule('weekly', 'Weekly dependency review', {
    kind: 'Delegate', repeat: 'Interval', repeatDescription: 'every 10080 min', everyMinutes: 10080, atLocal: null, lastOutcome: 'Refused',
    lastOutcomeDetail: 'quota_low: 6% of the weekly allowance is left', nextFireAt: '2026-12-28T09:00:00Z',
    nextFireAtLocal: '2026-12-28T09:00:00+00:00',
    delegate: { goal: 'Review the open dependency updates and say which are safe to merge', role: 'Review',
      workingDirectory: '/srv/payments-api' }, createdBy: 'hmartin',
  }),
  schedule('nightly', 'Nightly ledger reconciliation', {
    kind: 'Command', lastOutcome: 'CommandFailed', repeatDescription: 'daily at 02:00 Europe/London', atLocal: '02:00',
    command: { repo: 'lumen/ledger', command: 'reconcile-accounts', runner: 'server2' }, nextFireAtLocal: '2026-12-22T02:00:00+00:00',
    nextFireAt: '2026-12-22T02:00:00Z',
  }),
  schedule('release', 'Start the 4.20 release card', {
    kind: 'Card', repeat: 'Once', repeatDescription: 'once', cardId: 'card-2431', cardIdentifier: 'CARD-2431', targetStatus: 'InProgress',
    start: 'Release', atLocal: null,
    fireAt: '2026-12-23T09:00:00Z', nextFireAt: '2026-12-23T09:00:00Z', nextFireAtLocal: '2026-12-23T09:00:00+00:00', lastOutcome: null,
    lastFiredAt: null, fireCount: 0,
    spendAcceptedAt: '2026-12-20T10:00:00Z', spendAcceptedBy: 'asmith',
  }),
  schedule('rereview', 'Second look at payments-api #612', {
    kind: 'ReviewRun', repeat: 'Event', repeatDescription: 'on PrPushed of lumen/payments-api#612', atLocal: null, nextFireAt: null,
    nextFireAtLocal: null,
    lastOutcome: 'ReviewStarted', reviewRun: { repo: 'lumen/payments-api', prNumber: 612 }, createdBy: "key 'laptop claude code' (asmith)",
    creatorKind: 'ByoaKey',
  }),
  schedule('followup', 'Check the webhook retries', {
    repeat: 'Interval', repeatDescription: 'every 30 min', everyMinutes: 30, atLocal: null, enabled: false, nextFireAt: null,
    nextFireAtLocal: null, lastOutcome: 'SkippedNoSession',
    agentId: 'a3', agentName: 'webhook-retries', agentSlug: 'webhook-retries', promptText: 'Are the retries still failing?',
    createdBy: 'task 3f2a', creatorKind: 'Task',
    creatorEndNote: 'disabled: creating task 3f2a finished (Succeeded)',
  }),
]

const fire = (fireNumber: number, outcome: ScheduleFireDto['outcome'], at: string,
  extra: Partial<ScheduleFireDto> = {}): ScheduleFireDto => ({
  id: `fire-${fireNumber}`, fireNumber, dueAt: at, claimedAt: at, completedAt: at, outcome, detail: null, queuedMessageId: null,
  spawnedSessionId: null, manual: false, ...extra,
})
const ran = { where: 'server2', timedOut: false, error: null, display: 'scripts/reconcile.sh --yesterday', lastLine: null, summary: null,
  links: [] as string[] }

/** The failed nightly command, with its last three runs. */
export const NIGHTLY_DETAIL: ScheduleDto = {
  ...SCHEDULE_ROWS[2],
  fires: [
    fire(12, 'CommandFailed', '2026-12-21T02:00:01Z', {
      detail: 'reconcile-accounts at 51be0c77a9 on server2: exit 1 in 14m02s', commandSha: '51be0c77a9d2ff10b3f0c9a4e8d715602b9cfe11',
      commandRun: {
        ...ran, verdict: 'failed', exitCode: 1, durationMs: 842_000, status: 'failed',
        links: ['https://ci.lumen.example/reconcile/2026-12-21'],
        logTail: 'checked 18,204 accounts\n3 accounts differ by more than 0.01\n  acct 40018  ledger 120.50  bank 120.05',
      },
    }),
    fire(11, 'CommandOk', '2026-12-20T02:00:01Z', {
      detail: 'reconcile-accounts at 9f2c1ab4e7 on server2: exit 0 in 13m40s', commandSha: '9f2c1ab4e7d03c55b1a2c3d4e5f60718293a4b5c',
      commandRun: { ...ran, verdict: 'ok', exitCode: 0, durationMs: 820_000, status: 'ok', logTail: 'checked 18,190 accounts\nall match' },
    }),
    fire(10, 'SkippedLate', '2026-12-19T05:12:00Z', { detail: 'the server was down at 02:00; 3h12m late is past the 60 minute grace' }),
  ],
}

export const TRIGGERS: ScheduleTriggerInfo[] = [
  { event: 'TaskFinished', description: 'An agent task finished.', subject: 'task id', filter: 'role',
    fields: ['task.id', 'task.title', 'task.result'], live: true },
  { event: 'PrPushed', description: 'Someone pushed to a pull request.', subject: 'owner/name#number', filter: null,
    fields: ['pr.repo', 'pr.number', 'pr.headSha'], live: true },
]

/** What Preview says before a task that costs money every day. */
export const SPEND_PREVIEW: SchedulePreviewDto = {
  nextOccurrences: [
    { utc: '2026-12-22T09:00:00Z', local: 'Tue 22 Dec 09:00 GMT' }, { utc: '2026-12-23T09:00:00Z', local: 'Wed 23 Dec 09:00 GMT' },
    { utc: '2026-12-24T09:00:00Z', local: 'Thu 24 Dec 09:00 GMT' },
  ],
  target: {}, effect: 'Each fire creates a Review task in /srv/payments-api.', spend: 'one agent task per fire, 7 a week',
  warnings: ['The last 2 tasks of this role ran over 40 minutes.'],
}

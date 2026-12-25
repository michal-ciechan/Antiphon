import { prLabel } from '../../shared/prLinks'
import type {
  CreateScheduleRequest,
  PatchScheduleRequest,
  ScheduleDto,
  ScheduledCommandRequest,
  ScheduleKind,
  ScheduleTriggerEvent,
} from '../../api/schedules'

// GitHub #185: the Schedules page's form, and the create and PATCH bodies it stands for.
export type Timing = 'Once' | 'In' | 'Interval' | 'Daily' | 'Event'

/** The editor's state: one form for every kind, create and edit. */
export interface ScheduleForm {
  name: string
  kind: ScheduleKind
  timing: Timing
  fireAt: string
  inMinutes: number
  everyMinutes: number
  atLocal: string
  agent: string
  promptText: string
  cardId: string
  targetStatus: string
  start: string
  role: string
  goal: string
  workingDirectory: string
  repo: string
  prNumber: number | ''
  baseSha: string
  headSha: string
  dryRun: boolean
  /** GitHub #257: Command kind: the declared command's name and where it runs (server, any, or a runner id) */
  command: string
  runner: string
  triggerEvent: ScheduleTriggerEvent
  triggerSubject: string
  triggerFilter: string
  triggerOnce: boolean
  waitForIdle: boolean
  skipIfActive: boolean
  skipIfPreviousOpen: boolean
  whenTargetDown: string
  handOver: boolean
}

export const EMPTY_FORM: ScheduleForm = {
  name: '',
  kind: 'Prompt',
  timing: 'In',
  fireAt: '',
  inMinutes: 30,
  everyMinutes: 60,
  atLocal: '09:00',
  agent: '',
  promptText: '',
  cardId: '',
  targetStatus: 'InProgress',
  start: 'None',
  role: 'Investigate',
  goal: '',
  workingDirectory: '',
  repo: '',
  prNumber: '',
  baseSha: '',
  headSha: '',
  dryRun: true,
  command: '',
  runner: 'server',
  triggerEvent: 'TaskFinished',
  triggerSubject: '',
  triggerFilter: '',
  triggerOnce: true,
  waitForIdle: false,
  skipIfActive: false,
  skipIfPreviousOpen: false,
  whenTargetDown: '',
  handOver: false,
}

/** GitHub #185: the create body the form stands for. */
export function createBody(form: ScheduleForm, acceptSpend: boolean): CreateScheduleRequest {
  const body: CreateScheduleRequest = { name: form.name.trim(), kind: form.kind }
  if (form.kind === 'Prompt') {
    body.agent = form.agent.trim()
    body.promptText = form.promptText
    if (form.waitForIdle) body.waitForIdle = true
    if (form.skipIfActive) body.skipIfActive = true
    if (form.whenTargetDown) body.whenTargetDown = form.whenTargetDown as CreateScheduleRequest['whenTargetDown']
  } else if (form.kind === 'Card') {
    body.cardId = form.cardId.trim()
    body.targetStatus = form.targetStatus as CreateScheduleRequest['targetStatus']
    body.start = form.start as CreateScheduleRequest['start']
  } else if (form.kind === 'Delegate') {
    body.delegate = { goal: form.goal, title: form.name.trim() || undefined, role: form.role, workingDirectory: form.workingDirectory.trim() }
  } else if (form.kind === 'Command') {
    body.command = commandRequest(form)
  } else {
    const host = form.prNumber ? 'GitHub' : 'Local'
    body.reviewRun = {
      host,
      repo: form.repo.trim(),
      ...(form.prNumber ? { prNumber: form.prNumber } : {}),
      ...(form.baseSha.trim() ? { baseSha: form.baseSha.trim() } : {}),
      ...(form.headSha.trim() ? { headSha: form.headSha.trim() } : {}),
      dryRun: form.dryRun,
    }
  }
  if (form.skipIfPreviousOpen && form.kind !== 'Command') body.skipIfPreviousOpen = true
  if (form.handOver) body.onCreatorEnd = 'HandOver'
  if (acceptSpend) body.acceptSpend = true
  switch (form.timing) {
    case 'In':
      body.repeat = 'Once'
      body.inMinutes = form.inMinutes
      break
    case 'Once':
      body.repeat = 'Once'
      if (form.fireAt) body.fireAt = new Date(form.fireAt).toISOString()
      break
    case 'Interval':
      body.repeat = 'Interval'
      body.everyMinutes = form.everyMinutes
      break
    case 'Daily':
      body.repeat = 'Daily'
      body.atLocal = form.atLocal
      break
    case 'Event':
      body.repeat = 'Event'
      body.triggerEvent = form.triggerEvent
      if (form.triggerSubject.trim()) body.triggerSubject = form.triggerSubject.trim()
      if (form.triggerFilter.trim()) body.triggerFilter = form.triggerFilter.trim()
      body.triggerOnce = form.triggerOnce
      break
  }
  return body
}

/** GitHub #185: the PATCH an edit sends: the form's fields (kind and target stay as they are). */
export function patchBody(form: ScheduleForm, row: ScheduleDto, acceptSpend: boolean): PatchScheduleRequest {
  const created = createBody(form, acceptSpend)
  const patch: PatchScheduleRequest = { concurrencyToken: row.concurrencyToken }
  if (created.name && created.name !== row.name) patch.name = created.name
  if (row.kind === 'Prompt') {
    if (created.promptText && created.promptText !== row.promptText) patch.promptText = created.promptText
    patch.waitForIdle = form.waitForIdle
    patch.skipIfActive = form.skipIfActive
  }
  if (row.kind === 'Delegate' && created.delegate) patch.delegate = { ...(row.delegate ?? {}), ...created.delegate }
  if (row.kind === 'ReviewRun' && created.reviewRun) patch.reviewRun = created.reviewRun
  if (row.kind === 'Command') patch.command = { ...commandRequest(form), host: row.command?.host }
  patch.skipIfPreviousOpen = form.skipIfPreviousOpen
  patch.onCreatorEnd = form.handOver ? 'HandOver' : 'Disable'
  if (created.repeat === 'Event') {
    patch.repeat = 'Event'
    patch.triggerEvent = created.triggerEvent
    patch.triggerSubject = created.triggerSubject ?? ''
    patch.triggerFilter = created.triggerFilter ?? ''
    patch.triggerOnce = created.triggerOnce
  } else if (created.inMinutes) {
    patch.inMinutes = created.inMinutes
  } else {
    patch.repeat = created.repeat
    if (created.fireAt) patch.fireAt = created.fireAt
    if (created.everyMinutes) patch.everyMinutes = created.everyMinutes
    if (created.atLocal) patch.atLocal = created.atLocal
  }
  if (acceptSpend) patch.acceptSpend = true
  return patch
}

/** GitHub #257: the command a Command schedule names; overlap is the opposite of skipping while the previous run is open. */
function commandRequest(form: ScheduleForm): ScheduledCommandRequest {
  return {
    repo: form.repo.trim(),
    command: form.command.trim(),
    runner: form.runner.trim() || 'server',
    allowOverlap: !form.skipIfPreviousOpen,
  }
}

/** An ISO instant as a datetime-local value in the browser's zone. */
function toLocalInput(iso: string): string {
  const d = new Date(iso)
  if (Number.isNaN(d.getTime())) return ''
  const pad = (n: number) => String(n).padStart(2, '0')
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}T${pad(d.getHours())}:${pad(d.getMinutes())}`
}

export function formFromRow(row: ScheduleDto): ScheduleForm {
  const delegate = (row.delegate ?? {}) as Record<string, unknown>
  const review = (row.reviewRun ?? {}) as Record<string, unknown>
  const command = row.command
  return {
    ...EMPTY_FORM,
    name: row.name,
    kind: row.kind,
    timing: row.repeat,
    fireAt: row.fireAt ? toLocalInput(row.fireAt) : '',
    everyMinutes: row.everyMinutes ?? 60,
    atLocal: row.atLocal ?? '09:00',
    agent: row.agentSlug ?? row.agentId ?? '',
    promptText: row.promptText ?? '',
    cardId: row.cardIdentifier ?? row.cardId ?? '',
    targetStatus: row.targetStatus ?? 'InProgress',
    start: row.start,
    role: String(delegate.role ?? 'Investigate'),
    goal: String(delegate.goal ?? ''),
    workingDirectory: String(delegate.workingDirectory ?? ''),
    repo: command?.repo ?? String(review.repo ?? ''),
    prNumber: typeof review.prNumber === 'number' ? review.prNumber : '',
    baseSha: String(review.baseSha ?? ''),
    headSha: String(review.headSha ?? ''),
    dryRun: Boolean(review.dryRun),
    command: command?.command ?? '',
    runner: command?.runner ?? 'server',
    triggerEvent: row.triggerEvent ?? 'TaskFinished',
    triggerSubject: row.triggerSubject ?? '',
    triggerFilter: row.triggerFilter ?? '',
    triggerOnce: row.triggerOnce ?? false,
    waitForIdle: row.waitForIdle ?? false,
    skipIfActive: row.skipIfActive ?? false,
    skipIfPreviousOpen: row.skipIfPreviousOpen ?? false,
    whenTargetDown: row.whenTargetDown,
    handOver: row.onCreatorEnd === 'HandOver',
  }
}

/** What the schedule acts on, in words. */
export function targetText(row: ScheduleDto): string {
  switch (row.kind) {
    case 'Prompt':
      return row.agentName ?? row.agentId ?? 'no agent'
    case 'Card':
      return `${row.cardIdentifier ?? row.cardId ?? 'no card'} → ${row.targetStatus ?? '?'}${row.start !== 'None' ? ` (${row.start})` : ''}`
    case 'Delegate':
      return `${String(row.delegate?.role ?? 'task')} task`
    case 'ReviewRun': {
      const run = row.reviewRun ?? {}
      return `review ${prLabel(String(run.repo ?? ''), run.prNumber ? Number(run.prNumber) : null, false)}`
    }
    case 'Command':
      return row.command ? `${row.command.command} (${row.command.repo}) on ${row.command.runner ?? 'server'}` : 'no command'
  }
}

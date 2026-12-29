// @vitest-environment node

import { describe, expect, it } from 'vitest'
import { TbAlertTriangle, TbClockPause, TbHourglassHigh, TbUserOff } from 'react-icons/tb'
import type { AttentionItemDto, AttentionKind } from '../../api/attention'
import {
  ATTENTION_GROUPS,
  ATTENTION_VISUALS,
  ageSeconds,
  groupOf,
  groupCensusCount,
  homeBucketCounts,
  homeBucketOf,
  keyOf,
  targetOf,
  visualOf,
  type HomeAttentionBucket,
} from './attentionVisuals'

/**
 * Every kind the server can send has to be drawable. The `Record` type catches a MISSING key at
 * compile time; this file catches the other half — a key that exists but is empty, and a kind that
 * lands in no group — because both render as a blank row on the one screen whose job is to be read
 * in a hurry.
 */
const ALL_KINDS: AttentionKind[] = [
  'ChannelOutboundDelivery',
  'RunnerUnavailable',
  'RepositoryChildJournalStale',
  'LandHeld',
  'LandNoProgress',
  'LandOutcomeUnconfirmed',
  'LandLegacyUnverified',
  'ReviewEvidenceUnbound',
  'DispatchWarningUnconfirmed',
  'CommitRecoveryPending',
  'DispatchHeld',
  'HerdrSupervisionHeld',
  'StandingContinuityDecision',
  'StandingAgentUnavailable',
  'BlockedQuestion',
  'BlockedRunnerSync',
  'BlockedReportCompleted',
  'BlockedAged',
  'ParkedMessage',
  'DeadSession',
  'NeverStarted',
  'BriefUndelivered',
  'UncorrelatedReport',
  'PastExpectedIdle',
  'ProviderInputWait',
  'ChecksSpent',
  'SessionDisagreement',
  'RecentCriticalIncident',
  'RecentFailure',
  'Overdue',
  'ProgressStalled',
  'CardNeedsDecision',
  'CardStalled',
  'CardPublicationReview',
  'FailureUnacknowledged',
  'OrchestratorInvestigation',
  'OrchestratorWorkspace',
  'InboundUnconsumed',
  'CallerNoteUndelivered',
  'CardlessDetailsNoPrompt',
  'QueuedInputStuck',
  'AgentOutlivedTask',
  'ReportUnsettled',
  'UnmarkedWaiting',
  'ModelAvailabilityHold',
  'RoutingExhausted',
  'ScheduleMisfired',
  'LivenessProbeFailed',
  'ImportedIssueNeedsReview',
  'DelegationCapability',
  'CapacityRecoveryExhausted',
  'StandingSpecialistHealth',
  'RemoteControlModal',
  'CompactionContinuationStalled',
  'PoolDelegateUnreleased',
  'SessionStopStuck',
  'SessionUnowned',
  'ZombieCensusReport',
  'HostCleanupSummary',
  'HostCleanupDiskPressure',
  'HostCleanupHoldExpired',
  'WorktreeCleanupBacklog',
  'CardClosedWhileWorking',
  'TaskInputUnreadable',
  'SeatIdle',
  'OccupancyDivergence',
  'SlotOrphan',
  'PendingNotesAged',
  'PooledSessionWorkingPastTtl',
  'FailedTaskSessionHeld',
  'CeilingHold',
  'WorkspaceDiskLow',
  'WorkspaceSlotTransitionStuck',
  'OperatorRunnerReset',
  'WorkspaceSlotPoolDegraded',
  'RepositoryMaintenanceNeeded',
  'TrackerPushRefused',
]

function item(overrides: Partial<AttentionItemDto> & { kind: AttentionKind }): AttentionItemDto {
  return {
    severity: 'Warning',
    taskId: null,
    sessionId: null,
    agentId: null,
    messageId: null,
    title: 'a row',
    headline: 'a headline',
    evidence: '',
    sinceUtc: null,
    subtreeCostUsd: null,
    actions: [],
    ...overrides,
  }
}

describe('attentionVisuals', () => {
  it('C1081_visuals', () => {
    for (const wire of ['BlockedRunnerSync', 'BlockedReportCompleted', 'BlockedAged']) {
      const kind = wire as AttentionKind
      const visual = ATTENTION_VISUALS[kind]
      expect(visual, kind).toBeDefined()
      expect(ALL_KINDS).toContain(kind)
      expect(visual.label.trim()).toBeTruthy()
      expect(visual.icon).toBeTruthy()
      expect(visual.hint.trim()).toBeTruthy()
      const row = item({ kind, taskId: 't', sinceUtc: '2026-12-14T12:00:00Z', conditionKey: kind + ':t:e' })
      expect(targetOf(row)).toBe('/orchestrator?tab=delegations&task=t')
      expect(ageSeconds(row, Date.parse('2026-12-14T13:00:00Z'))).toBe(3600)
      expect(keyOf(row)).toBe(row.conditionKey)
      expect(keyOf({ ...row, severity: 'Error', headline: 'promoted' })).toBe(keyOf(row))
      expect(keyOf({ ...row, conditionKey: kind + ':t:next' })).not.toBe(keyOf(row))
      expect(homeBucketOf({ ...row, severity: 'Info' })).toBe('review')
      expect(homeBucketOf(row)).toBe('review')
      expect(homeBucketOf({ ...row, severity: 'Error' })).toBe('broken')
    }
    expect(homeBucketOf(item({ kind: 'BlockedQuestion', severity: 'Critical' }))).toBe('blocked')
  })

  it('C2667_publication', () => {
    const kind = 'CardPublicationReview'
    const row = item({ kind, boardId: 'b', cardId: 'c', taskId: 't', conditionKey: 'card-publication:c' })
    expect(ATTENTION_VISUALS[kind], 'publication-visual').toBeDefined()
    expect(visualOf(kind).label).toBe('Card publication')
    expect(visualOf(kind).color).toBe('warning')
    expect(homeBucketOf(row)).toBe('review')
    expect(keyOf(row)).toBe('card-publication:c')
    expect(keyOf({ ...row, headline: 'Consider Done' })).toBe(keyOf(row))
    expect(keyOf({ ...row, cardId: 'd', conditionKey: 'card-publication:d' })).not.toBe(keyOf(row))
    expect(targetOf(row)).toBe('/boards/b?card=c')
    expect(targetOf(item({ kind }))).toBeNull()
  })

  it('C2440 draws a workspace pool warning', () => {
    const visual = visualOf('WorkspaceSlotPoolDegraded')
    expect(visual.color).toBe('warning')
    expect(visual.label).toMatch(/pool/i)
    expect(visual.hint).toMatch(/quarantin/i)
    expect(visual.hint).toMatch(/disk floor|low free space/i)
  })

  it('C2546 draws a delayed workspace slot as a warning for review', () => {
    const kind = 'WorkspaceSlotTransitionStuck'
    const visual = visualOf(kind)
    expect(visual.label).toBe('Workspace slot delayed')
    expect(visual.color).toBe('warning')
    expect(homeBucketOf(item({ kind, severity: 'Warning' }))).toBe('review')
  })

  it('draws TaskInputUnreadable as a warning with a task target', () => {
    const visual = ATTENTION_VISUALS.TaskInputUnreadable
    expect(visual.label, 'unreadable-visual-label').toBe('Input unreadable')
    expect(visual.color).toBe('warning')
    expect(targetOf(item({ kind: 'TaskInputUnreadable', taskId: 'task-888' })),
      'unreadable-task-target').toBe('/orchestrator?tab=delegations&task=task-888')
  })

  it('keeps unreadable input in the review home bucket', () => {
    expect(homeBucketOf(item({ kind: 'TaskInputUnreadable' })),
      'unreadable-home-review').toBe('review')
  })

  it('keeps runner outages in the broken bucket with danger styling', () => {
    const visual = ATTENTION_VISUALS.RunnerUnavailable
    expect(visual.label, 'runner-outage-label').toBe('Runner unavailable')
    expect(visual.color, 'runner-outage-color').toBe('danger')
    expect(homeBucketOf(item({ kind: 'RunnerUnavailable', severity: 'Error' })),
      'runner-outage-bucket').toBe('broken')
  })

  it('links a host cleanup summary to its run', () => {
    const row = item({ kind: 'HostCleanupSummary', hostCleanupRunId: 'run-c826', severity: 'Warning' })
    expect(targetOf(row), 'C826.links a host cleanup summary to its run').toContain('run-c826')
    expect(ATTENTION_VISUALS[row.kind].label.length).toBeGreaterThan(0)
    expect(groupOf(row)).toBe('suspect')
  })

  it('shows cleanup disk pressure at the reported severity', () => {
    const warning = item({ kind: 'HostCleanupDiskPressure', severity: 'Warning' })
    const critical = item({ kind: 'HostCleanupDiskPressure', severity: 'Critical' })
    expect(homeBucketOf(warning), 'C826.shows cleanup disk pressure at the reported severity:warning').toBe('review')
    expect(homeBucketOf(critical), 'C826.shows cleanup disk pressure at the reported severity:critical').toBe('blocked')
    expect(ATTENTION_VISUALS[warning.kind].color).toBe('danger')
  })

  it('keeps an expired cleanup hold visible for review', () => {
    const row = item({ kind: 'HostCleanupHoldExpired', severity: 'Warning',
      hostCleanupRunId: 'run-hold', hostCleanupHoldExpiryUtc: '2026-10-08T00:00:00Z', actions: [] })
    expect(homeBucketOf(row), 'C826.keeps an expired cleanup hold visible for review').toBe('review')
    expect(row.hostCleanupHoldExpiryUtc).toBe('2026-10-08T00:00:00Z')
    expect(row.actions).toEqual([])
  })

  it('shows sustained worktree backlog with its responsible owner', () => {
    const row = item({ kind: 'WorktreeCleanupBacklog', severity: 'Warning',
      hostCleanupRunId: 'run-backlog', hostCleanupOwner: 'CARD-0692',
      hostCleanupRefusal: 'owner_unavailable' })
    expect(targetOf(row), 'C826.shows sustained worktree backlog with its responsible owner')
      .toContain('owner=CARD-0692')
    expect(targetOf(row)).toContain('run-backlog')
    expect(targetOf(row)).toContain('refusal=owner_unavailable')
    expect(row.hostCleanupRefusal).toBe('owner_unavailable')
    expect(ATTENTION_VISUALS[row.kind].label.toLowerCase()).toContain('backlog')
  })

  it.each([
    ['RunnerUnavailable', 'Error', 'broken'],
    ['RepositoryChildJournalStale', 'Error', 'broken'],
    ['PoolDelegateUnreleased', 'Error', 'broken'],
    ['SessionStopStuck', 'Error', 'broken'],
    ['SessionUnowned', 'Warning', 'review'],
    ['ZombieCensusReport', 'Warning', 'review'],
  ] as const)('draws %s in the %s severity bucket', (kind, severity, bucket) => {
    expect(ATTENTION_VISUALS[kind], kind).toBeDefined()
    expect(homeBucketOf(item({ kind, severity }))).toBe(bucket)
  })

  it('C1372 describes SessionUnowned using current agent pointer ownership', () => {
    expect(ATTENTION_VISUALS.SessionUnowned.hint).toBe(
      'A live session has no agent pointer, card or open task. Inspect its evidence.',
    )
  })

  it('C1677 draws WorkspaceDiskLow as a report-only warning in the review bucket', () => {
    const visual = ATTENTION_VISUALS.WorkspaceDiskLow
    expect(visual, 'workspace-disk-visual').toBeDefined()
    expect(visual.label, 'workspace-disk-label').toBe('Worktree disk low')
    expect(visual.color, 'workspace-disk-color').toBe('warning')
    expect(visual.icon, 'workspace-disk-icon').toBe(TbAlertTriangle)
    expect(visual.hint.toLowerCase(), 'workspace-disk-report-only').toContain('report only')
    const row = item({ kind: 'WorkspaceDiskLow', severity: 'Warning', conditionKey: 'workspace-disk-low:server2' })
    expect(homeBucketOf(row), 'workspace-disk-bucket').toBe('review')
    expect(keyOf(row), 'workspace-disk-key').toBe('workspace-disk-low:server2')
  })

  it('C2441_unbound_review', () => {
    const kind: AttentionKind = 'ReviewEvidenceUnbound'
    const visual = ATTENTION_VISUALS[kind]
    expect(visual, 'unbound-visual').toBeDefined()
    expect(visualOf(kind)).toBe(visual)
    expect(visual.label).toMatch(/review/i)
    expect(visual.color).toBe('warning')
    expect(visual.icon).toBeTypeOf('function')
    expect(visual.hint).toMatch(/cannot approve landing/i)
    expect(visual.hint).toMatch(/rebind.*fresh review/i)
    expect(ALL_KINDS).toContain(kind)

    const conditionKey = 'review-evidence-unbound:outcome-1'
    const row = item({ kind, severity: 'Warning', conditionKey, taskId: 'review-1', cardId: 'card-1', boardId: 'board-1' })
    expect(homeBucketOf(row)).toBe('review')
    expect(keyOf(row)).toBe(conditionKey)
    expect(keyOf({ ...row, headline: 'Updated headline' })).toBe(conditionKey)
    expect(targetOf(row)).toBe('/boards/board-1?card=card-1')
    expect(targetOf({ ...row, cardId: null, boardId: null })).toBe('/orchestrator?tab=delegations&task=review-1')
  })

  it('maps every kind to a label, a colour, an icon and a hint', () => {
    for (const kind of ALL_KINDS) {
      const visual = ATTENTION_VISUALS[kind]
      expect(visual, kind).toBeDefined()
      expect(visual.label.length, kind).toBeGreaterThan(0)
      expect(visual.icon, kind).toBeTypeOf('function')
      expect(visual.hint.length, kind).toBeGreaterThan(0)
    }
  })

  it('shows the planned recovery hint for a fenced repository', () => {
    expect(ATTENTION_VISUALS.RepositoryChildJournalStale.hint).toBe(
      'A dead child-journal record fences every land and dispatch in this repository; run the recovery command in the evidence.',
    )
  })

  it('keeps kinds off the violet tier axis', () => {
    // Tier is a ladder, health is a scale, and taskVisuals keeps them on disjoint palettes. A kind
    // badge in violet would read as "this row is a Frontier task".
    for (const kind of ALL_KINDS) {
      expect(ATTENTION_VISUALS[kind].color, kind).not.toBe('violet')
    }
  })

  it('lands every kind in a declared group', () => {
    const declared = new Set(ATTENTION_GROUPS.map((group) => group.key))
    for (const kind of ALL_KINDS) {
      expect(declared.has(groupOf(item({ kind }))), kind).toBe(true)
    }
  })

  it('sorts by severity, except that a settled failure is history rather than suspicion', () => {
    expect(groupOf(item({ kind: 'BlockedQuestion', severity: 'Critical' }))).toBe('now')
    expect(groupOf(item({ kind: 'DeadSession', severity: 'Error' }))).toBe('broken')
    expect(groupOf(item({ kind: 'ChecksSpent', severity: 'Warning' }))).toBe('suspect')
    // Same severity as ChecksSpent, different group: "suspect" implies an open problem and a task
    // that already failed is not one.
    expect(groupOf(item({ kind: 'RecentFailure', severity: 'Warning' }))).toBe('failures')
    expect(groupOf(item({ kind: 'FailureUnacknowledged', severity: 'Error' }))).toBe('broken')
  })

  it('collapses only the failures group by default', () => {
    expect(ATTENTION_GROUPS.filter((group) => group.collapsed).map((g) => g.key)).toEqual(['failures'])
  })

  it('draws CommitRecoveryPending as a held commit recovery', () => {
    const visual = ATTENTION_VISUALS.CommitRecoveryPending
    expect(visual.label).toBe('Commit recovery pending')
    expect(visual.color).toBe('danger')
    expect(visual.hint.toLowerCase()).toContain('commit')
    const row = item({
      kind: 'CommitRecoveryPending',
      severity: 'Error',
      taskId: 'task-547',
    })
    expect(groupOf(row)).toBe('broken')
    expect(targetOf(row)).toBe('/orchestrator?tab=delegations&task=task-547')
    expect(keyOf(row)).toContain('CommitRecoveryPending')
  })

  it('draws DispatchWarningUnconfirmed as a missing dispatch receipt', () => {
    const visual = ATTENTION_VISUALS.DispatchWarningUnconfirmed
    expect(visual.label).toBe('Dispatch receipt missing')
    expect(visual.color).toBe('danger')
    expect(visual.hint.toLowerCase()).toContain('dispatch')
    const row = item({
      kind: 'DispatchWarningUnconfirmed',
      severity: 'Error',
      taskId: 'task-dispatch',
    })
    expect(groupOf(row)).toBe('broken')
    expect(targetOf(row)).toBe('/orchestrator?tab=delegations&task=task-dispatch')
    expect(keyOf(row)).toContain('DispatchWarningUnconfirmed')
  })

  it('sends a card row to its board, a task row to the drawer, and an agent row to incidents', () => {
    expect(targetOf(item({ kind: 'CardNeedsDecision', cardId: 'card-1', boardId: 'board-1' }))).toBe(
      '/boards/board-1?card=card-1',
    )
    expect(targetOf(item({ kind: 'BlockedQuestion', taskId: 'task-1' }))).toBe(
      '/orchestrator?tab=delegations&task=task-1',
    )
    expect(targetOf(item({ kind: 'RecentCriticalIncident', agentId: 'agent-1' }))).toBe(
      '/agents?agent=agent-1',
    )
    // A parked message on an unclaimed session names nothing that has a screen — a row with no
    // target must render inert rather than navigating somewhere arbitrary.
    expect(targetOf(item({ kind: 'ParkedMessage', sessionId: 'session-1' }))).toBeNull()
  })

  it('ages a row from when the condition began, and says nothing when that is unknown', () => {
    const now = Date.parse('2026-08-17T12:00:00Z')
    expect(ageSeconds(item({ kind: 'DeadSession', sinceUtc: '2026-08-17T09:00:00Z' }), now)).toBe(10800)
    expect(ageSeconds(item({ kind: 'DeadSession' }), now)).toBeNull()
    // A clock skew must not render a negative age; the row is simply new.
    expect(ageSeconds(item({ kind: 'DeadSession', sinceUtc: '2026-08-17T12:05:00Z' }), now)).toBe(0)
  })

  it('keys a row by its subject so a poll does not remount it', () => {
    const first = item({ kind: 'DeadSession', taskId: 'task-1', sessionId: 'session-1' })
    // The headline counts elapsed time and changes on every poll; keying on it would remount every
    // row every fifteen seconds.
    expect(keyOf(first)).toBe(keyOf({ ...first, headline: 'the headline changed' }))
    expect(keyOf(first)).not.toBe(keyOf({ ...first, taskId: 'task-2' }))
  })

  it('separates two incident groups on the same agent', () => {
    // RecentCriticalIncident is grouped per agent AND per incident kind, and the DTO carries the
    // kind only inside the prose headline — so these two rows match on every id field. Without
    // sinceUtc in the key they share one React key and one of them stops updating.
    const bindFailures = item({
      kind: 'RecentCriticalIncident',
      agentId: 'agent-1',
      sinceUtc: '2026-08-16T10:02:23Z',
    })
    const deliveryFailures = { ...bindFailures, sinceUtc: '2026-08-17T04:11:00Z' }
    expect(keyOf(bindFailures)).not.toBe(keyOf(deliveryFailures))
  })

  it('maps every visual kind onto exactly one home bucket', () => {
    const buckets = new Set<HomeAttentionBucket>(['blocked', 'broken', 'review', 'hidden'])
    for (const kind of Object.keys(ATTENTION_VISUALS) as AttentionKind[]) {
      expect(buckets.has(homeBucketOf(item({ kind }))), kind).toBe(true)
    }
  })

  it('puts known kinds in the home buckets and hides RecentFailure', () => {
    expect(homeBucketOf(item({ kind: 'BlockedQuestion', severity: 'Critical' }))).toBe('blocked')
    expect(homeBucketOf(item({ kind: 'CardNeedsDecision', severity: 'Critical' }))).toBe('blocked')
    expect(homeBucketOf(item({ kind: 'InboundUnconsumed', severity: 'Critical' }))).toBe('blocked')
    expect(homeBucketOf(item({ kind: 'ParkedMessage', severity: 'Error' }))).toBe('broken')
    expect(homeBucketOf(item({ kind: 'DeadSession', severity: 'Error' }))).toBe('broken')
    expect(homeBucketOf(item({ kind: 'NeverStarted', severity: 'Error' }))).toBe('broken')
    expect(homeBucketOf(item({ kind: 'UncorrelatedReport', severity: 'Error' }))).toBe('broken')
    expect(homeBucketOf(item({ kind: 'SessionDisagreement', severity: 'Error' }))).toBe('broken')
    expect(homeBucketOf(item({ kind: 'RecentCriticalIncident', severity: 'Error' }))).toBe('broken')
    expect(homeBucketOf(item({ kind: 'FailureUnacknowledged', severity: 'Error' }))).toBe('broken')
    expect(homeBucketOf(item({ kind: 'ModelAvailabilityHold', severity: 'Error' }))).toBe('broken')
    expect(homeBucketOf(item({ kind: 'CapacityRecoveryExhausted', severity: 'Error' }))).toBe('broken')
    expect(homeBucketOf(item({ kind: 'BriefUndelivered', severity: 'Error' }))).toBe('broken')
    expect(homeBucketOf(item({ kind: 'BriefUndelivered', severity: 'Warning' }))).toBe('review')
    expect(homeBucketOf(item({ kind: 'PastExpectedIdle', severity: 'Warning' }))).toBe('review')
    expect(homeBucketOf(item({ kind: 'ChecksSpent', severity: 'Warning' }))).toBe('review')
    expect(homeBucketOf(item({ kind: 'Overdue', severity: 'Warning' }))).toBe('review')
    expect(homeBucketOf(item({ kind: 'ProgressStalled', severity: 'Warning' }))).toBe('review')
    expect(homeBucketOf(item({ kind: 'CardStalled', severity: 'Warning' }))).toBe('review')
    expect(homeBucketOf(item({ kind: 'OrchestratorInvestigation', severity: 'Warning' }))).toBe('review')
    expect(homeBucketOf(item({ kind: 'OrchestratorWorkspace', severity: 'Warning' }))).toBe('review')
    expect(homeBucketOf(item({ kind: 'CallerNoteUndelivered', severity: 'Warning' }))).toBe('review')
    expect(homeBucketOf(item({ kind: 'CardlessDetailsNoPrompt', severity: 'Warning' }))).toBe('review')
    expect(homeBucketOf(item({ kind: 'QueuedInputStuck', severity: 'Warning' }))).toBe('review')
    expect(homeBucketOf(item({ kind: 'AgentOutlivedTask', severity: 'Warning' }))).toBe('review')
    expect(homeBucketOf(item({ kind: 'ReportUnsettled', severity: 'Warning' }))).toBe('review')
    expect(homeBucketOf(item({ kind: 'UnmarkedWaiting', severity: 'Warning' }))).toBe('review')
    expect(homeBucketOf(item({ kind: 'ImportedIssueNeedsReview', severity: 'Warning' }))).toBe('review')
    expect(homeBucketOf(item({ kind: 'RecentFailure', severity: 'Warning' }))).toBe('hidden')
  })

  it('counts the three home buckets and ignores RecentFailure', () => {
    expect(
      homeBucketCounts([
        item({ kind: 'BlockedQuestion', severity: 'Critical' }),
        item({ kind: 'DeadSession', severity: 'Error' }),
        item({ kind: 'ChecksSpent', severity: 'Warning' }),
        item({ kind: 'RecentFailure', severity: 'Warning' }),
        item({ kind: 'ParkedMessage', severity: 'Error' }),
      ]),
    ).toEqual({ blocked: 1, broken: 2, review: 1 })
  })

  it('counts parked critical rows once across loaded and undisplayed rows', () => {
    const ordinary = item({ kind: 'ParkedMessage', severity: 'Error' })
    const critical = item({ kind: 'ParkedMessage', severity: 'Critical' })
    const kindCounts = [{ kind: 'ParkedMessage' as const, count: 3, criticalCount: 2 }]
    for (const items of [[], [ordinary], [critical], [ordinary, critical]]) {
      expect(homeBucketCounts(items, kindCounts)).toEqual({ blocked: 2, broken: 1, review: 0 })
      expect(groupCensusCount('now', items, kindCounts)).toBe(2)
      expect(groupCensusCount('broken', items, kindCounts)).toBe(1)
    }
  })

  it('draws CapacityRecoveryExhausted and includes it in every-kind coverage', () => {
    expect(ALL_KINDS).toContain('CapacityRecoveryExhausted')
    const unique = [...new Set(ALL_KINDS)].sort()
    const visualKeys = Object.keys(ATTENTION_VISUALS).sort()
    expect(unique).toEqual(visualKeys)

    const visual = ATTENTION_VISUALS['CapacityRecoveryExhausted']
    expect(visual).toBeDefined()
    expect(visual.color.length).toBeGreaterThan(0)
    expect(visual.label).toBe('Capacity retries paused')
    expect(visual.icon).toBeTypeOf('function')
    expect(visual.hint.length).toBeGreaterThan(0)

    const row = item({
      kind: 'CapacityRecoveryExhausted',
      severity: 'Error',
      taskId: 'task-1',
      agentId: 'agent-1',
    })
    expect(groupOf(row)).toBe('broken')
    expect(homeBucketOf(row)).toBe('broken')
    expect(targetOf(row)).toBe('/orchestrator?tab=delegations&task=task-1')
    expect(targetOf(item({ kind: 'CapacityRecoveryExhausted', severity: 'Error', agentId: 'agent-1' }))).toBe(
      '/agents?agent=agent-1',
    )
  })

  it('CARD-1079 seat kinds are drawable and grouped by severity', () => {
    const drawn = [
      ['SeatIdle', 'Idle seat', TbClockPause, 'Reply'],
      ['OccupancyDivergence', 'Seats above Working', TbHourglassHigh, 'drawer'],
      ['SlotOrphan', 'Orphan slot', TbUserOff, 'Reply'],
    ] as const
    for (const [kind, label, icon, verb] of drawn) {
      const visual = ATTENTION_VISUALS[kind as AttentionKind]
      expect(visual.label, kind).toBe(label)
      expect(visual.color, kind).toBe('warning')
      expect(visual.icon, kind).toBe(icon)
      expect(visual.hint.toLowerCase(), kind).toContain('detection only')
      expect(visual.hint, kind).toContain(verb)
      expect(ALL_KINDS, kind).toContain(kind)
    }
    expect(homeBucketOf(item({ kind: 'SeatIdle' as AttentionKind, severity: 'Warning' }))).toBe('review')
    expect(homeBucketOf(item({ kind: 'SlotOrphan' as AttentionKind, severity: 'Warning' }))).toBe('review')
    expect(homeBucketOf(item({ kind: 'OccupancyDivergence' as AttentionKind, severity: 'Error' }))).toBe('broken')
  })
})

it('C2711_visual', () => {
  const kind = 'RepositoryMaintenanceNeeded' as AttentionKind
  const visual = visualOf(kind)
  expect(ATTENTION_VISUALS[kind]).toBe(visual)
  expect(visual.label).toMatch(/git maintenance/i)
  expect(visual.hint).toMatch(/lock/i)
  expect(ALL_KINDS.filter((entry) => entry === kind)).toHaveLength(1)
  const row = item({ kind, conditionKey: 'repository-git-maintenance:/repo' })
  expect(homeBucketOf(row)).toBe('review')
  expect(keyOf(row)).toBe('repository-git-maintenance:/repo')
})

it('C2879_visual', () => {
  const visual = visualOf('TrackerPushRefused')
  expect(visual).toMatchObject({ label: 'Not on GitHub', color: 'warning' })
  expect(visual.hint).toBe('Antiphon could not close or reopen the issue. Usually the token may not write there, or the repository is archived.')
  expect(targetOf(item({ kind: 'TrackerPushRefused', cardId: 'c', boardId: 'b' }))).not.toBeNull()
})

it('C2683_visual', () => {
  const kind = 'StandingAgentUnavailable' as AttentionKind
  const visual = visualOf(kind)
  expect(visual.label).toMatch(/agent|recovery/i)
  expect(visual.icon).toBeTruthy()
  expect(visual.hint).toMatch(/open.*agent/i)
  expect(ATTENTION_VISUALS[kind]).toBe(visual)
  expect(ALL_KINDS.filter((entry) => entry === kind)).toHaveLength(1)
  const agentId = '0713b081-10b8-4ec2-8ebd-296e885b38f3'
  const conditionKey = 'standing-recovery:' + agentId.replaceAll('-', '')
  const row = item({ kind, severity: 'Error', agentId, conditionKey, actions: ['OpenAgent'] })
  expect(groupOf(row)).toBe('broken')
  expect(keyOf(row)).toBe(conditionKey)
  expect(targetOf(row)).toBe('/agents?agent=' + agentId)
  expect(visualOf('UnknownFutureKind' as AttentionKind).label).toBe('Unknown kind')
})

import { UserAvatar } from '../../../shared/people/UserAvatar'
import { Alert, Anchor, Badge, Group, Text, Tooltip } from '@mantine/core'
import { Link } from 'react-router'
import { reviewTriggerApi, type ReviewRunPauseDto, type ReviewRunSummaryDto, type TriggerDecision } from '../../../api/reviewEngine'
import { decidingRule, triggerDate, triggerError, useTriggerQuery } from './useTriggerPolicy'

export function BehindBadge({ run, detail = false }: { run: ReviewRunSummaryDto; detail?: boolean }) {
  if (!run.behindHeadSha) return null
  const description = `Head ${run.behindHeadSha} · Since ${triggerDate(run.behindSince)} · comment /antiphon recheck`
  if (!detail) {
    return <Tooltip label={description}><Badge size="xs" color="orange">Behind</Badge></Tooltip>
  }
  return (
    <Group gap="xs">
      <Badge size="sm" color="orange">Behind</Badge>
      <Text size="sm">{description}</Text>
    </Group>
  )
}

/** CARD-2540 (GitHub #297): "Auto re-review paused by bob · pairing on it". */
export function pausedText(paused: ReviewRunPauseDto): string {
  return `Auto re-review paused by ${paused.by}${paused.reason ? ` · ${paused.reason}` : ''}`
}

/** CARD-2540 (GitHub #297): ⏸ on a row whose pull request has automatic rounds paused; the tooltip says who and why. */
export function PausedBadge({ run }: { run: ReviewRunSummaryDto }) {
  if (!run.paused) return null
  return (
    <Tooltip label={pausedText(run.paused)}>
      <Badge size="xs" color="yellow" variant="light" tt="none" data-testid="review-run-paused-badge">⏸ paused</Badge>
    </Tooltip>
  )
}

export function RunTriggerPolicyStatus({ run }: { run: ReviewRunSummaryDto }) {
  return run.triggerPolicyReason
    ? <Text size="xs" style={{ whiteSpace: 'pre-line' }}>{run.triggerPolicyReason}</Text>
    : null
}

function DecisionWhy({ decision, title }: { decision: TriggerDecision; title: string }) {
  const rule = decidingRule(decision)
  const overrides = decision.overrides?.filter((override) => {
    const removed = decision.event === 'Unskip' || decision.event === 'Resume'
    if (Boolean(override.removedAt) !== removed) return false
    if (decision.decidingScope?.toLowerCase() === 'user' && override.userLogin === decision.decidingKey) return true
    if (override.pr == null) return false
    if (['Skip', 'Unskip'].includes(decision.event) || decision.reason.startsWith('Review skipped:'))
      return override.fields.includes('allowSkipLabel')
    return (['Pause', 'Resume'].includes(decision.event) || decision.result === 'UpdateRun' && decision.decidingScope != null &&
        ['Synchronize', 'BaseMoved'].includes(decision.event)
        && (decision.reason.includes('updates the tracked run') || decision.reason.startsWith('Automatic rounds paused by')))
      && override.fields.includes('updates')
  })
  return (
    <Text size="sm">
      <strong>{title}</strong> · {decision.reason}{rule && ` · ${rule}`}
      {decision.decidingFile && <span> · File {decision.decidingFile}</span>}
      {decision.filesCutShort && <span> · Changed-file list cut short</span>}
      {overrides?.map((override) => (
        <span key={override.id}> · Override by <UserAvatar login={override.actor} size="xs" /> ({override.fields.join(', ')}) · {override.reason}</span>
      ))}
    </Text>
  )
}

export function RunTriggerDetails({ run }: { run: ReviewRunSummaryDto }) {
  const decisions = useTriggerQuery(['run', run.id], () => reviewTriggerApi.decisions({ runId: run.id, limit: 100 }))
  const latest = decisions.data?.[0]
  const start = decisions.data?.find((decision) => decision.result === 'StartRun')
  return (
    <>
      <BehindBadge run={run} detail />
      <RunTriggerPolicyStatus run={run} />
      {decisions.error && <Alert color="red" title="Could not load the trigger decision">{triggerError(decisions.error)}</Alert>}
      {start && <DecisionWhy decision={start} title="Why this review started" />}
      {latest && latest !== start && <DecisionWhy decision={latest} title="Latest trigger decision" />}
      {decisions.data && !start && <Text size="sm" c="dimmed">No trigger start decision recorded.</Text>}
    </>
  )
}

export function ReviewRunsLink() {
  return <Anchor component={Link} to="/reviews" size="sm">Review runs</Anchor>
}

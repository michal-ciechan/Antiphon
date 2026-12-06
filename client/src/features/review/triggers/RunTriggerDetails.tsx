import { Alert, Anchor, Badge, Group, Text, Tooltip } from '@mantine/core'
import { Link } from 'react-router'
import { reviewTriggerApi, type ReviewRunSummaryDto } from '../../../api/reviewEngine'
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

export function RunTriggerDetails({ run }: { run: ReviewRunSummaryDto }) {
  const decisions = useTriggerQuery(['run', run.id], () => reviewTriggerApi.decisions({ runId: run.id, limit: 1 }))
  const start = decisions.data?.[0]
  const rule = start && decidingRule(start)
  return (
    <>
      <BehindBadge run={run} detail />
      {decisions.error && <Alert color="red" title="Could not load the trigger decision">{triggerError(decisions.error)}</Alert>}
      {start && <Text size="sm"><strong>Why this review started</strong> · {start.reason}{rule && ` · ${rule}`}</Text>}
      {decisions.data && !start && <Text size="sm" c="dimmed">No trigger start decision recorded.</Text>}
    </>
  )
}

export function ReviewRunsLink() {
  return <Anchor component={Link} to="/reviews" size="sm">Review runs</Anchor>
}

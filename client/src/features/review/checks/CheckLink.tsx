import { Anchor, Badge, Code, Group, HoverCard, Stack, Text } from '@mantine/core'
import { useState } from 'react'
import { Link, useInRouterContext } from 'react-router'
import { getApiErrorMessage } from '../../../api/client'
import type { CheckDetail, CheckRunContext } from '../../../api/reviewChecks'
import type { ReviewCheckReasonDto } from '../../../api/reviewEngine'
import { currentReviewApiMode } from '../reviewApi'
import { SetBy } from '../run/SetBy'
import { checkPagePath, splitCheckReason } from './checkPaths'
import { severityColor, useCheckDetail } from './useCheckDetail'

/** GitHub #202: the run's view of the check: whether it was selected and why, and what its reviewers reported. */
export function RunContextLine({ context }: { context: CheckRunContext }) {
  const why =
    context.selected == null
      ? 'not a candidate on this run'
      : context.selected
        ? `selected: ${context.trigger ?? 'triggered'}${context.probability != null ? `, selector p=${context.probability.toFixed(2)}` : ''}`
        : `not selected: ${context.reason ?? 'below the selector threshold'}`
  return (
    <Stack gap={2} data-testid="check-run-context">
      <Text size="xs">
        <strong>This run</strong> · {why}
      </Text>
      {context.result && (
        <Text size="xs">
          Result: <Badge size="xs" variant="light" color={resultColor(context.result)} tt="none">{context.result}</Badge>
          {context.resultDetail ? ` ${context.resultDetail}` : ''}
          {context.findings.length > 0 && ` · ${context.findings.map((f) => f.key).join(', ')}`}
        </Text>
      )}
    </Stack>
  )
}

function resultColor(result: string) {
  return result === 'finding' ? 'orange' : result === 'pass' ? 'green' : result === 'unverified' ? 'yellow' : 'gray'
}

/** The hover card's body: title, category, severity, requiresHuman, purpose and source layer, and the run's context with a run. */
export function CheckSummary({ detail }: { detail: CheckDetail }) {
  return (
    <Stack gap={6} data-testid={`check-card-${detail.id}`}>
      <Text size="sm" fw={600}>
        {detail.title}
      </Text>
      <Group gap={4} wrap="wrap">
        <Badge size="xs" variant="light" color={severityColor(detail.severity)} tt="none">
          {detail.severity}
        </Badge>
        <Badge size="xs" variant="outline" color="gray" tt="none">
          {detail.category}
        </Badge>
        {detail.requiresHuman && (
          <Badge size="xs" variant="light" color="grape" tt="none">
            requires a human
          </Badge>
        )}
        {detail.status !== 'active' && (
          <Badge size="xs" variant="outline" color="red" tt="none">
            {detail.status}
          </Badge>
        )}
      </Group>
      <Text size="xs" c="dimmed">
        {detail.purpose}
      </Text>
      <Group gap={4} wrap="nowrap">
        <Text size="xs" c="dimmed">
          Source
        </Text>
        <SetBy label={detail.layer} layers={detail.layers} />
        {detail.file && (
          <Text size="xs" c="dimmed" truncate maw={200} title={detail.file}>
            {detail.file}
          </Text>
        )}
      </Group>
      {detail.run && <RunContextLine context={detail.run} />}
    </Stack>
  )
}

function CardBody({ checkId, runId, title, opened }: { checkId: string; runId?: string | null; title?: string | null; opened: boolean }) {
  const detail = useCheckDetail(checkId, runId, opened)
  if (currentReviewApiMode() !== 'http')
    return (
      <Stack gap={4}>
        {title && <Text size="sm" fw={600}>{title}</Text>}
        <Text size="xs" c="dimmed">Check details are read from the live API.</Text>
      </Stack>
    )
  if (detail.error)
    return (
      <Text size="xs" c="red">
        {getApiErrorMessage(detail.error, 'Could not load the check.')}
      </Text>
    )
  if (!detail.data)
    return (
      <Text size="xs" c="dimmed">
        Loading {title ?? checkId}…
      </Text>
    )
  return <CheckSummary detail={detail.data} />
}

/**
 * GitHub #202: a check id as a link to its detail page (`/review-checks/{id}?run={runId}`) with a hover card (title, category,
 * severity, requiresHuman, purpose, source layer; with a run, why it was selected and its result). A real link: a click opens the
 * page here, a middle-click or ctrl-click opens it in a new tab. With `title`, the title follows the id.
 */
export function CheckLink({
  checkId,
  runId,
  title,
  code = false,
  showTitle = false,
}: {
  checkId: string
  runId?: string | null
  title?: string | null
  /** show the id in a code span, as the config tables do */
  code?: boolean
  /** show the title after the id */
  showTitle?: boolean
}) {
  const [opened, setOpened] = useState(false)
  // A router link inside the app; a plain link where a panel is rendered outside a router (stories, isolated tests).
  const inRouter = useInRouterContext()
  const path = checkPagePath(checkId, runId)
  const label = (
    <>
      {code ? <Code>{checkId}</Code> : checkId}
      {showTitle && title ? ` ${title}` : ''}
    </>
  )
  const stop = (e: React.MouseEvent) => e.stopPropagation()
  return (
    <HoverCard width={340} shadow="md" openDelay={300} closeDelay={100} withinPortal onOpen={() => setOpened(true)}>
      <HoverCard.Target>
        {inRouter ? (
          <Anchor component={Link} to={path} inherit onClick={stop} data-testid={`check-link-${checkId}`}>
            {label}
          </Anchor>
        ) : (
          <Anchor href={path} inherit onClick={stop} data-testid={`check-link-${checkId}`}>
            {label}
          </Anchor>
        )}
      </HoverCard.Target>
      <HoverCard.Dropdown>
        <CardBody checkId={checkId} runId={runId} title={title} opened={opened} />
      </HoverCard.Dropdown>
    </HoverCard>
  )
}

/** A gate sentence. A check named in `checkReasons` keeps the title stored with the gate; every other sentence stays a title-less link. */
export function CheckReasonLine({
  reason,
  checkReasons,
  runId,
}: {
  reason: string
  checkReasons?: readonly ReviewCheckReasonDto[] | null
  runId?: string | null
}) {
  return (
    <>
      {splitCheckReason(reason).map((part, i) => {
        if (!('checkId' in part)) return <span key={i}>{part.text}</span>
        const stored = checkReasons?.find((check) => check.checkId === part.checkId)
        return (
          <CheckLink
            key={i}
            checkId={part.checkId}
            runId={runId}
            title={stored?.title}
            showTitle={!!stored && stored.title.length > 0}
          />
        )
      })}
    </>
  )
}

/** GitHub #202: a gate reason with the check it names (`check X requires a human`) as a check link. The stored title is not applied. */
export function CheckReasonText({ reason, runId }: { reason: string; runId?: string | null }) {
  return <CheckReasonLine reason={reason} runId={runId} />
}

/** The checks captured on one execution, each linked with the title stored at the time. */
export function CheckReasonList({ checks, runId }: { checks: readonly ReviewCheckReasonDto[]; runId?: string | null }) {
  if (checks.length === 0) return null
  return (
    <Stack gap={2} mb={4}>
      <Text size="xs" fw={700}>Check reasons</Text>
      <Text component="ul" my={0} pl="md" size="xs">
        {checks.map((check) => (
          <li key={`${check.kind}:${check.checkId}`}>
            <CheckLink checkId={check.checkId} runId={runId} title={check.title} showTitle={check.title.length > 0} />
          </li>
        ))}
      </Text>
    </Stack>
  )
}

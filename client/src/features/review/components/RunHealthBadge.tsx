import { Anchor, Badge, Group, HoverCard, Loader, Stack, Text } from '@mantine/core'
import { Link } from 'react-router'
import type { ReviewRunCheckDto, ReviewRunChecksDto, ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { shortSha } from '../reviewFormat'
import { useReviewFindings } from '../useReview'
import { healthParts, openAboveBar } from './runHealth'

/**
 * GitHub #283: a row's health at a glance: open findings by severity (above the bar), the required checks (GitHub #282) and an open
 * human gate. Clean only when no finding above the bar is open and every required check passed on the head. The hover card lists the
 * open findings (linked), each required check with its state (linked to the code host) and the open gate with its reasons.
 */
export function RunHealthBadge({ run, showHostApproval }: { run: ReviewRunSummaryDto; showHostApproval?: boolean }) {
  const parts = healthParts(run, showHostApproval)
  if (parts.length === 0) return null
  return (
    <HoverCard width={360} shadow="md" openDelay={250} withinPortal position="bottom-start">
      <HoverCard.Target>
        <Group gap={4} wrap="wrap" miw={0} data-testid="review-run-health" data-health={parts.map((p) => p.key).join(' ')} style={{ cursor: 'default' }}>
          {parts.map((p) => (
            <Badge
              key={p.key} size="xs" variant="light" color={p.color} tt="none" data-testid={`review-run-health-${p.key}`}
              styles={p.key === 'gate' ? {
                root: { height: 'auto', maxWidth: '100%' },
                label: { whiteSpace: 'normal', overflowWrap: 'anywhere' },
              } : undefined}
            >
              {p.label}
            </Badge>
          ))}
        </Group>
      </HoverCard.Target>
      <HoverCard.Dropdown data-testid="review-run-health-card">
        <HealthDetails run={run} />
      </HoverCard.Dropdown>
    </HoverCard>
  )
}

const CHECK_MARK: Record<ReviewRunCheckDto['state'], string> = { passed: '✅', failed: '🔴', pending: '⏳', expected: '⏳' }

function HealthDetails({ run }: { run: ReviewRunSummaryDto }) {
  const findings = useReviewFindings(openAboveBar(run) > 0 ? run.id : undefined)
  const open = (findings.data?.items ?? []).filter((f) => f.status === 'Open' || f.status === 'WillFix' || f.status === 'Disputed')
  return (
    <Stack gap={8}>
      {openAboveBar(run) > 0 && (
        <Stack gap={2}>
          <Text size="xs" fw={700}>
            Open findings
          </Text>
          {findings.isLoading && <Loader size="xs" />}
          {open.slice(0, 8).map((f) => (
            <Anchor key={f.id} component={Link} to={`/reviews/${run.id}?tab=findings&finding=${encodeURIComponent(f.key)}`} size="xs" lineClamp={1}
              data-testid="review-run-health-finding">
              {f.key} · {f.severity.toLowerCase()} · {f.title}
            </Anchor>
          ))}
          {open.length > 8 && (
            <Text size="xs" c="dimmed">
              and {open.length - 8} more
            </Text>
          )}
        </Stack>
      )}
      <ChecksDetails checks={run.checks ?? null} />
      {run.openGate && (
        <Stack gap={2}>
          <Text size="xs" fw={700}>
            Open gate: {run.openGate.title ?? run.openGate.kind}
          </Text>
          {(run.openGate.reasonDetails ?? []).slice(0, 6).map((r, i) => (
            <Text key={i} size="xs" c="dimmed" lineClamp={2}>
              {r.text}
            </Text>
          ))}
        </Stack>
      )}
    </Stack>
  )
}

/**
 * The required checks on the head (each with its state, linked to the code host); GitHub #300: also in an open gate's panel. GitHub #337:
 * each with the code host's description of it (so "requires 2 approvals (1 so far)" shows without opening the code host), and a check that
 * waits for approvals is called out.
 */
export function ChecksDetails({ checks }: { checks: ReviewRunChecksDto | null }) {
  if (!checks)
    return (
      <Text size="xs" c="dimmed">
        Required checks: not read on this head yet
      </Text>
    )
  if (!checks.latest) return <CheckSnapshot checks={checks} />
  return (
    <Stack gap={8}>
      <CheckSnapshot checks={checks} head="Reviewed" />
      <CheckSnapshot checks={checks.latest} head="Latest" />
    </Stack>
  )
}

function CheckSnapshot({ checks, head }: { checks: ReviewRunChecksDto; head?: 'Reviewed' | 'Latest' }) {
  const label = head && `${head} ${shortSha(checks.headSha)}`
  return (
    <Stack gap={2} role={label ? 'group' : undefined} aria-label={label}>
      <Text size="xs" fw={700}>
        {label ? `${label} · ` : 'Required checks: '}{checks.summary}
      </Text>
      {checks.checks.map((c) => (
        <Text key={c.name} size="xs" data-testid="review-run-health-check" data-state={c.state}>
          {CHECK_MARK[c.state] ?? '•'}{' '}
          {c.url ? (
            <Anchor href={c.url} target="_blank" rel="noreferrer" size="xs">
              {c.name}
            </Anchor>
          ) : (
            c.name
          )}{' '}
          <Text span size="xs" c="dimmed">
            {c.state}
          </Text>
          {c.description && (
            <Text span size="xs" c="dimmed" data-testid="review-run-health-check-description">
              {' '}· {c.description}
            </Text>
          )}
          {c.waitsForApprovals && (
            <Text span size="xs" c="orange" data-testid="review-run-health-check-approvals">
              {' '}· waits for approvals
            </Text>
          )}
        </Text>
      ))}
      {checks.watching && (
        <Text size="xs" c="dimmed" data-testid="review-run-health-watching">
          Approved while CI ran (WaitForChecks: watch); the checks are read after the approval.
        </Text>
      )}
    </Stack>
  )
}

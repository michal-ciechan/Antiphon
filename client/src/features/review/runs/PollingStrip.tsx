import { Link } from 'react-router'
import { Anchor, Button, Group, Paper, Text, Tooltip } from '@mantine/core'
import { TbBrandGithub, TbRefresh } from 'react-icons/tb'
import { fmtAgo } from '../reviewFormat'
import { usePollNow, useReviewPolling, useReviewTriggers } from '../useReview'
import type { ReviewTriggerStatusDto } from '../../../api/reviewEngine'

/** GitHub #100: the Kafka event source's state, when it is enabled and the viewer may see it. */
export function TriggerText({ t, now }: { t: ReviewTriggerStatusDto; now: number }) {
  const counts = (m: Record<string, number>) => Object.entries(m).map(([k, v]) => `${k} ${v}`).join(', ') || 'none'
  const partitions = Object.entries(t.partitionLag).map(([p, n]) => `partition ${p}: ${n}`).join(', ')
  const r = t.refresh
  const seconds = (s: number | null) => (s == null ? '-' : `${s < 10 ? s.toFixed(1) : Math.round(s)}s`)
  const label = [
    `Handled: ${counts(t.handled)}`,
    `Ignored: ${counts(t.ignored)}`,
    `Failed: ${counts(t.failed)}`,
    `Decode failures: ${t.decodeFailures}`,
    partitions && `Lag by ${partitions}`,
    t.lastMessageProducedAt && `Newest message consumed was produced ${fmtAgo(t.lastMessageProducedAt, now)}`,
    t.lastCatchUpAt && `Catch-up poll ${fmtAgo(t.lastCatchUpAt, now)}: ${t.lastCatchUpReason}`,
    t.lastError && `Last error: ${t.lastError}`,
    r && `Refresh workers (GitHub #322): ${r.running}/${r.limit} running, ${r.waiting} waiting`
      + (r.oldestWaitingSince ? `, oldest since ${fmtAgo(r.oldestWaitingSince, now)}` : '')
      + `; ${r.done} done, ${r.failed} failed, ${r.retried} retried, ${r.coalesced} merged; p50 ${seconds(r.p50Seconds)}, p95 ${seconds(r.p95Seconds)}`,
  ].filter(Boolean).join('\n')
  return (
    <Tooltip multiline w={420} label={label} style={{ whiteSpace: 'pre-line' }}>
      <Text size="xs" c={t.healthy && !r?.backlogged ? 'dimmed' : 'warning.4'} data-testid="review-triggers-state">
        events {t.state}
        {t.lastMessageAt ? ` · last ${fmtAgo(t.lastMessageAt, now)}` : ''}
        {t.lag > 0 ? ` · ${t.lag} waiting` : ''}
        {r && r.waiting > 0 ? ` · ${r.waiting} refreshes waiting${r.backlogged ? ` since ${fmtAgo(r.oldestWaitingSince!, now)}` : ''}` : ''}
        { ` · ${t.unrecognised} unrecognised · ${t.fallbackPolls} fallback polls · ${t.missed} missed · ${t.late} late` }
      </Text>
    </Tooltip>
  )
}

function every(seconds: number): string {
  return seconds % 60 === 0 ? `${seconds / 60} min` : `${seconds}s`
}

/**
 * Code host polling at a glance (`GET /api/review-polling`): off or every N minutes, when the last
 * pass ran and whether it was ok, and "Check GitHub now" (one pass, then the runs are refetched).
 * Hidden until the polling state loads.
 */
export function PollingStrip({ now }: { now: number }) {
  const polling = useReviewPolling()
  const poll = usePollNow()
  const triggers = useReviewTriggers()
  const p = polling.data
  if (!p) return null
  const last = p.lastPass
  const failed = last?.repos.filter((r) => r.error) ?? []
  return (
    <Paper withBorder radius="md" px="sm" py={6} data-testid="review-polling-strip">
      <Group justify="space-between" gap="xs" wrap="wrap">
        <Group gap={8} wrap="wrap">
          <TbBrandGithub size={14} />
          <Text size="xs" fw={600}>
            {p.enabled ? `Polling every ${every(triggers.data?.enabled ? triggers.data.pollingIntervalSeconds : p.intervalSeconds)}` : 'Polling off'}
          </Text>
          {triggers.data?.enabled && (
            <Anchor component={Link} to="/reviews/coverage" aria-label="Review trigger coverage">
              <TriggerText t={triggers.data} now={now} />
            </Anchor>
          )}
          <Text size="xs" c="dimmed">
            {p.repos.length === 1 ? p.repos[0].repo : `${p.repos.length} repos`}
          </Text>
          {last ? (
            <Tooltip
              multiline
              w={360}
              disabled={failed.length === 0}
              label={failed.map((r) => `${r.repo}: ${r.error}`).join(' · ')}
            >
              <Text size="xs" c={last.ok ? 'dimmed' : 'danger.4'} data-testid="review-polling-last">
                last checked {fmtAgo(last.finishedAt, now)} · {last.ok ? 'ok' : `failed for ${failed.length} of ${last.repos.length}`}
              </Text>
            </Tooltip>
          ) : (
            <Text size="xs" c="dimmed">
              not checked since the server started
            </Text>
          )}
        </Group>
        <Button
          size="compact-xs"
          variant="default"
          leftSection={<TbRefresh size={12} />}
          loading={poll.isPending || p.running}
          disabled={p.repos.length === 0}
          onClick={() => poll.mutate()}
          data-testid="review-polling-check-now"
        >
          Check GitHub now
        </Button>
      </Group>
    </Paper>
  )
}

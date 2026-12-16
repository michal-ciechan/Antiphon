import { Alert, Button, Group, List, Stack, Text } from '@mantine/core'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { reviewTriggerApi, type CapNotice, type CapRunStarted } from '../../../api/reviewEngine'
import { isLiveReview, triggerError, triggerKey } from './useTriggerPolicy'
import { capSummary, capWho } from './capText'

const capsKey = triggerKey('caps')

function started(result: CapRunStarted[]): string {
  const opened = result.filter((r) => r.runId && !r.existing).length
  const existing = result.filter((r) => r.existing).length
  const refused = result.filter((r) => r.error).length
  return [`Started ${opened} ${opened === 1 ? 'review' : 'reviews'}`, existing > 0 ? `${existing} already open` : null,
    refused > 0 ? `${refused} refused` : null].filter(Boolean).join(', ') + '.'
}

/**
 * GitHub #303: a banner while an automatic-review cap is reached (red) or past a warning threshold (yellow): the use against the cap,
 * when it resets, the PRs a reached budget skipped today, and "Run them now" to review them through the normal create-run path.
 */
export function CapBanner({ filter }: { filter?: (notice: CapNotice) => boolean }) {
  const client = useQueryClient()
  const caps = useQuery({ queryKey: capsKey, queryFn: reviewTriggerApi.caps, enabled: isLiveReview(), retry: false, refetchInterval: 60_000 })
  const run = useMutation({
    mutationFn: (id: string) => reviewTriggerApi.runSkipped(id),
    onSuccess: () => client.invalidateQueries({ queryKey: capsKey }),
  })
  const notices = (caps.data ?? []).filter((notice) => !filter || filter(notice))
  if (notices.length === 0) return null
  return (
    <Stack gap="xs" data-testid="cap-banner">
      {notices.map((notice) => {
        const reached = notice.event === 'reached'
        return (
          <Alert key={notice.id} color={reached ? 'red' : 'yellow'} data-testid={`cap-notice-${notice.id}`}
            title={reached ? `Review cap reached: ${capWho(notice)}` : `Review cap warning: ${capWho(notice)} at ${notice.threshold}`}>
            <Stack gap={4}>
              <Text size="sm">{capSummary(notice)}</Text>
              {reached && notice.scope !== 'Profile' && (
                <Text size="sm">Automatic reviews wait; <code>/antiphon review</code> still starts one.</Text>
              )}
              {notice.skipped.length > 0 && (
                <>
                  <Text size="sm">{notice.skipped.length} {notice.skipped.length === 1 ? 'PR' : 'PRs'} skipped today:</Text>
                  <List size="sm" data-testid={`cap-skipped-${notice.id}`}>
                    {notice.skipped.slice(0, 10).map((pr) => <List.Item key={`${pr.repo}#${pr.pr}`}>{pr.repo}#{pr.pr}</List.Item>)}
                    {notice.skipped.length > 10 && <List.Item>and {notice.skipped.length - 10} more</List.Item>}
                  </List>
                  <Group gap="xs">
                    <Button size="xs" variant="light" loading={run.isPending && run.variables === notice.id}
                      onClick={() => run.mutate(notice.id)} data-testid={`cap-run-skipped-${notice.id}`}>
                      Run them now
                    </Button>
                    {run.data && run.variables === notice.id && <Text size="sm">{started(run.data.started)}</Text>}
                    {run.error && run.variables === notice.id && <Text size="sm" c="red">{triggerError(run.error)}</Text>}
                  </Group>
                </>
              )}
            </Stack>
          </Alert>
        )
      })}
    </Stack>
  )
}

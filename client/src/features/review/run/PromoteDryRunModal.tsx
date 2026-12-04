import { Alert, Anchor, Button, Group, List, Modal, Stack, Text } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { TbPlayerPlay } from 'react-icons/tb'
import { Link } from 'react-router'
import { ApiError } from '../../../api/client'
import type { ReviewRunDetailDto } from '../../../api/reviewEngine'
import { ReviewProblemText } from '../components/ReviewProblem'
import { reviewProblem, type ReviewProblem } from '../reviewErrors'
import { usePromoteDryRun } from '../useReview'
import { dryRunPublishPlan } from './PublishDryRunModal'

/** The outcomes a dry run's stopping step records (server `DryRunStopOutcomes`). */
const STOP_OUTCOMES = ['would-wait', 'dry-run-complete']

/** Where the dry run stopped: the top-level step of its last iteration with a stop outcome, if any. */
export function dryRunStop(run: ReviewRunDetailDto) {
  const last = Math.max(0, ...run.nodes.map((n) => n.iteration))
  return [...run.nodes].reverse().find((n) => n.iteration === last && n.itemKey === null && STOP_OUTCOMES.includes(n.outcome ?? '')) ?? null
}

/** Whether to offer "Promote to live": a settled (Closed) dry run of a PR that stopped at a gate, a wait or branch maintenance. */
export function canPromoteDryRun(run: ReviewRunDetailDto): boolean {
  return !!run.dryRun && run.subject.prNumber !== null && run.status === 'Closed' && dryRunStop(run) !== null
}

function promoteProblem(error: unknown): ReviewProblem {
  const problem = reviewProblem(error, 'The review API refused to promote the dry run.')
  if (problem.code === 'review_dry_run_stale') return { ...problem, hint: 'PR moved since this dry run: re-run live.' }
  if (problem.code === 'review_open_run_exists') return { ...problem, hint: 'Close that run first, or keep it and leave this dry run as it is.' }
  return problem
}

function openRunOf(error: unknown): string | null {
  const body = error instanceof ApiError && error.body && typeof error.body === 'object' ? (error.body as Record<string, unknown>) : null
  return typeof body?.openRunId === 'string' ? body.openRunId : null
}

function PromoteForm({ run, onDone }: { run: ReviewRunDetailDto; onDone: () => void }) {
  const promote = usePromoteDryRun(run.id)
  const plan = dryRunPublishPlan(run.dryRunWrites)
  const stop = dryRunStop(run)
  // A dry run that approved needs its approval posted: a live run that approved has.
  const approve = !!plan.approval && !plan.approvalPublished
  const problem = promote.error ? promoteProblem(promote.error) : null
  const openRun = promote.error ? openRunOf(promote.error) : null
  const posts = [
    plan.review && !plan.reviewPublished ? `the recorded review (${plan.review.comments?.length ?? 0} inline comments)` : null,
    approve ? 'the recorded approval' : null,
    'the last recorded commit status of each context',
  ].filter((x): x is string => !!x)

  return (
    <Stack gap="sm" data-testid="promote-dry-run-form">
      <Text size="xs">
        This dry run becomes a live run on the same head. Antiphon posts what it recorded and has not published yet, then runs{' '}
        <Text span ff="monospace" size="xs">
          {stop?.nodeId ?? 'the step it stopped at'}
        </Text>{' '}
        live and carries on from there (gates, waiting for fixes, the merge gate). Nothing before it runs again. It is then the PR&apos;s open run.
      </Text>
      <List size="xs" spacing={2} data-testid="promote-dry-run-posts">
        {posts.map((p) => (
          <List.Item key={p}>{p}</List.Item>
        ))}
      </List>
      {problem && (
        <Alert color="danger" variant="light" p={8} title={<Text size="xs" fw={700}>Not promoted</Text>} data-testid="promote-dry-run-error">
          <Stack gap={4}>
            <ReviewProblemText problem={problem} />
            {openRun && (
              <Anchor component={Link} to={`/reviews/${openRun}`} size="xs" onClick={onDone}>
                Open the live run
              </Anchor>
            )}
          </Stack>
        </Alert>
      )}
      <Group justify="flex-end" gap="xs">
        <Button size="xs" variant="subtle" color="gray" onClick={onDone}>
          Cancel
        </Button>
        <Button
          size="xs"
          leftSection={<TbPlayerPlay size={14} />}
          loading={promote.isPending}
          onClick={() =>
            promote.mutate(approve, {
              onSuccess: () => {
                notifications.show({ color: 'success', message: 'Dry run promoted: it is a live run now.' })
                onDone()
              },
            })
          }
          data-testid="promote-dry-run-submit"
        >
          {approve ? 'Promote and approve' : 'Promote to live'}
        </Button>
      </Group>
    </Stack>
  )
}

/** GitHub #145 item 3: `POST /api/review-runs/{id}/promote-dry-run[?approve=true]`, after saying what it posts and where it resumes. */
export function PromoteDryRunModal({ run, opened, onClose }: { run: ReviewRunDetailDto; opened: boolean; onClose: () => void }) {
  return (
    <Modal opened={opened} onClose={onClose} title={<Text fw={700}>Promote this dry run to a live run?</Text>} size="md">
      {opened && <PromoteForm run={run} onDone={onClose} />}
    </Modal>
  )
}

import { Alert, Badge, Box, Button, Group, Modal, Paper, ScrollArea, Stack, Text } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { useState } from 'react'
import { TbCheck, TbPlayerPlay, TbSend } from 'react-icons/tb'
import { useNavigate } from 'react-router'
import type { DryRunWriteDto, ReviewRunDetailDto } from '../../../api/reviewEngine'
import { ReviewProblemText } from '../components/ReviewProblem'
import { reviewProblem, type ReviewProblem } from '../reviewErrors'
import { shortSha } from '../reviewFormat'
import { useCreateReviewRun, usePublishDryRun } from '../useReview'

const same = (a: string | null | undefined, b: string | null | undefined) => !!a && !!b && a.toLowerCase() === b.toLowerCase()

/** What publishing a dry run would send: its last non-empty recorded review and its recorded approval at that head. */
export interface DryRunPublishPlan {
  sha: string | null
  review: DryRunWriteDto | null
  approval: DryRunWriteDto | null
  reviewPublished: boolean
  approvalPublished: boolean
}

/** The server's choice (`PublishableDryRunAsync`): the last review with a body or comments, else the recorded approval. */
export function dryRunPublishPlan(writes: DryRunWriteDto[] | undefined): DryRunPublishPlan {
  const list = writes ?? []
  const newestFirst = [...list].reverse()
  const review = newestFirst.find((w) => w.kind === 'review' && !!w.sha && ((w.body ?? '').trim() !== '' || (w.comments?.length ?? 0) > 0)) ?? null
  const sha = review?.sha ?? newestFirst.find((w) => w.kind === 'approve' && !!w.sha)?.sha ?? null
  const approval = newestFirst.find((w) => w.kind === 'approve' && same(w.sha, sha)) ?? null
  return {
    sha,
    review,
    approval,
    reviewPublished: !!review && list.some((w) => w.kind === 'published' && same(w.sha, sha)),
    approvalPublished: !!approval && list.some((w) => w.kind === 'published-approval' && same(w.sha, sha)),
  }
}

/** Whether a dry run has anything left to publish (the run header shows "Publish" only then). */
export function canPublishDryRun(run: ReviewRunDetailDto): boolean {
  if (!run.dryRun || run.subject.prNumber === null || run.status === 'Queued' || run.status === 'Running') return false
  const plan = dryRunPublishPlan(run.dryRunWrites)
  return (!!plan.review && !plan.reviewPublished) || (!!plan.approval && !plan.approvalPublished)
}

/** A refusal as the modal shows it; a moved head reads as what to do about it. */
function publishProblem(error: unknown): ReviewProblem {
  const problem = reviewProblem(error, 'The review API refused to publish the dry run.')
  if (problem.status === 409 && problem.code === 'review_dry_run_stale')
    return { ...problem, hint: 'PR moved since this dry run: re-run live.' }
  return problem
}

function RecordedReview({ review, published }: { review: DryRunWriteDto; published: boolean }) {
  const comments = review.comments ?? []
  return (
    <Paper withBorder radius="sm" p="xs" data-testid="publish-dry-run-review">
      <Group justify="space-between" gap="xs" mb={4}>
        <Text size="xs" fw={700}>
          Review at {review.sha ? shortSha(review.sha) : 'the recorded head'} · {comments.length} inline comment{comments.length === 1 ? '' : 's'}
        </Text>
        {published && (
          <Badge size="xs" color="success" variant="light">
            published
          </Badge>
        )}
      </Group>
      <ScrollArea.Autosize mah={220} type="auto">
        <Text size="xs" style={{ whiteSpace: 'pre-wrap' }} ff="monospace">
          {(review.body ?? '').trim() || '(no summary body)'}
        </Text>
        {comments.map((c, i) => (
          <Box key={`${c.path}:${c.line}:${i}`} mt={6}>
            <Text size="xs" ff="monospace" c="dimmed">
              {c.path}:{c.line}
            </Text>
            <Text size="xs" style={{ whiteSpace: 'pre-wrap' }}>
              {c.body}
            </Text>
          </Box>
        ))}
      </ScrollArea.Autosize>
    </Paper>
  )
}

function PublishForm({ run, onDone }: { run: ReviewRunDetailDto; onDone: () => void }) {
  const publish = usePublishDryRun(run.id)
  const relive = useCreateReviewRun()
  const navigate = useNavigate()
  const [asked, setAsked] = useState<'review' | 'approve' | null>(null)
  const plan = dryRunPublishPlan(run.dryRunWrites)
  const problem = publish.error ? publishProblem(publish.error) : null
  const stale = problem?.code === 'review_dry_run_stale'
  const canReview = !!plan.review && !plan.reviewPublished
  const canApprove = !!plan.approval && !plan.approvalPublished

  const send = (approve: boolean) => {
    setAsked(approve ? 'approve' : 'review')
    publish.mutate(approve, {
      onSuccess: () => {
        notifications.show({ color: 'success', message: approve ? 'Dry run published and approved.' : 'Dry run published.' })
        onDone()
      },
    })
  }

  const reRunLive = () =>
    relive.mutate(
      { host: run.subject.host, repo: run.subject.repo, prNumber: run.subject.prNumber ?? undefined },
      { onSuccess: (created) => navigate(`/reviews/${created.id}`) },
    )

  return (
    <Stack gap="sm" data-testid="publish-dry-run-form">
      <Text size="xs" c="dimmed">
        Posts what this dry run recorded to the pull request, as it was recorded, without running a model again. It is refused once the PR head has moved.
      </Text>
      {plan.review ? (
        <RecordedReview review={plan.review} published={plan.reviewPublished} />
      ) : (
        <Text size="xs" c="dimmed">
          No review was recorded (a clean run posts none).
        </Text>
      )}
      {plan.approval && (
        <Paper withBorder radius="sm" p="xs" data-testid="publish-dry-run-approval">
          <Group justify="space-between" gap="xs">
            <Text size="xs" fw={700}>
              Approval at {plan.approval.sha ? shortSha(plan.approval.sha) : 'the recorded head'}
            </Text>
            {plan.approvalPublished && (
              <Badge size="xs" color="success" variant="light">
                published
              </Badge>
            )}
          </Group>
          {(plan.approval.body ?? '').trim() && (
            <Text size="xs" mt={4} style={{ whiteSpace: 'pre-wrap' }}>
              {plan.approval.body}
            </Text>
          )}
        </Paper>
      )}
      {problem && (
        <Alert
          color={stale ? 'warning' : 'danger'}
          variant="light"
          p={8}
          title={<Text size="xs" fw={700}>{stale ? 'PR moved since this dry run: re-run live' : 'Not published'}</Text>}
          data-testid="publish-dry-run-error"
        >
          <Stack gap={6}>
            <ReviewProblemText problem={problem} />
            {stale && (
              <Group>
                <Button size="xs" variant="default" leftSection={<TbPlayerPlay size={14} />} loading={relive.isPending} onClick={reRunLive}
                  data-testid="publish-dry-run-rerun-live">
                  Start a live review
                </Button>
              </Group>
            )}
          </Stack>
        </Alert>
      )}
      <Group justify="flex-end" gap="xs">
        <Button size="xs" variant="subtle" color="gray" onClick={onDone}>
          Cancel
        </Button>
        <Button size="xs" variant="default" leftSection={<TbSend size={14} />} disabled={!canReview} loading={publish.isPending && asked === 'review'}
          onClick={() => send(false)} data-testid="publish-dry-run-submit">
          Publish review
        </Button>
        <Button size="xs" leftSection={<TbCheck size={14} />} disabled={!canApprove} loading={publish.isPending && asked === 'approve'}
          onClick={() => send(true)} data-testid="publish-dry-run-approve">
          Publish and approve
        </Button>
      </Group>
    </Stack>
  )
}

/** GitHub #145 item 1: `POST /api/review-runs/{id}/publish-dry-run[?approve=true]`, showing the recorded writes it sends. */
export function PublishDryRunModal({ run, opened, onClose }: { run: ReviewRunDetailDto; opened: boolean; onClose: () => void }) {
  return (
    <Modal opened={opened} onClose={onClose} title={<Text fw={700}>Publish this dry run?</Text>} size="lg">
      {/* mounted only while open, so each opening starts with no stale refusal */}
      {opened && <PublishForm run={run} onDone={onClose} />}
    </Modal>
  )
}

import type { DryRunWriteDto, ReviewRunDetailDto } from '../../../api/reviewEngine'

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

import type { NodeExecutionDto, ReviewRunDetailDto } from '../../api/reviewEngine'
import { reviewApi } from './reviewApi'

/** "payments-api-612-concurrency-round-2", the start of every downloaded file's name. */
export function executionFileName(run: Pick<ReviewRunDetailDto, 'subject'>, execution: Pick<NodeExecutionDto,
  'nodeId' | 'itemKey' | 'iteration'>, attempt: number | null): string {
  const { repo, prNumber } = run.subject
  return [repo.split('/').at(-1), prNumber, execution.itemKey ?? execution.nodeId, 'round', execution.iteration,
    ...(attempt ? ['attempt', attempt] : [])]
    .filter((part) => part !== null && part !== undefined).join('-').replace(/[^\w.-]+/g, '-')
}

/** One raw part from its first page to its last: the text the trace cuts at 16,384 characters. */
export async function readWholePart(runId: string, executionId: string, part: 'input' | 'output', attempt: number | null): Promise<string> {
  let text = ''
  let offset: number | null = 0
  while (offset !== null) {
    const page = await reviewApi().getExecutionArtifactPage(runId, executionId, part, attempt, offset)
    text += page.text
    offset = page.nextOffset !== null && page.nextOffset > offset ? page.nextOffset : null
  }
  return text
}

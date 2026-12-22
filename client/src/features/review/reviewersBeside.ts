import type { NodeExecutionDto } from '../../api/reviewEngine'

/** One reviewer's executions share a node; the fan-out item is the reviewer's name. */
export const isReviewer = (n: NodeExecutionDto) => n.kind === 'Agent' && !!n.itemKey

/** The reviewers of `current`'s round in the run's order, and the rounds `current`'s reviewer took part in. */
export function reviewersBeside(nodes: readonly NodeExecutionDto[], current: NodeExecutionDto) {
  const same = nodes.filter((n) => isReviewer(n) && n.nodeId === current.nodeId)
  return {
    round: same.filter((n) => n.iteration === current.iteration),
    rounds: same.filter((n) => n.itemKey === current.itemKey).sort((a, b) => a.iteration - b.iteration),
  }
}

import { useQuery } from '@tanstack/react-query'
import { reviewCheckKeys, reviewChecksApi } from '../../../api/reviewChecks'
import { currentReviewApiMode } from '../reviewApi'

const SEVERITY_COLORS: Record<string, string> = { blocker: 'red', major: 'orange', minor: 'yellow', nit: 'gray' }

/** A check severity's badge colour. */
export function severityColor(severity: string) {
  return SEVERITY_COLORS[severity.toLowerCase()] ?? 'gray'
}

/**
 * GitHub #202: one check's detail (and a run's context) from `GET /api/review-checks/{id}`, cached for a minute so hovering again
 * does not refetch. The live API only: the fake review API has no check details.
 */
export function useCheckDetail(checkId: string, runId?: string | null, enabled = true) {
  return useQuery({
    queryKey: reviewCheckKeys.detail(checkId, runId),
    queryFn: () => reviewChecksApi.get(checkId, runId),
    enabled: enabled && !!checkId && currentReviewApiMode() === 'http',
    staleTime: 60_000,
    retry: false,
  })
}

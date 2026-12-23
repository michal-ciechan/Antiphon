import { useQuery } from '@tanstack/react-query'
import { apiGet } from '../../api/client'
import { teamHomeKeys, type MeDto } from '../../api/teamHome'
import { useSuggestion } from '../../shared/suggestions'

/**
 * Who a card change is recorded under. Suggestion `operator`: the signed-in person; undefined while that is not known, because
 * no name is better than a wrong one. The key is `useMe`'s, so the two share one answer.
 */
export function useEditorName(): string | undefined {
  const real = useSuggestion('operator')
  const me = useQuery({ queryKey: teamHomeKeys.me, queryFn: () => apiGet<MeDto>('/me'), staleTime: 60_000, enabled: real })
  return real ? me.data?.login : 'operator'
}

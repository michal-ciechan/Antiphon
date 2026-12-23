import { useQuery } from '@tanstack/react-query'
import { apiGet } from '../../api/client'
import { teamHomeKeys, type MeDto } from '../../api/teamHome'

/**
 * Who a card change is recorded under. The signed-in person; undefined while that is not known, because
 * no name is better than a wrong one. The key is `useMe`'s, so the two share one answer.
 */
export function useEditorName(): string | undefined {
  const me = useQuery({ queryKey: teamHomeKeys.me, queryFn: () => apiGet<MeDto>('/me'), staleTime: 60_000 })
  return me.data?.login
}

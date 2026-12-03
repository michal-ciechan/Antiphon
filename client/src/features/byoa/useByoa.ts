import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import {
  byoaKeys,
  createByoaKey,
  getByoaAuthMode,
  getByoaGuide,
  listByoaKeyRequests,
  listByoaKeys,
  listByoaRunActivity,
  listByoaScopes,
  revokeByoaKey,
  type CreateByoaKeyRequest,
} from '../../api/byoa'

/** GitHub #113: BYOA query hooks (keys, scopes, auth mode, a run's BYOA activity, guides). */

export function useByoaKeys() {
  return useQuery({ queryKey: byoaKeys.keys, queryFn: listByoaKeys })
}

export function useByoaKeyRequests(id: string | null) {
  return useQuery({ queryKey: byoaKeys.keyRequests(id ?? ''), queryFn: () => listByoaKeyRequests(id!), enabled: !!id })
}

export function useByoaScopes(enabled = true) {
  return useQuery({ queryKey: byoaKeys.scopes, queryFn: listByoaScopes, enabled, staleTime: 10 * 60_000 })
}

/** Fetched only while the drawer is open, so pages that never open it make no request. */
export function useByoaAuthMode(enabled: boolean) {
  return useQuery({ queryKey: byoaKeys.auth, queryFn: getByoaAuthMode, enabled, staleTime: 5 * 60_000, retry: false })
}

export function useByoaRunActivity(runId: string, enabled: boolean) {
  return useQuery({ queryKey: byoaKeys.runActivity(runId), queryFn: () => listByoaRunActivity(runId), enabled, retry: false })
}

export function useByoaGuide(area: string, baseUrl: string) {
  return useQuery({ queryKey: byoaKeys.guide(area), queryFn: () => getByoaGuide(area, baseUrl), staleTime: 10 * 60_000, retry: false })
}

export function useCreateByoaKey() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (request: CreateByoaKeyRequest) => createByoaKey(request),
    onSuccess: () => void queryClient.invalidateQueries({ queryKey: byoaKeys.keys }),
  })
}

export function useRevokeByoaKey() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (id: string) => revokeByoaKey(id),
    onSuccess: () => void queryClient.invalidateQueries({ queryKey: byoaKeys.keys }),
  })
}

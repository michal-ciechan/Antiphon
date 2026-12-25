import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiDelete, apiGet, apiPut } from './client'

/**
 * GitHub #264: database setting overrides. Types mirror `server/Infrastructure/Configuration/SettingsCatalog.cs`,
 * `RunnerSettingsPushService.cs` and `server/Api/Endpoints/SettingOverrideEndpoints.cs`.
 */

export const SERVER_SCOPE = 'server'
export const ALL_RUNNERS_SCOPE = 'runner:*'

export interface SettingOverrideInfoDto {
  value: string
  revision: number
  updatedBy: string
  updatedAt: string
  reason: string | null
}

export interface SettingCatalogEntryDto {
  key: string
  value: string | null
  runningValue: string | null
  secret: boolean
  source: string
  live: boolean
  pendingRestart: boolean
  override: SettingOverrideInfoDto | null
  refused: string | null
}

export interface SettingsCatalogDto {
  overridesEnabled: boolean
  loadedAt: string | null
  error: string | null
  entries: SettingCatalogEntryDto[]
}

export interface RunnerOverrideDto {
  scope: string
  key: string
  value: string
  revision: number
  updatedBy: string
  updatedAt: string
  reason: string | null
}

export interface RefusedSettingDto {
  key: string
  refusal: string
}

export interface RunnerSettingsStateDto {
  runnerId: string
  connected: boolean
  supported: boolean
  digest: string
  count: number
  pushedAt: string | null
  applied: string[]
  refused: RefusedSettingDto[]
  pendingRestart: string[]
  error: string | null
}

export interface RunnerSettingsViewDto {
  overrides: RunnerOverrideDto[]
  runners: RunnerSettingsStateDto[]
}

export interface SettingOverrideRevisionDto {
  revision: number
  value: string | null
  cleared: boolean
  updatedBy: string
  updatedAt: string
  reason: string | null
}

export type PutSettingOverrideRequest = {
  reason: string | null
  scope: string
} & (
  | { key: string; value: string; overrides?: never }
  | { overrides: { key: string; value: string | null }[]; key?: never; value?: never }
)

export const settingOverrideKeys = {
  catalog: ['settings', 'catalog'] as const,
  runners: ['settings', 'runners'] as const,
  history: (scope: string, key: string) => ['settings', 'override-history', scope, key] as const,
}

/** `runner:<id>` for one runner. */
export function runnerScope(runnerId: string): string {
  return `runner:${runnerId}`
}

export function useSettingsCatalog() {
  return useQuery({
    queryKey: settingOverrideKeys.catalog,
    queryFn: () => apiGet<SettingsCatalogDto>('/settings/catalog'),
  })
}

export function useRunnerSettings() {
  return useQuery({
    queryKey: settingOverrideKeys.runners,
    queryFn: () => apiGet<RunnerSettingsViewDto>('/settings/runners'),
  })
}

export function useSettingOverrideHistory(scope: string, key: string | null) {
  return useQuery({
    queryKey: settingOverrideKeys.history(scope, key ?? ''),
    queryFn: () => apiGet<SettingOverrideRevisionDto[]>(
      `/settings/overrides/history?key=${encodeURIComponent(key ?? '')}&scope=${encodeURIComponent(scope)}`),
    enabled: key !== null,
  })
}

function useInvalidateSettings() {
  const queryClient = useQueryClient()
  return () => queryClient.invalidateQueries({ queryKey: ['settings'] })
}

export function usePutSettingOverride() {
  const invalidate = useInvalidateSettings()
  return useMutation({
    mutationFn: (request: PutSettingOverrideRequest) => apiPut<unknown>('/settings/overrides', request),
    onSuccess: invalidate,
  })
}

export function useClearSettingOverride() {
  const invalidate = useInvalidateSettings()
  return useMutation({
    mutationFn: ({ key, scope, reason }: { key: string; scope: string; reason: string | null }) =>
      apiDelete<unknown>(`/settings/overrides?key=${encodeURIComponent(key)}&scope=${encodeURIComponent(scope)}`
        + (reason ? `&reason=${encodeURIComponent(reason)}` : '')),
    onSuccess: invalidate,
  })
}

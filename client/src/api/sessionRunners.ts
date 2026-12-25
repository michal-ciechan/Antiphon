import { useQuery } from '@tanstack/react-query'
import { apiGet } from './client'

export interface RunnerHerdrObservation {
  version: string
  protocol: number
  observedAtUtc: string
  profile: {
    unverified: boolean
    replaysClosedPanes: boolean
    unsupportedMethods: string[]
    capabilities?: {
      liveHandoff: boolean
      detachedServerDaemon: boolean
      surfaceInterest: boolean
      healthCheck: boolean
      sshAgentRegistration: boolean
      endpointProtocolGeneration?: number
    }
  }
}

export interface SessionRunnerCatalogueEntry {
  herdr?: RunnerHerdrObservation
  workspaceSlotPool?: {
    openQuarantines: number
    maxQuarantinedDirectories: number
    degraded: boolean
    reason?: 'quarantine_count' | 'disk_floor'
    quarantinedBytes?: number
    freeBytes?: number
    floorBytes?: number
    shortfallBytes?: number
  }
  runnerId: string
  displayName: string
  platform: string | null
  platformObservedAt: string | null
  available: boolean
  dispatchEligible: boolean
  unavailableReason: string | null
  capacity: number | null
  occupied: number | null
  capacityKind: string
  capacityObservedAt: string | null
  stale: boolean
  features: string[]
}

export const sessionRunnerKeys = {
  all: ['sessionRunners'] as const,
}

export function useSessionRunners(enabled = true) {
  return useQuery({
    queryKey: sessionRunnerKeys.all,
    queryFn: () => apiGet<SessionRunnerCatalogueEntry[]>('/session-runners'),
    enabled,
    refetchInterval: enabled ? 15_000 : false,
  })
}

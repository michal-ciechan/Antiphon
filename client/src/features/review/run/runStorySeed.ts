import type { ReactElement } from 'react'
import type {
  FindingStatus,
  GateReasonDto,
  ReviewFindingDto,
  ReviewGateDto,
  ReviewRunChecksDto,
  ReviewRunDetailDto,
  ReviewViewerDto,
} from '../../../api/reviewEngine'
import type { StubRoutes } from '../../../stories/support/stubApi'
import { apiPage, serveReviewApi } from '../apiPageSeed'
import { createSeed, runIdFor } from '../fake/seed'

/**
 * Shared by the stories of the run page's parts: the seeded runs and findings of the review fake at a fixed time, the people
 * looking at them, and a frame. The parts read the HTTP API here, answered by `stubApi`.
 */

/** "Now" for every part that takes the time as a prop. */
export const NOW = Date.parse('2026-12-21T10:00:00Z')

const MINUTE = 60_000
/** An ISO time `minutes` before NOW. */
export const ago = (minutes: number) => new Date(NOW - minutes * MINUTE).toISOString()

export const ALICE: ReviewViewerDto = { login: 'asmith', displayName: 'Alice Smith', teams: ['payments-core'] }
export const HUGO: ReviewViewerDto = { login: 'hmartin', displayName: 'Hugo Martin', teams: ['payments-core', 'platform-sre'] }
export const DANA: ReviewViewerDto = { login: 'druiz', displayName: 'Dana Ruiz', teams: ['web-experience'] }

const OPEN: FindingStatus[] = ['Open', 'WillFix', 'Disputed']

/** The fake's findings of seeded run `n` (612 = payments-api#612), at NOW unless told otherwise. */
export function seededFindings(n: number, now = NOW): ReviewFindingDto[] {
  return createSeed(now).findings.filter((f) => f.runId === runIdFor(n))
}

export function seededFinding(n: number, key: string, patch: Partial<ReviewFindingDto> = {}): ReviewFindingDto {
  const finding = seededFindings(n).find((f) => f.key === key)
  if (!finding) throw new Error(`No seeded finding ${key} on run ${n}`)
  return { ...finding, ...patch }
}

/** Seeded run `n` with the counts, models and cost the server would derive from its findings and steps. */
export function seededRun(n: number, patch: Partial<ReviewRunDetailDto> = {}, now = NOW): ReviewRunDetailDto {
  const run = createSeed(now).runs.find((r) => r.id === runIdFor(n))
  if (!run) throw new Error(`No seeded run ${n}`)
  const open = seededFindings(n, now).filter((f) => OPEN.includes(f.status))
  const count = (severity: ReviewFindingDto['severity']) => open.filter((f) => f.severity === severity).length
  const cost = (http: boolean) =>
    Math.round(run.nodes.filter((x) => (x.transport === 'Http') === http).reduce((sum, x) => sum + x.costUsd, 0) * 10_000) / 10_000
  return {
    ...run,
    openFindings: open.length,
    openBlockers: count('Blocker'),
    openMajors: count('Major'),
    openMinors: count('Minor'),
    openNits: count('Nit'),
    models: [...new Set(run.nodes.flatMap((x) => (x.model ? [x.model] : [])))],
    costActualUsd: cost(true),
    costEstimatedUsd: cost(false),
    costUsd: cost(true) + cost(false),
    ...patch,
  }
}

/** The seeded gate of a run, as someone who may decide it sees it (the fake works these two fields out per viewer). */
export function seededGate(run: ReviewRunDetailDto, patch: Partial<ReviewGateDto> = {}): ReviewGateDto {
  const gate = run.gates.find((g) => g.status !== 'Done') ?? run.gates[0]
  if (!gate) throw new Error(`Run ${run.id} has no gate`)
  return { ...gate, viewerCanDecide: true, viewerCannotDecideReason: null, ...patch }
}

export function disputeReason(finding: ReviewFindingDto, by: string, text: string, patch: Partial<GateReasonDto> = {}): GateReasonDto {
  return {
    kind: 'disputed-finding',
    text: `${finding.key} (${finding.severity.toLowerCase()}, ${finding.checkId ?? 'unprompted'}) disputed by @${by}: ${text}`,
    checkId: finding.checkId,
    title: finding.title,
    severity: finding.severity,
    findingKey: finding.key,
    ...patch,
  }
}

const CHECK_NAMES = ['build', 'unit-tests', 'contract-tests', 'openapi-lint']

/** The required checks of a head: all green unless some are named as failed or pending. */
export function requiredChecks(headSha: string, bad: { failed?: string[]; pending?: string[] } = {}): ReviewRunChecksDto {
  const failed = bad.failed ?? []
  const pending = bad.pending ?? []
  const passed = CHECK_NAMES.length - failed.length - pending.length
  const state = failed.length ? 'failed' : pending.length ? 'pending' : 'passed'
  return {
    headSha,
    state,
    passed,
    total: CHECK_NAMES.length,
    summary:
      state === 'passed'
        ? `${CHECK_NAMES.length} required checks passed`
        : [`${passed}/${CHECK_NAMES.length} passed`, ...failed.map((x) => `${x} failed`), ...pending.map((x) => `${x} pending`)].join(', '),
    readAt: ago(3),
    checks: CHECK_NAMES.map((name) => ({
      name,
      state: failed.includes(name) ? 'failed' : pending.includes(name) ? 'pending' : 'passed',
      url: `https://github.com/lumen/payments-api/actions/runs/${name}`,
    })),
  }
}

/** A story's `beforeEach`: the parts read the HTTP API, answered by `routes`, then by the people and the viewer. */
export const httpApi = (routes: StubRoutes = {}) => serveReviewApi(routes)()

/** An element at `path` with a fresh QueryClient; `route` is the pattern when it reads path parameters. */
export const storyFrame = (element: ReactElement, { path = '/', route = '*' }: { path?: string; route?: string } = {}) =>
  apiPage(path, route, element)

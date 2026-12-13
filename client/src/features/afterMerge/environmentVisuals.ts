import { releaseName, type EnvironmentDto } from '../../api/afterMerge'

/** The environments per repo, in the order they came (repo, then flow order). */
export function byRepo(environments: EnvironmentDto[]): [string, EnvironmentDto[]][] {
  const groups = new Map<string, EnvironmentDto[]>()
  for (const env of environments) groups.set(env.repo, [...(groups.get(env.repo) ?? []), env])
  return [...groups.entries()]
}

/** GitHub #239: one environment's colour from what is in it now. */
export function environmentColor(env: EnvironmentDto): string {
  if (env.health?.state === 'regressed') return 'danger'
  if (env.kind === 'lane') return env.latestTest ? (env.latestTest.status === 'passed' ? 'success' : env.latestTest.status === 'failed' ? 'danger' : 'active') : 'gray'
  const latest = env.latest
  if (!latest) return 'gray'
  if (latest.status === 'failed') return 'danger'
  if (latest.status === 'running' || latest.status === 'queued') return 'active'
  return env.current ? 'success' : 'gray'
}

/** What an environment holds now, in a few words. */
export function environmentSummary(env: EnvironmentDto): string {
  if (env.kind === 'lane') {
    const run = env.latestTest
    if (!run) return 'no run yet'
    return `${run.name} ${run.status} at ${releaseName(run.sha, run.release)}`
  }
  const latest = env.latest
  if (!latest) return 'nothing deployed yet'
  if (latest.status === 'running' || latest.status === 'queued') return `deploying ${releaseName(latest.sha, latest.release)}`
  if (latest.status === 'failed' && env.current) return `${releaseName(latest.sha, latest.release)} failed; running ${releaseName(env.current.sha, env.current.release)}`
  if (latest.status === 'failed') return `${releaseName(latest.sha, latest.release)} failed`
  return env.current ? `${releaseName(env.current.sha, env.current.release)}${env.current.isRollback ? ' (rolled back)' : ''}` : 'nothing deployed yet'
}

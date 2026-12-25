import type { ContextLookupDto, ContextLookupsDto, ContextPrefetchDto } from '../../../api/reviewEngine'

/** Formatting helpers for the run page's Lookups tab, kept out of LookupsTab.tsx so it exports only its component (CARD-2533). */

/** What a call looked up: a file (with its lines), or a pattern in a directory with its filter. */
export function lookupTarget(l: Pick<ContextLookupDto, 'tool' | 'path' | 'searchPath' | 'pattern' | 'glob'> & { lineStart?: number | null; lineEnd?: number | null }) {
  if (l.tool === 'read') {
    const lines = l.lineStart != null ? `:${l.lineStart}${l.lineEnd != null ? (l.lineEnd === l.lineStart ? '' : `-${l.lineEnd}`) : '-'}` : ''
    return `${l.path ?? ''}${lines}`
  }
  const where = l.path ?? l.searchPath
  return [l.pattern ? `"${l.pattern}"` : '(any)', where ? `in ${where}` : 'in the repo', l.glob ? `[${l.glob}]` : ''].filter(Boolean).join(' ')
}

/** GitHub #275: what the group did with a prefetched file. */
export function prefetchOutcome(p: Pick<ContextPrefetchDto, 'opened' | 'cited'>) {
  if (p.opened && p.cited) return 'opened and cited'
  if (p.cited) return 'cited in a finding'
  if (p.opened) return 'opened'
  return 'ignored'
}

/** The summary line for a run's lookups. */
export function lookupSummary(s: ContextLookupsDto['summary']) {
  const missed = s.changedReads + s.unchangedReads
  return `${s.lookups} lookups: ${s.reads} reads (${s.heldReads} held by the pack, ${missed} not: ${s.changedReads} changed, ${s.unchangedReads} unchanged), `
    + `${s.greps} greps, ${s.globs} globs; ${s.repeated} repeated another group's lookup`
    + (s.prefetched ? `; prefetched ${s.prefetched} files, ${s.prefetchUsed ?? 0} used` : '')
}

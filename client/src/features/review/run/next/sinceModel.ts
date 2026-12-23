import type { FindingAction, ReviewFindingDto, ReviewRunDetailDto } from '../../../../api/reviewEngine'
import { isServiceLogin, shortSha } from '../../reviewFormat'
import { SEVERITY_META } from '../../reviewMeta'
import { failureText } from './runMove'

export type NewsKind = 'opened' | 'push' | 'round' | 'answer' | 'handover' | 'decision' | 'failed' | 'paused' | 'merged'

export interface News {
  id: string
  at: string
  kind: NewsKind
  /** The person who did it; null for Antiphon. */
  login: string | null
  name: string | null
  text: string
  /** What they wrote, when it was one thing. */
  quote: string | null
  /** The findings it is about, to link to. */
  findings: ReviewFindingDto[]
  tab: 'findings' | 'timeline' | 'workflow'
}

const VERB: Partial<Record<FindingAction, string>> = {
  WillFix: 'will fix', Fixed: 'says this is fixed:', Dismiss: 'dismissed', Dispute: 'disagrees with', Question: 'asked about',
    Defer: 'put off',
  NotABlocker: 'says this should not block:', Reply: 'replied on',
}

const SAME_SITTING_MS = 60 * 60_000

/** "1 blocker, 2 major". */
export function severityText(findings: ReviewFindingDto[]): string {
  const by = new Map<string, number>()
  const sorted = [...findings].sort((a, b) => SEVERITY_META[b.severity].rank - SEVERITY_META[a.severity].rank)
  for (const f of sorted) by.set(SEVERITY_META[f.severity].label, (by.get(SEVERITY_META[f.severity].label) ?? 0) + 1)
  return [...by].map(([label, n]) => `${n} ${label}`).join(', ')
}

/** Everything that happened on a review, newest first, from what the page already loads. */
export function newsOf(run: ReviewRunDetailDto, findings: ReviewFindingDto[]): News[] {
  const news: News[] = []
  const s = run.subject
  const add = (n: Partial<News> & Pick<News, 'id' | 'at' | 'kind' | 'text'>) =>
    news.push({ login: null, name: null, quote: null, findings: [], tab: 'timeline', ...n })
  const author = { login: s.authorLogin, name: s.authorDisplayName }

  for (const it of run.iterations) {
    const head = it.headSha ? ` ${shortSha(it.headSha)}` : ''
    if (it.iteration === 1) add({ id: `start:${it.iteration}`, at: run.startedAt, kind: 'opened', ...author,
      text: 'opened the pull request, and round 1 started.' })
    else if (it.trigger === 'push') add({ id: `start:${it.iteration}`, at: it.startedAt, kind: 'push', ...author,
      text: `pushed${head}, and round ${it.round} started.` })

    const posted = run.nodes.find((n) => n.iteration === it.iteration && n.nodeId === 'publish' && n.status === 'Succeeded')
    if (posted?.completedAt) {
      const found = findings.filter((f) => f.roundRaised === it.round && f.posted)
      add({
        id: `round:${it.iteration}`, at: posted.completedAt, kind: 'round', tab: found.length ? 'findings' : 'timeline', findings: found,
        text: found.length === 0 ? `Round ${it.round} found nothing new.`
          : `Round ${it.round} found ${found.length} new: ${severityText(found)}.`,
      })
    }
    const failures = run.nodes.filter((n) => n.iteration === it.iteration && n.status === 'Failed' && n.completedAt)
    const failed = failures.find((n) => n.itemKey) ?? failures[0]
    if (failed) add({ id: failed.id, at: failed.completedAt!, kind: 'failed', tab: 'workflow',
      text: `Round ${it.round} stopped. ${failureText(failed)}.` })
  }

  const answers = findings.flatMap((f) => f.events.map((e) => ({ f, e })))
    .sort((a, b) => Date.parse(a.e.createdAt) - Date.parse(b.e.createdAt))
  const open = new Map<string, News>()
  for (const { f, e } of answers) {
    const bot = isServiceLogin(e.actorLogin)
    const key = `${bot ? 'bot' : e.actorLogin}:${e.action}`
    const last = open.get(key)
    if (last && Date.parse(e.createdAt) - Date.parse(last.at) <= SAME_SITTING_MS) {
      if (!last.findings.includes(f)) last.findings.push(f)
      last.quote = null
      last.at = e.createdAt
      continue
    }
    const item: News = {
      id: e.id, at: e.createdAt, kind: 'answer', login: bot ? null : e.actorLogin, name: bot ? null : e.actorDisplayName, tab: 'findings',
        findings: [f],
      text: bot && e.action === 'Reply' ? 'checked again and replied on' : (VERB[e.action] ?? 'answered'), quote: e.text,
    }
    open.set(key, item)
    news.push(item)
  }

  for (const g of run.gates) {
    if (g.status !== 'Done' || g.reasons.length > 0) {
      const to = g.assigneeLogin ? '' : g.teamKey ? ` in ${g.teamKey}` : ''
      add({
        id: `gate:${g.id}`, at: g.openedAt, kind: 'handover', tab: 'findings', login: g.assigneeLogin, name: g.assigneeDisplayName,
        text: g.assigneeLogin ? 'was asked to decide.' : `Someone${to} was asked to decide.`,
      })
    }
    if (g.status === 'Done' && g.decidedAt) {
      add({
        id: `decided:${g.id}`, at: g.decidedAt, kind: 'decision', login: g.decidedBy,
          name: g.decidedBy === g.assigneeLogin ? g.assigneeDisplayName : null,
        text: g.decision === 'Approve' ? 'approved it.' : g.decision === 'AnotherRound' ? 'asked for another round.' : 'closed it.',
          quote: g.steerPrompt,
      })
    }
  }
  if (run.paused) add({ id: 'paused', at: run.paused.at, kind: 'paused', login: run.paused.by, text: 'paused automatic rounds.',
    quote: run.paused.reason ?? null })
  if (run.status === 'Merged') add({ id: 'merged', at: run.updatedAt, kind: 'merged', text: 'It was merged.' })
  return news.sort((a, b) => Date.parse(b.at) - Date.parse(a.at))
}

/** The round that was running or last finished at a moment. */
export function roundAt(run: ReviewRunDetailDto, at: string): number | null {
  return run.iterations.filter((i) => Date.parse(i.startedAt) <= Date.parse(at)).at(-1)?.round ?? null
}

const OPEN = ['Open', 'WillFix', 'Disputed']

/** What is still open, worst first. */
export const stillOpen = (findings: ReviewFindingDto[]) =>
  findings.filter((f) => OPEN.includes(f.status))
    .sort((a, b) => SEVERITY_META[b.severity].rank - SEVERITY_META[a.severity].rank || a.roundRaised - b.roundRaised)

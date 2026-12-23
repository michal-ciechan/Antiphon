import type { ReviewFindingDto } from '../../../../api/reviewEngine'
import { SEVERITY_META } from '../../reviewMeta'
import { groupFindings } from './findingGroups'
import { isBlocking, isUnsettled } from './rulings'

export interface ListGroup {
  key: string
  title: string
  hint: string
  color: string
  items: ReviewFindingDto[]
}

const worstFirst = (a: ReviewFindingDto, b: ReviewFindingDto) =>
  SEVERITY_META[b.severity].rank - SEVERITY_META[a.severity].rank || Number(a.key.slice(1)) - Number(b.key.slice(1))

/** Findings by what they mean for the reader, not by where they were posted. Answered ones are apart: the list folds them. */
export function groupByMeaning(findings: ReviewFindingDto[], hostless = false): { groups: ListGroup[]; answered: ReviewFindingDto[] } {
  const info = (f: ReviewFindingDto) => !isBlocking(f) && f.status !== 'Disputed' && (f.severity === 'Nit' || (!f.posted && !hostless))
  const open = findings.filter((f) => f.status === 'Open' || f.status === 'Disputed' || (isBlocking(f) && isUnsettled(f)))
  const pick = (test: (f: ReviewFindingDto) => boolean) => open.filter(test).sort(worstFirst)
  return {
    groups: [
      { key: 'must', title: 'Must fix', hint: 'Stops the merge until it is fixed or a person lets it go', color: 'danger',
        items: pick(isBlocking) },
      { key: 'call', title: 'Your call', hint: 'Does not stop the merge: fix it or let it go', color: 'warning',
        items: pick((f) => !isBlocking(f) && !info(f)) },
      { key: 'info', title: 'For information', hint: 'Small, or Antiphon was not sure enough to post it', color: 'gray',
        items: pick(info) },
    ].filter((g) => g.items.length > 0),
    answered: findings.filter((f) => !open.includes(f)).sort(worstFirst),
  }
}

const TODAY: Record<string, { color: string; hint: string }> = {
  Open: { color: 'gray', hint: 'Posted and not answered' },
  Tracking: { color: 'gray', hint: 'Will be fixed, put off, or a reply is on its way' },
  'Not posted inline': { color: 'gray', hint: 'Kept in Antiphon' },
}

/** Today's groups for the new list, with the closed ones folded. */
export function groupAsToday(findings: ReviewFindingDto[], hostless = false): { groups: ListGroup[]; answered: ReviewFindingDto[] } {
  const all = groupFindings(findings, hostless)
  return {
    groups: all.filter((g) => g.title !== 'Closed').map((g) => ({ key: g.title, title: g.title, ...TODAY[g.title], items: g.items })),
    answered: all.find((g) => g.title === 'Closed')?.items ?? [],
  }
}

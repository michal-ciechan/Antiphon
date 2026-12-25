import type { CapNotice } from '../../../api/reviewEngine'

/** GitHub #303: the cap banner's wording. */

/** "team acme/platform", "repo acme/widgets", "credential profile 'automatic'". */
export function capWho(notice: CapNotice): string {
  return notice.scope === 'Profile' ? `credential profile '${notice.label}'` : `${notice.scope.toLowerCase()} ${notice.label}`
}

function amount(notice: CapNotice, value: number): string {
  return notice.capKind === 'usd' || notice.capKind === 'credentialSpend' ? `$${value.toFixed(2)}` : String(value)
}

function what(notice: CapNotice): string {
  return notice.capKind === 'runs' ? 'automatic runs' : notice.capKind === 'rounds' ? 'automatic rounds' : 'spend'
}

/** The use against the cap, and when it resets: "500 of 500 automatic runs today (UTC); resets 00:00 UTC". */
export function capSummary(notice: CapNotice): string {
  const used = amount(notice, notice.used)
  const limit = notice.limit == null ? null : amount(notice, notice.limit)
  const window = notice.window === 'rolling' ? '' : ' today (UTC)'
  const use = limit == null ? `${used} ${what(notice)}${window}` : `${used} of ${limit} ${what(notice)}${window}`
  const resets = notice.resetsAt ? `; resets ${notice.resetsAt.slice(11, 16)} UTC` : notice.window === 'rolling' ? '; until the spend drops under the cap' : ''
  return use + resets
}

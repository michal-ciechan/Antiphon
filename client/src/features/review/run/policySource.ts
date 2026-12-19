import type { PolicyJson } from '../../../api/reviewPolicy'

/** GitHub #160: the badge colour of each policy source layer. */
export const SOURCE_COLORS: Record<string, string> = {
  default: 'gray',
  instance: 'blue',
  org: 'grape',
  team: 'violet',
  graph: 'cyan',
  repo: 'teal',
  tier: 'lime',
  run: 'orange',
}

export function showPolicyValue(value: PolicyJson | undefined) {
  return value === undefined || value === null ? 'unset' : typeof value === 'string' ? value : JSON.stringify(value)
}

import { ApiError } from '../../../api/client'
import type { TriggerPathRule } from '../../../api/reviewEngine'
import { triggerError } from './useTriggerPolicy'

const pathPatterns = (text: string) => text.split(/\r?\n/).map((line) => line.trim()).filter(Boolean)
export const pathOwners = (text: string) => text.split(/[\s,]+/).filter(Boolean)

export interface PathEntryDraft {
  id: number
  patterns: string
  owners: string
  behavior: Omit<TriggerPathRule, 'match' | 'owners'>
}

export function pathEntryDraft(rule: TriggerPathRule, id: number): PathEntryDraft {
  const { match, owners, ...behavior } = rule
  return { id, patterns: match?.join('\n') ?? '', owners: owners?.join(', ') ?? '', behavior }
}

export function pathEntrySettings({ patterns, owners, behavior }: PathEntryDraft): TriggerPathRule {
  const match = pathPatterns(patterns)
  const ownerList = pathOwners(owners)
  const { ownerPosition, ...rest } = behavior
  return { ...rest, ...(match.length && { match }), ...(ownerList.length && { owners: ownerList }),
    ...(ownerList.length && ownerPosition && { ownerPosition }) }
}

// Mirror ReviewCodeOwners.ToRegex with reachable path offsets to avoid wildcard backtracking.
function matchesPattern(pattern: string, file: string) {
  const body = pattern.replace(/^\/+|\/+$/g, '')
  if (!body || /^[!#]|[\s[\]\\]/.test(pattern)) return false
  const anchored = pattern.startsWith('/') || pattern.replace(/\/+$/, '').includes('/')
  const tokens: string[] = body.match(/\*\*\/|\*\*|[\s\S]/g) ?? []
  if (!anchored) tokens.unshift('**/')
  let reachable = new Uint8Array(file.length + 1)
  reachable[0] = 1
  for (const token of tokens) {
    const next = new Uint8Array(file.length + 1)
    let canConsume = false
    for (let offset = 0; offset <= file.length; offset++) {
      const char = file[offset]
      if (token === '**/') {
        if (reachable[offset]) canConsume = true
        if (reachable[offset] || canConsume && file[offset - 1] === '/') next[offset] = 1
      } else if (token === '*' || token === '**') {
        if (reachable[offset] || canConsume) next[offset] = 1
        canConsume = Boolean(next[offset]) && (token === '**' || char !== '/')
      } else if (char !== undefined && reachable[offset] && (token === '?' ? char !== '/' : char === token)) {
        next[offset + 1] = 1
      }
    }
    reachable = next
  }
  return Boolean(reachable[file.length]) || (!body.endsWith('/*') &&
    file.split('').some((char, offset) => char === '/' && reachable[offset]))
}

export function matchingPathEntry(entries: TriggerPathRule[], file: string, owners: string[]) {
  const ownerKey = (owner: string) => owner.toLowerCase().replace(/^@(?=[^/]+$)/, '')
  const knownOwners = new Set(owners.map(ownerKey))
  return entries.findLastIndex((entry) => {
    const patterns = entry.match ?? []
    const requiredOwners = entry.owners ?? []
    return (patterns.length > 0 || requiredOwners.length > 0)
      && (!patterns.length || patterns.some((pattern) => matchesPattern(pattern, file)))
      && (!requiredOwners.length || (entry.ownerPosition === 'first'
        ? owners.length > 0 && requiredOwners.some((owner) => ownerKey(owner) === ownerKey(owners[0]))
        : requiredOwners.some((owner) => knownOwners.has(ownerKey(owner)))))
  })
}

export function pathValidationError(error: unknown, entries: TriggerPathRule[]) {
  if (!(error instanceof ApiError) || error.status !== 400) return undefined
  const message = triggerError(error)
  const entry = /^(?:Invalid (?:owner|behavior|ownerPosition) in path entry|Path entry) (\d+)\b/i.exec(message)
  if (entry) return { message, indexes: [Number(entry[1])] }

  // Pattern errors identify the rejected pattern by its JSON spelling.
  const pattern = /^Invalid CODEOWNERS pattern (".*")\.$/.exec(message)
  if (pattern) {
    try {
      const value: unknown = JSON.parse(pattern[1])
      const indexes = entries.flatMap((item, index) => item.match?.some((match) => match === value) ? [index] : [])
      if (indexes.length) return { message, indexes }
    } catch {
      // Keep the original form-level message if the server detail cannot be mapped.
    }
  }
}

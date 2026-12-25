import type { PolicyJson } from '../../../api/reviewPolicy'

export type ParsedPolicyObject = { value: Record<string, PolicyJson>; error: null } | { value: null; error: string }

/** CARD-2450: parse a policy (or overrides) text box; the API takes a JSON object, so anything else is an inline error. */
export function parsePolicyObject(text: string): ParsedPolicyObject {
  let parsed: unknown
  try {
    parsed = JSON.parse(text)
  } catch (e) {
    return { value: null, error: `This is not valid JSON: ${e instanceof Error ? e.message : String(e)}` }
  }
  if (parsed === null || typeof parsed !== 'object' || Array.isArray(parsed)) return { value: null, error: 'This must be a JSON object.' }
  return { value: parsed as Record<string, PolicyJson>, error: null }
}

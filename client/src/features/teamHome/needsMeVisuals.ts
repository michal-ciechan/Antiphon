import type { NeedsMeAudience, NeedsMeKind } from '../../api/teamHome'

/** GitHub #235: colour and label per Needs me kind (the design's review lanes and decisions). */
export const KIND_META: Record<NeedsMeKind, { label: string; color: string }> = {
  Architecture: { label: 'Architecture', color: 'grape' },
  UI: { label: 'UI', color: 'cyan' },
  Code: { label: 'Code review', color: 'active' },
  Decision: { label: 'Decision', color: 'orange' },
  Question: { label: 'Question', color: 'yellow' },
  Promote: { label: 'Promote', color: 'teal' },
  Rollback: { label: 'Rollback', color: 'danger' },
  Shipped: { label: 'Shipped', color: 'success' },
  Failure: { label: 'Failed after merge', color: 'danger' },
  // GitHub #257: a scheduled command's report or failure.
  JobReport: { label: 'Job report', color: 'blue' },
  JobFailed: { label: 'Job failed', color: 'danger' },
}

export const AUDIENCE_LABEL: Record<NeedsMeAudience, string | null> = {
  me: null,
  team: 'my team',
  unowned: 'unowned',
  everyone: 'someone else',
}

export const LENS_STORAGE_KEY = 'antiphon.needsMe.lens'

/** Turn a base64url VAPID key into the bytes PushManager.subscribe wants. */
export function vapidKeyBytes(base64Url: string): Uint8Array<ArrayBuffer> {
  const padded = base64Url.replace(/-/g, '+').replace(/_/g, '/').padEnd(Math.ceil(base64Url.length / 4) * 4, '=')
  const raw = atob(padded)
  const bytes = new Uint8Array(new ArrayBuffer(raw.length))
  for (let i = 0; i < raw.length; i++) bytes[i] = raw.charCodeAt(i)
  return bytes
}

/** Ids in `next` that were not in `previous` (a new item that may deserve a notification). */
export function newIds(previous: readonly string[] | null, next: readonly string[]): string[] {
  if (previous === null) return []
  const seen = new Set(previous)
  return next.filter((id) => !seen.has(id))
}

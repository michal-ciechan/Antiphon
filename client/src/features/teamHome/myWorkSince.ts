const DAY_MS = 24 * 3600_000

/** The cards window: 30 days back, rounded down to midnight UTC so the query key stays the same all day. */
export function myWorkSince(now: number): string {
  return new Date(Math.floor((now - 30 * DAY_MS) / DAY_MS) * DAY_MS).toISOString()
}

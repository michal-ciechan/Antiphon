import type { StatsPoint } from '../../../api/reviewStats'

/** "day", "4 hours" or "week": the bucket the server cut the period into (GitHub #298). */
export function bucketName(points: StatsPoint[]): string {
  if (points.length === 0) return 'day'
  const hours = (Date.parse(points[0].until) - Date.parse(points[0].since)) / 3_600_000
  return hours < 24 ? `${Math.round(hours)} hours` : hours > 24 * 2 ? 'week' : 'day'
}

/** A bucket's label: its start, with the time when buckets are shorter than a day (UTC, as the digests). */
export function bucketLabel(point: StatsPoint, withTime: boolean): string {
  const at = new Date(point.since)
  const day = at.toLocaleDateString('en-GB', { weekday: 'short', day: 'numeric', month: 'short', timeZone: 'UTC' })
  return withTime ? `${day} ${at.toISOString().slice(11, 16)}` : day
}

/** The smallest clean number (1, 2, 5 x 10^n) at or above `max`, for the y-axis top. */
export function niceMax(max: number): number {
  if (max <= 0) return 1
  const power = 10 ** Math.floor(Math.log10(max))
  return ([1, 2, 5, 10].map((m) => m * power).find((v) => v >= max) ?? 10 * power)
}

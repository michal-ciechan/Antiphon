export interface TopNavItem {
  to: string
  label: string
  end?: boolean
}

export const GAP = 16
const MORE_WIDTH = 96

export const isCurrent = (item: TopNavItem, path: string) =>
  item.end ? path === item.to : path === item.to || path.startsWith(`${item.to}/`)

/** How many entries fit on one line, leaving room for "More" when not all do. */
export function entriesThatFit(widths: number[], room: number): number {
  const total = widths.reduce((sum, width) => sum + width + GAP, -GAP)
  if (room === 0 || total <= room) return widths.length
  let used = MORE_WIDTH
  let count = 0
  for (const width of widths) {
    if (used + width + GAP > room) break
    used += width + GAP
    count++
  }
  return count
}

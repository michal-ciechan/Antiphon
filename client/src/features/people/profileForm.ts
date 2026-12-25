/** GitHub #289: why a short alias can't be saved (the server's PersonAvatars.ValidAlias), or null. Blank is fine: it means initials. */
export function aliasError(alias: string): string | null {
  const trimmed = alias.trim()
  if (trimmed === '') return null
  if (/\s/.test(trimmed)) return 'No spaces'
  const graphemes = [...new Intl.Segmenter().segment(trimmed)].length
  return graphemes > 3 ? 'At most 3 characters' : null
}

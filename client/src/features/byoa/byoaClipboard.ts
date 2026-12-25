/**
 * GitHub #113: copying the BYOA prompt and its JSON. JSON goes on the clipboard as `application/json` (with a
 * `text/plain` copy beside it) where the browser's async clipboard accepts that type, and as plain text otherwise.
 */

interface ClipboardItemConstructor {
  new (items: Record<string, Blob>): ClipboardItem
  supports?: (type: string) => boolean
}

export type ByoaCopyFormat = 'application/json' | 'text/plain'

export async function copyByoaText(text: string): Promise<void> {
  await navigator.clipboard.writeText(text)
}

/** Copies JSON, as `application/json` when the clipboard supports it. Returns the type that was used. */
export async function copyByoaJson(json: string): Promise<ByoaCopyFormat> {
  const Item = (globalThis as { ClipboardItem?: ClipboardItemConstructor }).ClipboardItem
  const supported = Item !== undefined && typeof navigator.clipboard?.write === 'function' && (Item.supports?.('application/json') ?? false)
  if (supported && Item) {
    try {
      await navigator.clipboard.write([
        new Item({
          'application/json': new Blob([json], { type: 'application/json' }),
          'text/plain': new Blob([json], { type: 'text/plain' }),
        }),
      ])
      return 'application/json'
    } catch {
      // The browser refused the type after all (Chrome writes only its web-safe types): fall back to text.
    }
  }
  await navigator.clipboard.writeText(json)
  return 'text/plain'
}

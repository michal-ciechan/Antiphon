import { Anchor, Text } from '@mantine/core'
import type { LayerLabel } from '../../../api/reviewPolicy'

/** An http(s) ref as a link target; a ticket key or a path is shown as text. */
function layerRefLink(ref: string): string | null {
  try {
    const url = new URL(ref)
    return url.protocol === 'http:' || url.protocol === 'https:' ? url.href : null
  } catch {
    return null
  }
}

/**
 * GitHub #197: a layer's label (name, reason and ref) as one line of small text, for the Policy tab and the effective config view.
 * GitHub #196's risk tiers reuse it. Renders nothing for a layer without a label.
 */
export function LayerLabelText({ label, testId }: { label?: LayerLabel | null; testId?: string }) {
  if (!label || (!label.name && !label.reason && !label.ref)) return null
  const link = label.ref ? layerRefLink(label.ref) : null
  return (
    <Text span size="xs" c="dimmed" ml={4} data-testid={testId}>
      {label.name && <strong>{label.name}</strong>}
      {label.reason && `${label.name ? ': ' : ''}${label.reason}`}
      {label.ref && (
        <>
          {' ('}
          {link ? (
            <Anchor href={link} target="_blank" rel="noreferrer" size="xs">
              {label.ref}
            </Anchor>
          ) : (
            label.ref
          )}
          {')'}
        </>
      )}
    </Text>
  )
}

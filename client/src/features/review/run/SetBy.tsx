import { Anchor, Badge, Tooltip } from '@mantine/core'
import { LAYER_COLORS, layerKind, type EffectiveLayer } from '../../../api/reviewConfig'

/** The colour of a layer label's kind, shared by every config view. */
function layerColor(label: string | null | undefined) {
  return LAYER_COLORS[layerKind(label)] ?? 'gray'
}

/** A layer label as a badge coloured by its kind, with where it lives and a link to its commit. */
export function SetBy({ label, layers }: { label: string | null | undefined; layers: EffectiveLayer[] }) {
  if (!label) return null
  const layer = layers.find((l) => l.label === label)
  const tip = layer ? [layer.repo && `${layer.repo}:${layer.path ?? ''}`, layer.sha && `@ ${layer.sha}`, layer.selected].filter(Boolean).join('\n') : label
  const badge = (
    <Badge size="xs" variant="light" color={layerColor(label)} style={{ textTransform: 'none' }} data-testid="set-by">
      {label}
    </Badge>
  )
  return (
    <Tooltip label={tip} multiline w={360} style={{ whiteSpace: 'pre-line' }} withArrow openDelay={200}>
      {layer?.link ? (
        <Anchor href={layer.link} target="_blank" rel="noreferrer">
          {badge}
        </Anchor>
      ) : (
        badge
      )}
    </Tooltip>
  )
}

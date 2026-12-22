import { Box, Group, SegmentedControl, Text } from '@mantine/core'
import { useElementSize } from '@mantine/hooks'
import { useState } from 'react'
import { suggestion, type Suggestion } from './registry'

type Shown = Suggestion['stories'][number]
const DESKTOP = 1440
const PHONE = 390

const address = (story: string, on: string | null) => `iframe.html?id=${story}&viewMode=story&globals=suggest:${on ?? 'off'};bare:on`

function Screen({ story, on, width, scale, height, label }: { story: string; on: string | null; width: number; scale: number; height: number; label: string }) {
  return (
    <Box style={{ width: width * scale, height, overflow: 'hidden', border: '1px solid var(--mantine-color-dark-4)', borderRadius: 6 }}>
      <iframe title={label} src={address(story, on)} style={{ width, height: height / scale, border: 0, transform: `scale(${scale})`, transformOrigin: '0 0' }} />
    </Box>
  )
}

/** One screen with the suggestion off and on. Desktop flips between the two in place, so what moved is easy to see; phones sit side by side. */
export function BeforeAfter({ id, story, names = ['Before', 'After'], swap = false }: { id: string; story: Shown; names?: [string, string]; swap?: boolean }) {
  const { ref, width } = useElementSize()
  const [view, setView] = useState<'0' | '1' | 'both'>(swap ? '0' : '1')
  const after = story.with ? `${id}%20${story.with}` : id
  const order: (string | null)[] = swap ? [after, null] : [null, after]
  const side = story.phone || view === 'both'
  const natural = story.phone ? PHONE : DESKTOP
  const room = side && !story.phone ? (width - 12) / 2 : width
  const scale = Math.min(1, story.phone ? Math.max(0.6, (width - 24) / 2 / PHONE) : room / natural)
  const height = Math.round((story.height ?? (story.phone ? 800 : 900)) * scale)
  return (
    <Box ref={ref}>
      <Group justify="space-between" mb={6} gap="xs">
        <Text size="sm" fw={600}>
          {story.name}
          {story.with && <Text span size="xs" c="dimmed" fw={400}> (shown together with “{suggestion(story.with)?.title}”)</Text>}
        </Text>
        {!story.phone && (
          <SegmentedControl size="xs" value={view} onChange={(v) => setView(v as typeof view)} aria-label={`Version of ${story.name}`}
            data={[{ value: '0', label: names[0] }, { value: '1', label: names[1] }, { value: 'both', label: 'Side by side' }]} />
        )}
      </Group>
      {width > 0 && (
        <Group gap={story.phone ? 24 : 12} align="flex-start" wrap={story.phone ? 'wrap' : 'nowrap'}>
          {order.map((on, i) => (
            // Both stay loaded: switching is instant and keeps what was clicked open.
            <Box key={names[i]} style={{ display: side || view === String(i) ? 'block' : 'none' }}>
              {side && <Text size="xs" c="dimmed" mb={4}>{names[i]}</Text>}
              <Screen story={story.id} on={on} width={natural} scale={scale} height={height} label={`${story.name}, ${names[i]}`} />
            </Box>
          ))}
        </Group>
      )}
    </Box>
  )
}

import { Group, Text } from '@mantine/core'
import type { ReactNode } from 'react'
import { TbCheck, TbMinus, TbX } from 'react-icons/tb'

/** One line of what a review request does. Without `ok` it is neither accepted nor ignored. */
export function RequestOutcomeLine({ ok, who, children }: { ok?: boolean; who: string; children: ReactNode }) {
  const Icon = ok === undefined ? TbMinus : ok ? TbCheck : TbX
  return (
    <Group gap={8} wrap="nowrap" align="flex-start">
      <Icon size={16} aria-hidden style={{ flexShrink: 0, marginTop: 2 }}
        color={`var(--mantine-color-${ok === undefined ? 'dimmed' : ok ? 'green-6' : 'red-6'})`} />
      <Text size="sm"><Text span inherit fw={500}>{who}:</Text> {children}</Text>
    </Group>
  )
}

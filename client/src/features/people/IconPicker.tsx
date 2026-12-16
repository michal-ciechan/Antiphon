import { Button, Group, ScrollArea, Stack, Text, TextInput, Tooltip, UnstyledButton } from '@mantine/core'
import { useMemo, useState } from 'react'
import { TbArrowsShuffle, TbLock, TbSearch } from 'react-icons/tb'
import type { AvatarIconDto } from '../../api/people'
import { avatarIconUrl, filterIcons, type AvatarColor } from '../../shared/people/avatars'

/**
 * GitHub #290: choose an avatar icon from the shipped set: search by name or tag, a grid of the pictures on the person's colour, and a
 * random pick. Reserved icons are locked unless `canUseReserved` (operators) or the icon is already the person's.
 */
export function IconPicker({
  icons,
  reserved,
  value,
  color,
  canUseReserved,
  onChange,
}: {
  icons: AvatarIconDto[]
  reserved: ReadonlySet<string>
  value: string | null
  color: AvatarColor
  canUseReserved: boolean
  onChange: (key: string) => void
}) {
  const [query, setQuery] = useState('')
  const shown = useMemo(() => filterIcons(icons, query), [icons, query])
  const locked = (key: string) => !canUseReserved && key !== value && reserved.has(key)
  const pickRandom = () => {
    const free = icons.filter((i) => !locked(i.key) && i.key !== value)
    if (free.length > 0) onChange(free[Math.floor(Math.random() * free.length)].key)
  }
  return (
    <Stack gap="xs" data-testid="person-icon-picker">
      <Group gap="xs" align="flex-end">
        <TextInput label="Search icons" placeholder="cat, food, vehicle..." leftSection={<TbSearch size={14} />} value={query}
          onChange={(e) => setQuery(e.currentTarget.value)} style={{ flex: 1 }} data-testid="person-icon-search" />
        <Button variant="default" leftSection={<TbArrowsShuffle size={14} />} onClick={pickRandom}>
          Surprise me
        </Button>
      </Group>
      <Text size="xs" c="dimmed">
        {shown.length === icons.length ? `${icons.length} icons` : `${shown.length} of ${icons.length} icons`}
      </Text>
      <ScrollArea h={232} type="auto" offsetScrollbars>
        <Group gap={4}>
          {shown.map((icon) => {
            const selected = icon.key === value
            const isLocked = locked(icon.key)
            return (
              <Tooltip key={icon.key} label={isLocked ? `${icon.name} (reserved)` : icon.name} openDelay={400}>
                <UnstyledButton aria-label={`Icon ${icon.name}`} aria-pressed={selected} disabled={isLocked} data-icon={icon.key}
                  onClick={() => onChange(icon.key)}
                  style={{
                    position: 'relative', width: 40, height: 40, borderRadius: 20, display: 'inline-flex', alignItems: 'center',
                    justifyContent: 'center', opacity: isLocked ? 0.35 : 1, cursor: isLocked ? 'not-allowed' : 'pointer',
                    background: selected ? `var(--mantine-color-${color}-light)` : undefined,
                    outline: selected ? `2px solid var(--mantine-color-${color}-filled)` : undefined,
                  }}>
                  <img src={avatarIconUrl(icon.key)} alt="" width={28} height={28} loading="lazy" draggable={false} />
                  {isLocked && <TbLock size={12} style={{ position: 'absolute', right: 0, bottom: 0 }} />}
                </UnstyledButton>
              </Tooltip>
            )
          })}
        </Group>
        {shown.length === 0 && (
          <Text size="sm" c="dimmed">
            No icon matches "{query}".
          </Text>
        )}
      </ScrollArea>
    </Stack>
  )
}

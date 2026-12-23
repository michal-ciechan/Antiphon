import { Anchor, Box, Group, Menu, UnstyledButton } from '@mantine/core'
import { useElementSize } from '@mantine/hooks'
import { useCallback, useState } from 'react'
import { TbChevronDown } from 'react-icons/tb'
import { Link, useLocation } from 'react-router'
import { entriesThatFit, GAP, isCurrent, type TopNavItem } from './topNavModel'

const CURRENT = 'var(--mantine-color-active-4)'

/** The top menu on one line: what fits is shown, the rest is under "More", and the current page is marked. */
export function TopNav({ items, storybook }: { items: TopNavItem[]; storybook?: string }) {
  const { pathname } = useLocation()
  const { ref, width } = useElementSize()
  const [widths, setWidths] = useState<number[]>([])
  // The entries never change while the app runs, so measuring them once is enough.
  const ruler = useCallback((row: HTMLDivElement | null) => {
    if (row) setWidths([...row.children].map((child) => child.getBoundingClientRect().width))
  }, [])

  const fits = entriesThatFit(widths, width)
  const count = widths.length === 0 ? items.length : fits
  const rest = items.slice(count)
  const currentInRest = rest.find((item) => isCurrent(item, pathname))
  const more = rest.length > 0 || storybook

  return (
    <Box ref={ref} pos="relative" style={{ flex: 1, minWidth: 0, overflow: 'hidden' }}>
      <Group ref={ruler} aria-hidden gap={GAP} wrap="nowrap" pos="absolute" style={{ visibility: 'hidden', pointerEvents: 'none' }}>
        {items.map((item) => <Box key={item.to} component="span" fz="sm" fw={500} style={{ whiteSpace: 'nowrap' }}>{item.label}</Box>)}
      </Group>
      <Group gap={GAP} wrap="nowrap" justify="center">
        {items.slice(0, count).map((item) => (
          <Anchor
            key={item.to}
            component={Link}
            to={item.to}
            size="sm"
            fw={500}
            underline="never"
            c={isCurrent(item, pathname) ? CURRENT : 'dimmed'}
            aria-current={isCurrent(item, pathname) ? 'page' : undefined}
            style={{ whiteSpace: 'nowrap', lineHeight: '54px',
              boxShadow: isCurrent(item, pathname) ? `inset 0 -2px ${CURRENT}` : undefined }}
          >
            {item.label}
          </Anchor>
        ))}
        {more && (
          <Menu position="bottom-end" shadow="md">
            <Menu.Target>
              <UnstyledButton fz="sm" fw={500} c={currentInRest ? CURRENT : 'dimmed'} style={{ whiteSpace: 'nowrap', lineHeight: '54px' }}>
                {currentInRest?.label ?? 'More'} <TbChevronDown size={12} style={{ verticalAlign: 'middle' }} />
              </UnstyledButton>
            </Menu.Target>
            <Menu.Dropdown>
              {rest.map((item) => (
                <Menu.Item key={item.to} component={Link} to={item.to} c={item === currentInRest ? CURRENT : undefined}
                  aria-current={item === currentInRest ? 'page' : undefined}>
                  {item.label}
                </Menu.Item>
              ))}
              {storybook && <Menu.Item component="a" href={storybook} target="_blank" rel="noreferrer">Storybook ↗</Menu.Item>}
            </Menu.Dropdown>
          </Menu>
        )}
      </Group>
    </Box>
  )
}

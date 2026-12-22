import { Badge, Box, Group, NativeSelect, SegmentedControl, Tabs } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import type { ReactNode } from 'react'
import { TbAdjustments, TbGitPullRequest, TbHierarchy3, TbHistory, TbSparkles } from 'react-icons/tb'

export type RunView = 'since' | 'findings' | 'workflow' | 'timeline' | 'trace' | 'lookups' | 'summary' | 'config' | 'deck'

interface Section {
  name: string
  icon: ReactNode
  views: { value: RunView; label: string }[]
}

const SECTIONS: Section[] = [
  { name: 'Since you were here', icon: <TbSparkles size={14} />, views: [{ value: 'since', label: 'Since you were here' }] },
  { name: 'Findings', icon: <TbGitPullRequest size={14} />, views: [{ value: 'findings', label: 'Findings' }] },
  { name: 'Workflow', icon: <TbHierarchy3 size={14} />, views: [{ value: 'workflow', label: 'Workflow' }] },
  {
    name: 'What happened', icon: <TbHistory size={14} />,
    views: [{ value: 'timeline', label: 'Timeline' }, { value: 'trace', label: 'Trace' }, { value: 'lookups', label: 'Files looked up' }],
  },
  {
    name: 'Details', icon: <TbAdjustments size={14} />,
    views: [{ value: 'summary', label: 'Posted comment' }, { value: 'deck', label: 'Slides' }, { value: 'config', label: 'Settings used' }],
  },
]

/**
 * Suggestion `run-tabs`: eight tabs as four or five. The second choice sits on the same row, so it costs no height; on a phone one selector
 * holds them all. Every `?tab=` address still opens the same view.
 */
export function RunTabBar({ view, onChange, open, blockers, withSince }: {
  view: RunView
  onChange: (view: RunView) => void
  open: number
  blockers: boolean
  withSince: boolean
}) {
  const narrow = useMediaQuery('(max-width: 640px)', false)
  const sections = SECTIONS.filter((s) => withSince || s.name !== 'Since you were here')
  const current = sections.find((s) => s.views.some((v) => v.value === view)) ?? sections[0]
  const count = `${open} open`
  if (narrow)
    return (
      <NativeSelect value={view} onChange={(e) => onChange(e.currentTarget.value as RunView)} aria-label="What to show" size="md"
        data-testid="run-view-select"
        data={sections.map((s) => s.views.length === 1
          ? { value: s.views[0].value, label: s.name === 'Findings' ? `Findings, ${count}` : s.name }
          : { group: s.name, items: s.views })} />
    )
  return (
    <Box pos="relative">
      <Tabs.List>
        {sections.map((s) => (
          <Tabs.Tab key={s.name} value={s === current ? view : s.views[0].value} leftSection={s.icon}
            rightSection={s.name === 'Findings'
              ? <Badge size="xs" variant="light" color={blockers ? 'danger' : 'gray'} data-testid="review-run-open-badge">{open}</Badge>
                : undefined}>
            {s.name}
          </Tabs.Tab>
        ))}
        {current.views.length > 1 && (
          <Group ml="auto" pb={4} wrap="nowrap">
            <SegmentedControl size="xs" value={view} onChange={(v) => onChange(v as RunView)} data={current.views}
              aria-label={current.name} />
          </Group>
        )}
      </Tabs.List>
    </Box>
  )
}

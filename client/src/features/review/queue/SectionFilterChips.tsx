import { Chip, Group, Tooltip, UnstyledButton } from '@mantine/core'
import { TbX } from 'react-icons/tb'
import { useSearchParams } from 'react-router'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { SAVED_PARAM, savedKeysOf, sectionKeysOf, useSectionView } from './queueSections'

/** Suggestion `runs-saved-filters`: the custom sections as filter chips, each with how many of `runs` it matches. */
export function SectionFilterChips({ runs }: { runs: ReviewRunSummaryDto[] }) {
  const { custom, removeSection } = useSectionView()
  const [params, setParams] = useSearchParams()
  const on = savedKeysOf(params)
  const toggle = (key: string) =>
    setParams((previous) => {
      const next = new URLSearchParams(previous)
      const keys = on.includes(key) ? on.filter((k) => k !== key) : [...on, key]
      if (keys.length > 0) next.set(SAVED_PARAM, keys.join(','))
      else next.delete(SAVED_PARAM)
      return next
    }, { replace: true })
  return custom.map((section) => {
    const count = runs.filter((run) => sectionKeysOf(run, custom).includes(section.key)).length
    const own = section.source === 'mine'
    return (
      <Tooltip key={section.key} label={`${section.query} · ${own ? 'your filter' : section.source}`}>
        <Group gap={0} wrap="nowrap">
          <Chip size="xs" variant="light" checked={on.includes(section.key)} onChange={() => toggle(section.key)}
            data-testid={`review-saved-filter-${section.key}`}>
            {section.name} {count}
          </Chip>
          {own && (
            <UnstyledButton aria-label={`Delete the ${section.name} filter`} style={{ display: 'flex', marginLeft: 2 }}
              onClick={() => {
                if (on.includes(section.key)) toggle(section.key)
                void removeSection(section.key)
              }}>
              <TbX size={11} color="var(--mantine-color-gray-6)" />
            </UnstyledButton>
          )}
        </Group>
      </Tooltip>
    )
  })
}

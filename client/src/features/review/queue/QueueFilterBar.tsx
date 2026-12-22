import { ActionIcon, Button, Chip, Code, Group, Popover, Stack, Table, Text, TextInput, Tooltip, UnstyledButton } from '@mantine/core'
import { useState, type ReactNode } from 'react'
import { TbAlertTriangle, TbBookmark, TbClock, TbFilter, TbFlag, TbHelp, TbRobot, TbStar, TbUser, TbUsers, TbX } from 'react-icons/tb'
import { getApiErrorMessage } from '../../../api/client'
import type { QualifierHelp, QueueChip } from './queueFilters'

const ICONS: Record<string, typeof TbFilter> = {
  robot: TbRobot,
  user: TbUser,
  users: TbUsers,
  alert: TbAlertTriangle,
  clock: TbClock,
  star: TbStar,
  flag: TbFlag,
  filter: TbFilter,
}

/** GitHub #280: the query syntax's qualifiers, each with its values and an example, for the "?" next to the search box. */
export function QueryHelp({ qualifiers }: { qualifiers: QualifierHelp[] }) {
  return (
    <Popover width={560} position="bottom-end" shadow="md" withArrow>
      <Popover.Target>
        <ActionIcon size="sm" variant="subtle" color="gray" aria-label="Query syntax help" data-testid="review-query-help">
          <TbHelp size={16} />
        </ActionIcon>
      </Popover.Target>
      <Popover.Dropdown>
        <Stack gap={6}>
          <Text size="xs">
            Terms are ANDed; <Code>OR</Code> and parentheses group; a leading <Code>-</Code> negates. A comma-separated value is any of
            them; <Code>*</Code> is a wildcard. Other words match the title, branch, repo, author or PR number. Full reference:{' '}
            <Code>docs/features/012-review-engine/queue-filters.md</Code>.
          </Text>
          <Table fz="xs" verticalSpacing={2} withRowBorders={false}>
            <Table.Tbody>
              {qualifiers.map((q) => (
                <Table.Tr key={q.qualifier}>
                  <Table.Td style={{ whiteSpace: 'nowrap' }}>
                    <Code>{q.example}</Code>
                  </Table.Td>
                  <Table.Td>
                    <Text size="xs">{q.meaning}</Text>
                    <Text size="10px" c="dimmed">
                      {q.qualifier}: {q.values}
                    </Text>
                  </Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </Stack>
      </Popover.Dropdown>
    </Popover>
  )
}

/** Saves the search box's text as one of the viewer's own filters. */
function SaveFilter({ query, onSave, saving, error }: { query: string; onSave: (name: string, query: string) => Promise<unknown>; saving: boolean; error: unknown }) {
  const [opened, setOpened] = useState(false)
  const [name, setName] = useState('')
  const submit = () => {
    if (!name.trim()) return
    onSave(name.trim(), query.trim())
      .then(() => {
        setOpened(false)
        setName('')
      })
      .catch(() => undefined)
  }
  return (
    <Popover opened={opened} onChange={setOpened} width={280} position="bottom-start" withArrow>
      <Popover.Target>
        <Tooltip label={query.trim() ? 'Save this search as a filter chip' : 'Type a query to save it as a filter chip'}>
          <ActionIcon size="sm" variant="subtle" color="gray" disabled={!query.trim()} onClick={() => setOpened((o) => !o)} aria-label="Save as filter" data-testid="review-query-save">
            <TbBookmark size={15} />
          </ActionIcon>
        </Tooltip>
      </Popover.Target>
      <Popover.Dropdown>
        <Stack gap={6}>
          <Text size="xs" c="dimmed">
            <Code>{query.trim()}</Code>
          </Text>
          <TextInput
            size="xs"
            label="Filter name"
            value={name}
            onChange={(e) => setName(e.currentTarget.value)}
            onKeyDown={(e) => e.key === 'Enter' && submit()}
            data-testid="review-query-save-name"
            error={error ? getApiErrorMessage(error, 'The filter could not be saved.') : undefined}
          />
          <Button size="compact-xs" onClick={submit} loading={saving} disabled={!name.trim()} data-testid="review-query-save-submit">
            Save
          </Button>
        </Stack>
      </Popover.Dropdown>
    </Popover>
  )
}

/**
 * GitHub #280: the named filter chips (instance, org and team configuration, then the viewer's own), the save button and the "?" help.
 * A chip's tooltip shows its query and where it came from; the viewer's own chips can be removed.
 */
export function QueueFilterBar({
  chips,
  onToggle,
  onRemove,
  search,
  onSave,
  saving,
  saveError,
  qualifiers,
  invalid,
  extra,
}: {
  chips: QueueChip[]
  onToggle: (name: string) => void
  onRemove: (name: string) => void
  search: string
  onSave: (name: string, query: string) => Promise<unknown>
  saving: boolean
  saveError: unknown
  qualifiers: QualifierHelp[]
  invalid: string | null
  /** More chips, after these. */
  extra?: ReactNode
}) {
  return (
    <Stack gap={4}>
      <Group gap={6} wrap="wrap" data-testid="review-filter-chips">
        {chips.map((chip) => {
          const Icon = chip.icon ? ICONS[chip.icon] : undefined
          return (
            <Tooltip key={`${chip.source}:${chip.name}`} label={`${chip.query} · ${chip.source === 'mine' ? 'your filter' : chip.source}`}>
              <Group gap={0} wrap="nowrap">
                <Chip
                  size="xs"
                  variant="light"
                  checked={chip.on}
                  onChange={() => onToggle(chip.name)}
                  icon={Icon ? <Icon size={11} /> : undefined}
                  data-testid={`review-filter-chip-${chip.name}`}
                >
                  {chip.name}
                </Chip>
                {chip.source === 'mine' && (
                  <UnstyledButton onClick={() => void onRemove(chip.name)} aria-label={`Delete the ${chip.name} filter`} style={{ display: 'flex', marginLeft: 2 }}>
                    <TbX size={11} color="var(--mantine-color-gray-6)" />
                  </UnstyledButton>
                )}
              </Group>
            </Tooltip>
          )
        })}
        {extra}
        <SaveFilter query={search} onSave={onSave} saving={saving} error={saveError} />
        {qualifiers.length > 0 && <QueryHelp qualifiers={qualifiers} />}
      </Group>
      {invalid && (
        <Text size="xs" c="red.5" data-testid="review-query-error">
          {invalid}
        </Text>
      )}
    </Stack>
  )
}

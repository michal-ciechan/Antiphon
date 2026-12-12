import { Anchor, Badge, Box } from '@mantine/core'
import { TbInbox } from 'react-icons/tb'
import { Link } from 'react-router'
import { useNeedsMeCount } from '../../api/teamHome'
import { useNeedsMeNotifier } from './useNeedsMeNotifier'

/**
 * GitHub #235: the Needs me count in the header, on every page and on phones (it replaces the desktop-only Decisions
 * badge). Links to the team home.
 */
export function NeedsMeBadge() {
  const count = useNeedsMeCount()
  const n = count.data?.count ?? 0
  useNeedsMeNotifier(count.data?.ids ?? null, count.data?.newest?.[0]?.title ?? null, count.data?.newest?.[0]?.link ?? '/')
  if (n === 0) return null
  return (
    <Anchor component={Link} to="/" underline="never" aria-label={`${n} things need you`}>
      <Badge size="sm" variant="filled" color="danger" leftSection={<TbInbox size={13} />} data-testid="needs-me-badge">
        {n}
        <Box component="span" visibleFrom="sm">
          {' '}need{n === 1 ? 's' : ''} me
        </Box>
      </Badge>
    </Anchor>
  )
}

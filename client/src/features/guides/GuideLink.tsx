import { Anchor, Group } from '@mantine/core'
import { TbHelp } from 'react-icons/tb'
import { Link } from 'react-router'

/** GitHub #241: a settings page's link to the guide that explains it (`/guides/:id`). */
export function GuideLink({ id, title }: { id: string; title: string }) {
  return (
    <Anchor component={Link} to={`/guides/${id}`} size="xs" data-testid={`guide-link-${id}`}>
      <Group gap={4} wrap="nowrap">
        <TbHelp size={14} />
        Guide: {title}
      </Group>
    </Anchor>
  )
}

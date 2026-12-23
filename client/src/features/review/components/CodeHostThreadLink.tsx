import { ActionIcon, Tooltip } from '@mantine/core'
import type { MouseEvent } from 'react'
import { TbBrandGithub, TbExternalLink } from 'react-icons/tb'
import type { ReviewHost } from '../../../api/reviewEngine'

/** The code host's display name: the run's subject host when it is GitHub, else taken from the URL (github.com is GitHub). */
function codeHostName(url: string, host?: ReviewHost): string {
  if (host === 'GitHub') return 'GitHub'
  let hostname = ''
  try {
    hostname = new URL(url).hostname.toLowerCase()
  } catch {
    return 'the code host'
  }
  if (hostname === 'github.com' || hostname.endsWith('.github.com')) return 'GitHub'
  return hostname || 'the code host'
}

/** What the thread link opens: an inline thread (`#discussion_r...`) or the review summary (`#pullrequestreview-...`). */
function threadTarget(url: string): string {
  if (/#pullrequestreview-/.test(url)) return 'Review summary'
  if (/#discussion_r/.test(url)) return 'Inline thread'
  return 'PR thread'
}

/**
 * GitHub #364: a small code-host icon linking to a finding's PR thread, in a new tab. The GitHub mark for GitHub,
 * a generic external-link icon for other hosts. Renders nothing without a URL. Its click never reaches an enclosing
 * row, so opening the thread from the findings list does not select the finding.
 */
export function CodeHostThreadLink({ url, host, testId }: { url: string | null | undefined; host?: ReviewHost; testId?: string }) {
  if (!url) return null
  const name = codeHostName(url, host)
  const stop = (e: MouseEvent) => e.stopPropagation()
  return (
    <Tooltip label={threadTarget(url)} withinPortal>
      <ActionIcon
        component="a"
        href={url}
        target="_blank"
        rel="noreferrer"
        variant="subtle"
        color="gray"
        size="xs"
        aria-label={`Open thread on ${name}`}
        data-testid={testId}
        onClick={stop}
        onMouseDown={stop}
      >
        {name === 'GitHub' ? <TbBrandGithub size={12} /> : <TbExternalLink size={12} />}
      </ActionIcon>
    </Tooltip>
  )
}

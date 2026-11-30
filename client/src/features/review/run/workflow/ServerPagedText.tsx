import { Button, Group, Stack, Text } from '@mantine/core'
import { useQuery } from '@tanstack/react-query'
import { useState } from 'react'
import type { ExecutionTextPageDto } from '../../../../api/reviewEngine'

const WRAP_OUTPUT = { whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' } as const

/** Ends the page at `stopAt` (Unicode scalars, the server's offset unit), so text after it is never shown. */
export function clipPage(page: ExecutionTextPageDto, offset: number, stopAt: number | null | undefined): ExecutionTextPageDto {
  if (stopAt == null || (page.nextOffset !== null && page.nextOffset < stopAt)) return page
  return { text: Array.from(page.text).slice(0, Math.max(0, stopAt - offset)).join(''), nextOffset: null }
}

/**
 * Stored text read from the server one page at a time. The server sends only the next offset and no total,
 * so the visited offsets are kept as a stack for First and Previous, and the position reads "Page N".
 */
export function ServerPagedText({ queryKey, load, stopAt }: {
  queryKey: readonly unknown[]
  load: (offset: number) => Promise<ExecutionTextPageDto>
  stopAt?: number | null
}) {
  const [offsets, setOffsets] = useState([0])
  const offset = offsets[offsets.length - 1]
  const query = useQuery({ queryKey: [...queryKey, offset], queryFn: () => load(offset) })
  const page = query.data && clipPage(query.data, offset, stopAt)
  const back = offsets.length > 1
  return (
    <Stack gap={4}>
      {page ? (
        <Text component="pre" m={0} size="xs" ff="monospace" style={WRAP_OUTPUT}>{page.text}</Text>
      ) : (
        <Text size="xs" c={query.isError ? 'danger.4' : 'dimmed'}>{query.isError ? 'Could not load this page.' : 'Loading…'}</Text>
      )}
      {(back || page?.nextOffset != null) && (
        <Group gap={4}>
          <Button variant="default" size="compact-xs" disabled={!back} onClick={() => setOffsets([0])}>First page</Button>
          <Button variant="default" size="compact-xs" disabled={!back} onClick={() => setOffsets(offsets.slice(0, -1))}>Previous page</Button>
          {page && <Text size="xs" aria-live="polite">Page {offsets.length}</Text>}
          <Button
            variant="default"
            size="compact-xs"
            disabled={page?.nextOffset == null}
            onClick={() => page?.nextOffset != null && setOffsets([...offsets, page.nextOffset])}
          >
            Next page
          </Button>
        </Group>
      )}
    </Stack>
  )
}

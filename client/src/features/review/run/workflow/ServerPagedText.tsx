import { Button, Group, Stack, Text } from '@mantine/core'
import { useQuery } from '@tanstack/react-query'
import { useState } from 'react'
import type { ExecutionTextPageDto } from '../../../../api/reviewEngine'
import { CopyOutputButton } from './CopyOutputButton'
import { clipPage } from './executionOutput'

const WRAP_OUTPUT = { whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' } as const

/**
 * Stored text read from the server one page at a time. The server sends only the next offset and no total,
 * so the visited offsets are kept as a stack for First and Previous, and the position reads "Page N".
 */
export function ServerPagedText({ queryKey, load, stopAt, refetchInterval }: {
  queryKey: readonly unknown[]
  load: (offset: number) => Promise<ExecutionTextPageDto>
  stopAt?: number | null
  refetchInterval?: number | false
}) {
  const [offsets, setOffsets] = useState([0])
  const offset = offsets[offsets.length - 1]
  const query = useQuery({ queryKey: [...queryKey, offset], queryFn: () => load(offset), refetchInterval })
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
      {page && <CopyOutputButton value={page.text} label="Copy page" />}
    </Stack>
  )
}

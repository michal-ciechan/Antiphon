import { Alert, Button, Code, Modal, Select, Stack, Text, Textarea, TextInput } from '@mantine/core'
import { useMutation, useQuery } from '@tanstack/react-query'
import { useState } from 'react'
import { apiGet, apiPost, getApiErrorMessage } from '../../../api/client'

interface ExtensionDescriptor {
  name: string
  kind: string | null
  inputSchema: unknown
  outputSchema: unknown
  enabled: boolean
  testEnabled: boolean
}

export function ReviewExtensionsModal({ onClose }: { onClose: () => void }) {
  const [repositoryKey, setRepositoryKey] = useState('')
  const [name, setName] = useState<string | null>(null)
  const [sample, setSample] = useState('{}')
  const repo = repositoryKey.trim()
  const registry = useQuery({
    queryKey: ['review-extensions'],
    queryFn: () => apiGet<ExtensionDescriptor[]>('/review-extensions'),
    retry: false,
  })
  const test = useMutation({
    mutationFn: () => {
      const args: unknown = JSON.parse(sample)
      if (!args || typeof args !== 'object' || Array.isArray(args)) throw new Error('Sample arguments must be a JSON object.')
      return apiPost<unknown>(`/review-extensions/${encodeURIComponent(name!)}/test`, {
        arguments: args,
        context: { repositoryKey: repo, round: 1 },
      })
    },
  })
  const selected = registry.data?.find((extension) => extension.name === name)

  return (
    <Modal opened onClose={onClose} title="Review extensions" size="lg">
      <Stack>
        {registry.isPending && <Text size="sm">Loading extensions…</Text>}
        {registry.error && <Alert color="red">{getApiErrorMessage(registry.error, 'Could not load extensions.')}</Alert>}
        {registry.data?.length === 0 && <Text size="sm">No extensions are registered.</Text>}
        {!!registry.data?.length && (
          <Select label="Extension" value={name} onChange={(value) => { setName(value); test.reset() }}
            data={registry.data.map((extension) => ({
              value: extension.name,
              label: `${extension.name} · ${extension.kind ?? 'unknown'} · ${extension.enabled ? 'enabled' : 'disabled'}`,
            }))} />
        )}
        {selected && (
          <>
            <Text size="sm">Input schema</Text>
            <Code block>{selected.inputSchema == null ? 'Any JSON object' : JSON.stringify(selected.inputSchema, null, 2)}</Code>
            <Text size="sm">Output schema</Text>
            <Code block>{selected.outputSchema == null ? 'No configured schema' : JSON.stringify(selected.outputSchema, null, 2)}</Code>
            {selected.testEnabled && (
              <>
                <TextInput label="Repository key" description="Use a repository key enabled for this extension." value={repositoryKey}
                  onChange={(event) => setRepositoryKey(event.currentTarget.value)} />
                <Textarea label="Sample arguments" value={sample} onChange={(event) => setSample(event.currentTarget.value)} autosize minRows={2} />
                <Button disabled={!repo} loading={test.isPending} onClick={() => test.mutate()}>Run test call</Button>
                {test.error && <Alert color="red">{getApiErrorMessage(test.error, 'The test call failed.')}</Alert>}
                {test.isSuccess && <Code block>{JSON.stringify(test.data, null, 2)}</Code>}
              </>
            )}
          </>
        )}
      </Stack>
    </Modal>
  )
}

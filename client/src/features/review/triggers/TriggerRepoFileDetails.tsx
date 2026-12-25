import { Alert, Code, Stack, Text, Title } from '@mantine/core'
import type { TriggerRepoFile } from '../../../api/reviewEngine'

export function TriggerRepoFileDetails({ file }: { file: TriggerRepoFile }) {
  return (
    <Stack gap="xs">
      <Title order={4}>Repository policy file</Title>
      <Text size="sm">.antiphon/review/policy.yaml · {file.fileSha ?? 'No file at the default branch head'}</Text>
      {file.error && <Alert color="red">{file.error}</Alert>}
      {file.appliedFileSha && file.appliedFileSha !== file.fileSha && (
        <Text size="sm">Using last valid file {file.appliedFileSha}</Text>
      )}
      {file.warnings.map((warning) => <Text size="sm" key={warning}>{warning}</Text>)}
      {file.triggers && <Code block>{JSON.stringify(file.triggers, null, 2)}</Code>}
    </Stack>
  )
}

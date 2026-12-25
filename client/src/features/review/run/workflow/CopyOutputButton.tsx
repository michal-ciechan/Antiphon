import { Button, CopyButton } from '@mantine/core'
import { TbCheck, TbCopy } from 'react-icons/tb'

/** Copies step output to the clipboard (GH-61); the accessible name stays `label` while "Copied" shows. */
export function CopyOutputButton({ value, label }: { value: string; label: string }) {
  return (
    <CopyButton value={value}>
      {({ copied, copy }) => (
        <Button
          variant="subtle"
          size="compact-xs"
          mt={4}
          aria-label={label}
          leftSection={copied ? <TbCheck size={12} /> : <TbCopy size={12} />}
          onClick={copy}
        >
          {copied ? 'Copied' : label}
        </Button>
      )}
    </CopyButton>
  )
}

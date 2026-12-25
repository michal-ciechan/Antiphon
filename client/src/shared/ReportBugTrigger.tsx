import { Box } from '@mantine/core'
import { useState, type ReactNode } from 'react'
import { ReportBugButton } from '../features/diagnostics/ReportBugButton'

/** The report-bug dialog behind any control. The dialog's own button stays mounted, unseen, so closing a menu does not close the dialog. */
export function ReportBugTrigger({ children }: { children: (open: () => void) => ReactNode }) {
  const [host, setHost] = useState<HTMLDivElement | null>(null)
  return (
    <>
      <Box ref={setHost} style={{ display: 'none' }}>
        <ReportBugButton />
      </Box>
      {children(() => host?.querySelector('button')?.click())}
    </>
  )
}

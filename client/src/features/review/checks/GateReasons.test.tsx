import { MantineProvider } from '@mantine/core'
import { render, screen } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import type { GateReasonDto } from '../../../api/reviewEngine'
import { GateReasonList } from './GateReasons'

describe('GateReasonList', () => {
  it('#228: shows an escalated dispute as its text and the finding title, with no check link', () => {
    const reasons: GateReasonDto[] = [
      {
        kind: 'disputed-finding',
        text: 'F1 (major, contract-compat): disputed by dana: "The beta producer and its consumers ship together"; the adjudicator asks a person to decide',
        checkId: 'contract-compat',
        title: 'A new enum string goes over the wire',
        severity: 'Major',
        findingKey: 'F1',
      },
    ]
    render(
      <MantineProvider>
        <GateReasonList reasons={reasons} runId="run-1" />
      </MantineProvider>,
    )

    const reason = screen.getByTestId('disputed-finding-F1')
    expect(reason).toHaveTextContent('disputed by dana')
    expect(reason).toHaveTextContent('the adjudicator asks a person to decide')
    expect(reason).toHaveTextContent('· A new enum string goes over the wire')
    expect(screen.queryByTestId('gate-reason')).toBeNull()
  })
})
